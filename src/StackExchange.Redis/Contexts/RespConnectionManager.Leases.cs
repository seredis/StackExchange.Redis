using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using RESPite.Messages;
using RESPite.Operations;
using StackExchange.Redis.Protocol;

namespace StackExchange.Redis
{
    /// <content>Leased connections: a pool per endpoint, its cap, and the dial that fills it.</content>
    /// <remarks>See <c>design/leased-connections.md</c> for the shape, and <see cref="RespConnectionLease"/> for the caller's side.</remarks>
    internal sealed partial class RespConnectionManager
    {
        private readonly ConcurrentDictionary<EndPoint, LeasePool> _leasePools = new();

        /// <summary>The lease pool for an endpoint, created on first use.</summary>
        internal LeasePool LeasePoolFor(EndPoint endpoint)
            => _leasePools.TryGetValue(endpoint, out var existing) ? existing : AddLeasePool(endpoint);

        private LeasePool AddLeasePool(EndPoint endpoint)
        {
            // not GetOrAdd's factory: that may run twice, and down-level has no state overload either way
            var created = new LeasePool(this, endpoint);
            var winner = _leasePools.GetOrAdd(endpoint, created);
            if (!ReferenceEquals(winner, created)) created.Dispose();
            return winner;
        }

        /// <summary>The lease pool for an endpoint, if anything has leased against it.</summary>
        internal LeasePool? LeasePoolIfCreated(EndPoint endpoint)
            => _leasePools.TryGetValue(endpoint, out var existing) ? existing : null;

        private void OnLeaseHeartbeat()
        {
            foreach (var pair in _leasePools) pair.Value.OnHeartbeat();
        }

        /// <summary>Retire every lease pool: see <see cref="LeasePool.Retire"/>.</summary>
        /// <remarks>For a multi-group member that is no longer active: its leases should not outlive the switch in the pool.</remarks>
        /// <returns>How many pooled connections were closed.</returns>
        internal int RetireLeases()
        {
            var closed = 0;
            foreach (var pair in _leasePools) closed += pair.Value.Retire();
            return closed;
        }

        private void DisposeLeases()
        {
            foreach (var pair in _leasePools) pair.Value.Dispose();
            _leasePools.Clear();
        }

        /// <summary>A connection for a lease: the shared transport and handshake, and none of the publishing.</summary>
        /// <remarks>
        /// <para>
        /// <b>What it shares with <see cref="ConnectAsync(int, EndPoint, bool, System.Runtime.CompilerServices.StrongBox{RespEndpointExecutor}, CancellationToken)"/></b> is everything that decides
        /// how a socket reaches a server and proves who it is: the transport factory (tunnel, proxy, TLS), the configured
        /// credentials, client name and library identity, and the protocol negotiation.
        /// </para>
        /// <para>
        /// <b>What it leaves out</b> is everything a shared connection does for the rest of the client: it does not
        /// publish what it learns to the topology or the modelled server, subscribes to nothing, enables no client-side
        /// caching or maintenance notifications, and follows no redirect - a lease is one socket to one server, so a
        /// <c>MOVED</c> is the caller's to see. Pushes are not dispatched: none is asked for.
        /// </para>
        /// </remarks>
        private async Task<RespClientConnection> DialLeaseAsync(EndPoint endpoint, CancellationToken cancellationToken)
        {
            var config = _multiplexer.RawConfig;
            if (!_multiplexer.AllowConnect)
            {
                throw new RedisConnectionException(
                    ConnectionFailureType.InternalFailure, CommandFlags.None, "Aborting (AllowConnect: False)", null, CommandStatus.WaitingToBeSent);
            }

            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (config.ConnectTimeout > 0) connectTimeout.CancelAfter(config.ConnectTimeout);

            RespClientConnection? connection = null;
            try
            {
                var connected = await RespTransportFactory.ConnectAsync(
                    endpoint,
                    config,
                    ConnectionType.Interactive,
                    null, // a lease's refused AUTH is the lease's to report, not the multiplexer's to remember
                    _multiplexer.Logger,
                    connectTimeout.Token,
                    null,
                    ModelledServer(endpoint)?.HandoffTarget).ConfigureAwait(false);

                connection = new RespClientConnection(
                    connected.Transport,
                    static (in RespRedirect redirect, RespPayloadOperation operation) => false, // see remarks: never followed
                    config.IncludeDetailInExceptions,
                    config.ResponseBufferPool,
                    null,
                    config.MaxReplySize)
                {
                    CombineWrites = ConnectionMultiplexer.CombineWrites,
                };

                var context = new RespDatabaseContext(
                    new RespContext(config.CommandMap, database: 0)
                        .WithExecutor(new RespConnectionExecutor(connection, 0)));
                var credentials = !string.IsNullOrWhiteSpace(config.User) || !string.IsNullOrWhiteSpace(config.Password);
                var result = await RespHandshake.PerformAsync(
                    context,
                    config.User,
                    credentials ? config.Password : null,
                    ServerEndPoint.SanitizeClientName(_multiplexer.ClientName),
                    _defaultDatabase,
                    config.Protocol is null or RedisProtocol.Resp3,
                    config.TryHello(out _),
                    topology: null,
                    endpoint,
                    clientCache: null,
                    _multiplexer.GetFullLibraryName(),
                    _multiplexer.GetFullLibraryVersion(),
                    onAuthSuspect: null,
                    connectTimeout.Token,
                    server: null,
                    connectionType: ConnectionType.Interactive).ConfigureAwait(false);

                connection.CurrentDatabase = _defaultDatabase;
                connection.ConnectionId = result.ConnectionId;
                connection.RemoteAddress = connected.RemoteAddress;
                connection.OnPush = static _ => RespOutOfBandResult.NotRecognized;
                return connection;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
                throw new RedisConnectionException(
                    ConnectionFailureType.UnableToConnect,
                    CommandFlags.None,
                    $"The connection attempt for a lease did not complete in time (endpoint: {Format.ToString(endpoint)}, timeout: {config.ConnectTimeout}ms).",
                    null,
                    CommandStatus.WaitingToBeSent);
            }
            catch
            {
                if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        /// <summary>The executor a lease sends through: the endpoint executor, in its leased mode.</summary>
        /// <remarks>
        /// Not heartbeat-driven, and with no synchronous timeout: nothing on a lease is timed out by the client (see
        /// <see cref="RespConnectionLease"/>), and saying so keeps a synchronous caller from timing it out instead.
        /// </remarks>
        private RespEndpointExecutor CreateLeasedExecutor(EndPoint endpoint, int database) => new(
            static _ => throw new InvalidOperationException("A leased connection is never re-dialled."),
            database,
            endpoint,
            queueWhileDisconnected: false,
            () => _observed.TryGetValue(endpoint, out var features) ? features : null,
            StartProfile,
            _select,
            _multiplexer.RawConfig.ConnectTimeout,
            noConnection: (command, commandAndKey) => new RedisConnectionException(
                ConnectionFailureType.SocketClosed,
                CommandFlags.None,
                $"The leased connection to {Format.ToString(endpoint)} is closed, or its lease was disposed; take another lease. ({command})",
                null,
                CommandStatus.WaitingToBeSent),
            server: () => ModelledServer(endpoint))
        {
            Leased = true,
            ConfiguredRequestBufferPool = _multiplexer.RawConfig.RequestBufferPool,
        };

        /// <summary>
        /// The leased connections to one endpoint: those in use (counted against the cap), those pooled for reuse, and
        /// the callers waiting for one.
        /// </summary>
        internal sealed class LeasePool
        {
            /// <summary>How long a pooled connection may sit unused before it is closed.</summary>
            internal const int IdleTimeoutMilliseconds = 60_000;

            private readonly RespConnectionManager _owner;
            private readonly EndPoint _endpoint;
            private readonly int _max;
            // Roughly in arrival order, NOT guaranteed: SemaphoreSlim keeps its async waiters in a queue and hands a released
            // slot straight to the oldest (so a newcomer cannot barge in), but that is how it is built, not a documented
            // contract, and the woken continuations still race on the thread pool. Nothing here depends on the order.
            private readonly SemaphoreSlim _slots;
            private readonly CancellationTokenSource _closing = new();
            private readonly ConcurrentStack<IdleConnection> _idle = new();
            private readonly ConcurrentDictionary<long, Entry> _inUse = new();
            private long _nextId, _leaked;
            private int _waiting, _authGeneration, _handoffGeneration;

            internal LeasePool(RespConnectionManager owner, EndPoint endpoint)
            {
                _owner = owner;
                _endpoint = endpoint;
                _max = owner._multiplexer.RawConfig.MaxLeasedConnections;
                _slots = new SemaphoreSlim(_max, Math.Max(_max, 1));
            }

            internal EndPoint EndPoint => _endpoint;

            internal int Max => _max;

            /// <summary>Leases held now, including those whose connection is still being dialled.</summary>
            internal int InUse => _max - _slots.CurrentCount;

            internal int Waiting => Volatile.Read(ref _waiting);

            internal int Idle => _idle.Count;

            internal long Leaked => Volatile.Read(ref _leaked);

            internal ConnectionMultiplexer Multiplexer => _owner._multiplexer;

            /// <summary>Take a lease: a slot, then a pooled connection or a new one.</summary>
            /// <param name="template">The context the lease's <see cref="RespConnectionLease.Database"/> is built from.</param>
            /// <param name="timeout">How long to wait for a slot; null for the configured <c>AsyncTimeout</c>.</param>
            /// <param name="cancellationToken">Cancels the wait, and the dial.</param>
            internal async Task<RespConnectionLease> AcquireAsync(RespContext template, TimeSpan? timeout, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_closing.IsCancellationRequested) throw Disposed();

                var limit = timeout ?? TimeSpan.FromMilliseconds(_owner._multiplexer.AsyncTimeoutMilliseconds);
                if (_max == 0) throw Exhausted(TimeSpan.Zero);

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closing.Token);
                bool acquired;
                Interlocked.Increment(ref _waiting);
                try
                {
                    acquired = await _slots.WaitAsync(limit, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw Disposed(); // the pool closed under the waiter: the multiplexer is going away
                }
                finally
                {
                    Interlocked.Decrement(ref _waiting);
                }

                if (!acquired) throw Exhausted(limit);

                RespConnection? connection = null;
                try
                {
                    // read BEFORE dialling: a re-authentication that lands during the dial leaves this connection stamped
                    // older than the pool, so it is closed on release rather than pooled on credentials it may not have
                    // (the handoff generation likewise: a dial that overlaps a handoff may have reached the old server)
                    var generation = Volatile.Read(ref _authGeneration);
                    var handoff = Volatile.Read(ref _handoffGeneration);
                    connection = TakeIdle();
                    if (connection is null)
                    {
                        var dialled = await _owner.DialLeaseAsync(_endpoint, linked.Token).ConfigureAwait(false);
                        dialled.AuthGeneration = generation;
                        dialled.HandoffGeneration = handoff;
                        connection = dialled;
                    }

                    if (_closing.IsCancellationRequested) throw Disposed();

                    // the database the lease was asked for, NOT the one a pooled connection was left on: whether a SELECT is
                    // needed is decided per command against the connection's own CurrentDatabase, so a reused connection
                    // is never assumed to be on the default (or on anything)
                    var executor = _owner.CreateLeasedExecutor(_endpoint, template.Database < 0 ? _owner._defaultDatabase : template.Database);
                    executor.AdoptLeased(connection);
                    var id = Interlocked.Increment(ref _nextId);
                    var lease = new RespConnectionLease(this, id, executor, template);
                    _inUse[id] = new Entry(lease, connection);
                    return lease;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _closing.IsCancellationRequested)
                {
                    if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
                    _slots.Release();
                    throw Disposed();
                }
                catch
                {
                    if (connection is not null) await connection.DisposeAsync().ConfigureAwait(false);
                    _slots.Release();
                    throw;
                }
            }

            /// <summary>Give a lease's slot back, and its connection to the pool if it is clean.</summary>
            internal void Release(long id, RespEndpointExecutor executor, bool clean)
            {
                if (!_inUse.TryRemove(id, out _)) return; // already reclaimed: a dispose, or the leak sweep

                var connection = executor.DetachLeased();
                if (clean
                    && connection is { IsClosed: false, PendingCount: 0 }
                    && IsCurrent(connection)
                    && !_closing.IsCancellationRequested
                    && _idle.Count < _max)
                {
                    _idle.Push(new IdleConnection(connection, Environment.TickCount));
                }
                else if (connection is not null)
                {
                    _ = connection.DisposeAsync();
                }

                _slots.Release();
            }

            private RespConnection? TakeIdle()
            {
                while (_idle.TryPop(out var idle))
                {
                    if (!idle.Connection.IsClosed && idle.Connection.PendingCount == 0 && IsCurrent(idle.Connection)) return idle.Connection;
                    _ = idle.Connection.DisposeAsync();
                }

                return null;
            }

            /// <summary>
            /// Whether a connection has authenticated with the pool's current credentials, and was dialled since the last
            /// handoff.
            /// </summary>
            private bool IsCurrent(RespConnection connection)
                => connection is not RespClientConnection client
                || (client.AuthGeneration == Volatile.Read(ref _authGeneration)
                    && client.HandoffGeneration == Volatile.Read(ref _handoffGeneration));

            /// <summary>
            /// The server behind this endpoint is being replaced (a maintenance <c>MOVING</c> handoff) or has been demoted:
            /// close the pooled connections now, and those in use when their leases are released.
            /// </summary>
            /// <returns>How many pooled connections were closed.</returns>
            /// <remarks>
            /// <para>
            /// <b>Pooled connections</b> may still reach the old server, so they are closed rather than handed to the next
            /// lease, which dials instead (and follows the handoff target, if the <c>MOVING</c> named one).
            /// </para>
            /// <para>
            /// <b>A connection in use is left alone.</b> It may be blocked, and closing it under a reply that has already
            /// popped an item would lose that item; the server closes it when the handoff completes, or the caller
            /// finishes first. Either way, it was dialled before the handoff, so its release closes it instead of pooling it.
            /// </para>
            /// </remarks>
            internal int Retire()
            {
                Interlocked.Increment(ref _handoffGeneration);
                var closed = 0;
                while (_idle.TryPop(out var idle))
                {
                    _ = idle.Connection.DisposeAsync();
                    closed++;
                }

                return closed;
            }

            /// <summary>
            /// New credentials: re-authenticate the pooled connections now, and queue <c>AUTH</c> on those in use.
            /// </summary>
            /// <param name="render">Renders the <c>AUTH</c> on a context over one connection.</param>
            /// <param name="flags">The caller's flags.</param>
            /// <param name="awaited">
            /// Where the pooled connections' <c>AUTH</c>s go for the caller to await; null to observe them here (an ad-hoc
            /// <c>AUTH</c> mirrored from <c>IServer</c>, which nothing awaits).
            /// </param>
            /// <returns>How many in-use leases had <c>AUTH</c> queued: issued, not awaited.</returns>
            /// <remarks>
            /// <para>
            /// <b>Pooled connections</b> are taken out of the pool while they authenticate, so that no lease gets one
            /// half-way, and go back only if the server accepted it; one that refuses is closed, and the next lease dials
            /// with the configured credentials.
            /// </para>
            /// <para>
            /// <b>A connection in use</b> gets the <c>AUTH</c> pipelined on it like any command, between the caller's own.
            /// If it is blocked (a <c>BLPOP</c>, say), the server runs the <c>AUTH</c> as soon as the block ends, before
            /// anything the caller sends next. That is as soon as the server allows: it will not run a command from a
            /// blocked client, and waking the block would hand the caller a timeout they did not ask for. So it is not
            /// awaited - it may take as long as the caller's block - and a failure is logged.
            /// </para>
            /// <para>
            /// <b>The stamp is set by the reply's handler</b>, on the read loop, not by a continuation: replies are read in
            /// order, so by the time any later reply on that connection completes - and certainly by the time its lease is
            /// drained and disposed - the connection already says it has the new credentials. A continuation could run
            /// after the dispose, and close a connection that was fine. One still unstamped when its lease is disposed is
            /// closed, not pooled.
            /// </para>
            /// </remarks>
            internal int Reauthenticate(Func<RespContext, RespRequestFrame> render, CommandFlags flags, List<PendingAuth>? awaited)
            {
                var generation = Interlocked.Increment(ref _authGeneration);
                flags |= CommandFlagsInternal.InternalCallFlag;

                List<IdleConnection>? pooled = null;
                while (_idle.TryPop(out var idle))
                {
                    (pooled ??= new()).Add(idle);
                }

                if (pooled is not null)
                {
                    foreach (var idle in pooled)
                    {
                        var task = ReauthenticateIdleAsync(idle.Connection, render, flags, generation);
                        if (awaited is not null)
                        {
                            awaited.Add(new(task, _endpoint, ConnectionType.Interactive));
                        }
                        else
                        {
                            _ = Observe(task);
                        }
                    }
                }

                var issued = 0;
                foreach (var pair in _inUse)
                {
                    if (!pair.Value.Lease.TryGetTarget(out var lease)
                        || lease.Executor.LeasedConnection is not RespClientConnection { IsClosed: false } connection)
                    {
                        continue;
                    }

                    _ = Observe(SendAuth(lease.Executor, connection, render, flags, generation));
                    issued++;
                }

                return issued;
            }

            /// <summary>Render and send one <c>AUTH</c>, stamping the connection from the reply's handler.</summary>
            private Task SendAuth(RespExecutorBase executor, RespConnection connection, Func<RespContext, RespRequestFrame> render, CommandFlags flags, int generation)
            {
                try
                {
                    var context = new RespContext(_owner._multiplexer.CommandMap, database: -1).WithExecutor(executor);
                    var frame = render(context);
                    return context.SendAsync(ref frame, flags, new StampOnSuccess(connection, generation)).AsTask();
                }
                catch (Exception ex)
                {
                    return Task.FromException(ex); // a render or send that throws is that connection's failure, not the caller's
                }
            }

            private async Task ReauthenticateIdleAsync(RespConnection connection, Func<RespContext, RespRequestFrame> render, CommandFlags flags, int generation)
            {
                try
                {
                    if (connection.IsClosed) throw new RedisConnectionException(ConnectionFailureType.SocketClosed, CommandFlags.None, "The pooled connection was closed.", null, CommandStatus.WaitingToBeSent);
                    await SendAuth(new RespConnectionExecutor(connection, 0), connection, render, flags, generation).ConfigureAwait(false);
                }
                catch
                {
                    _ = connection.DisposeAsync();
                    throw;
                }

                if (!_closing.IsCancellationRequested && _idle.Count < _max && IsCurrent(connection))
                {
                    _idle.Push(new IdleConnection(connection, Environment.TickCount));
                }
                else
                {
                    _ = connection.DisposeAsync(); // closing, full, or a newer generation arrived while this one authenticated
                }
            }

            /// <summary>Reads an <c>AUTH</c> reply; reaching <see cref="Parse"/> at all means it succeeded (errors throw first).</summary>
            private sealed class StampOnSuccess(RespConnection connection, int generation) : IRespHandler<bool>
            {
                public bool Parse(ref RespReader reader)
                {
                    // never moves a connection backwards past a newer generation it already has
                    if (connection is RespClientConnection client && client.AuthGeneration < generation) client.AuthGeneration = generation;
                    return true;
                }
            }

            private async Task Observe(Task task)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _owner._multiplexer.Logger?.LogWarningReauthenticateFailed(ex, $"{Format.ToString(_endpoint)}/leased");
                }
            }

            /// <summary>The heartbeat's pass: leaks, and idle connections past their time. Commands on a lease are not timed out.</summary>
            internal void OnHeartbeat()
            {
                foreach (var pair in _inUse)
                {
                    var entry = pair.Value;
                    if (entry.Lease.TryGetTarget(out _)) continue;

                    // collected without being disposed: nothing can send on the connection any more, so it is safe to
                    // close - but not to pool, since what it was left doing is unknown
                    if (!_inUse.TryRemove(pair.Key, out _)) continue;
                    Interlocked.Increment(ref _leaked);
                    _ = entry.Connection.DisposeAsync();
                    _slots.Release();
                    _owner._multiplexer.Logger?.LogWarningLeaseLeaked(
                        Format.ToString(_endpoint),
                        entry.AcquiredAt is { } stack ? " It was taken at:" + Environment.NewLine + stack : "");
                }

                if (_idle.IsEmpty) return;
                var now = Environment.TickCount;
                List<IdleConnection>? keep = null;
                while (_idle.TryPop(out var idle))
                {
                    if (idle.Connection.IsClosed || unchecked(now - idle.SinceTicks) > IdleTimeoutMilliseconds)
                    {
                        _ = idle.Connection.DisposeAsync();
                    }
                    else
                    {
                        (keep ??= new()).Add(idle);
                    }
                }

                if (keep is null) return;
                for (var i = keep.Count - 1; i >= 0; i--) _idle.Push(keep[i]);
            }

            /// <summary>The multiplexer is going away: close everything, in use or not, and fail whoever is waiting.</summary>
            internal void Dispose()
            {
                try
                {
                    _closing.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                foreach (var pair in _inUse)
                {
                    if (_inUse.TryRemove(pair.Key, out var entry)) _ = entry.Connection.DisposeAsync();
                }

                while (_idle.TryPop(out var idle)) _ = idle.Connection.DisposeAsync();
            }

            /// <summary>What a caller who cannot get a lease is told: exactly which setting to look at, and why.</summary>
            private RedisTimeoutException Exhausted(TimeSpan waited)
            {
                var message = _max == 0
                    ? $"Leasing connections to {Format.ToString(_endpoint)} is turned off: ConfigurationOptions.MaxLeasedConnections (configuration `maxLeased`) is 0."
                    : $"Timed out after {(long)waited.TotalMilliseconds}ms waiting to lease a connection to {Format.ToString(_endpoint)}: "
                        + $"{InUse} of {_max} leased connections are in use (ConfigurationOptions.MaxLeasedConnections, configuration `maxLeased={_max}`). "
                        + "Each in-flight Blocking* call and each undisposed RespConnectionLease holds one; dispose leases when done, or raise the limit. "
                        + $"Waiting: {Waiting}; leaked (collected without being disposed): {Leaked}.";
                return new RedisTimeoutException(CommandFlags.None, message, CommandStatus.WaitingToBeSent);
            }

            private ObjectDisposedException Disposed()
                => new(nameof(ConnectionMultiplexer), $"The multiplexer was disposed while leasing a connection to {Format.ToString(_endpoint)}.");

            /// <summary>One lease in use: weakly, so that a lease nobody disposed can still be collected and reclaimed.</summary>
            private sealed class Entry(RespConnectionLease lease, RespConnection connection)
            {
                public WeakReference<RespConnectionLease> Lease { get; } = new(lease);

                // the connection, strongly: the leak sweep has to be able to close it once the lease is gone
                public RespConnection Connection { get; } = connection;

#if DEBUG
                public string? AcquiredAt { get; } = Environment.StackTrace;
#else
                public string? AcquiredAt => null;
#endif
            }

            private readonly struct IdleConnection(RespConnection connection, int sinceTicks)
            {
                public RespConnection Connection { get; } = connection;

                public int SinceTicks { get; } = sinceTicks;
            }
        }
    }
}
