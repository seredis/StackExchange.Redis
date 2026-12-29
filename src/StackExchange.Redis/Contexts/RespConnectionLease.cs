using System;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using RESPite;
using RESPite.Messages;
using RESPite.Operations;
using StackExchange.Redis.Protocol;

namespace StackExchange.Redis
{
    /// <summary>
    /// A dedicated connection to one server, held until disposed: for commands that cannot share the multiplexed
    /// connection, because they block it (<c>BLPOP</c> and friends) or count what was written on it (<c>WAIT</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Taken from a pool, and capped.</b> Each server has its own pool, and at most
    /// <see cref="ConfigurationOptions.MaxLeasedConnections"/> leases to it at once; a caller who cannot get one in time
    /// is told so, naming that setting. Disposing a lease gives its connection back to the pool when it is clean, and
    /// closes it when it is not (a command still running that could not be released).
    /// </para>
    /// <para>
    /// <b>One socket, one server.</b> Nothing on a lease is routed: <c>MOVED</c> and <c>ASK</c> surface as errors, as
    /// they would for any connection pinned to a server, and there is no client-side caching and no pub/sub. A lease
    /// whose connection is lost is not re-dialled: its next command fails, and the caller takes a new lease. A
    /// maintenance handoff or a demotion does not close a lease in use (the server closes it when the handoff
    /// completes), but its connection is closed when the lease is disposed, rather than pooled.
    /// </para>
    /// <para>
    /// <b>Commands on one lease share its socket, in order.</b> They may be sent concurrently and are pipelined, but a
    /// blocking command holds the line for everything sent after it, as it would on any single connection.
    /// </para>
    /// <para>
    /// <b>No command timeout.</b> Commands on a lease are not timed out by the client: a blocking command waits as long as
    /// the server holds it, and the caller's cancellation token is the way out. (Only taking the lease has a timeout.)
    /// </para>
    /// <para>
    /// <b>Dispose it.</b> A lease that is collected without being disposed is reclaimed by the heartbeat - its connection
    /// closed, never pooled, and counted as leaked - but until then it holds one of the server's slots.
    /// </para>
    /// </remarks>
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public sealed class RespConnectionLease : IAsyncDisposable, IDisposable
    {
        private readonly RespConnectionManager.LeasePool? _pool; // null for a borrowed view, which owns nothing
        private readonly long _id;
        private readonly RespEndpointExecutor _executor;

        /// <summary>The executor over this lease's connection, for the pool's own traffic (re-authentication).</summary>
        internal RespEndpointExecutor Executor => _executor;
        private readonly RespContext _template;
        private int _disposed;

        internal RespConnectionLease(
            RespConnectionManager.LeasePool pool, long id, RespEndpointExecutor executor, RespContext template)
        {
            _pool = pool;
            _id = id;
            _executor = executor;
            _template = Template(template);
            EndPoint = pool.EndPoint;

            // the executor holds the lease, so that every context handed out keeps it alive: the leak sweep must not
            // reclaim a connection somebody can still send on just because they dropped the lease itself
            executor.LeaseOwner = this;
        }

        private RespConnectionLease(RespConnectionLease owner, RespContext template)
        {
            _pool = null;
            _executor = owner._executor;
            _template = Template(template);
            EndPoint = owner.EndPoint;
        }

        /// <summary>
        /// The caller's context, kept for its database, key prefix and command map, without its cache or its executor:
        /// <see cref="Build"/> supplies the lease's own executor. Keeping the caller's would mean re-pointing it at
        /// another database first, which a multi-group connection's executor cannot do.
        /// </summary>
        private static RespContext Template(RespContext template) => template.WithoutCache().WithExecutor(null);

        /// <summary>The server this lease is connected to.</summary>
        public EndPoint EndPoint { get; }

        /// <summary>The keyspace commands on this connection, in the database (and with the key prefix) it was leased for.</summary>
        public RespDatabaseContext Database => new(Build(_template));

        /// <summary>The keyspace commands on this connection, in another database.</summary>
        /// <param name="db">The database; a <c>SELECT</c> goes ahead of a command when the connection is elsewhere.</param>
        public RespDatabaseContext GetDatabaseContext(int db) => new(Build(_template.WithDatabase(db)));

        /// <summary>The server commands on this connection.</summary>
        public RespServerContext Server => new(Build(_template.WithoutKeyPrefix().WithDatabase(-1)));

        /// <summary>
        /// <c>WAIT</c>: wait until the writes made on this connection have been acknowledged by at least
        /// <paramref name="numReplicas"/> replicas, or <paramref name="timeout"/> passes.
        /// </summary>
        /// <param name="numReplicas">How many replicas must acknowledge.</param>
        /// <param name="timeout">How long the server waits; <see cref="TimeSpan.Zero"/> waits for ever.</param>
        /// <param name="cancellationToken">Cancels the wait.</param>
        /// <returns>How many replicas acknowledged the writes made on this connection.</returns>
        /// <remarks>
        /// Only meaningful on a lease: <c>WAIT</c> counts the writes of the connection it is sent on, and a lease is the
        /// only connection whose writes are yours alone.
        /// </remarks>
        public async ValueTask<long> WaitAsync(int numReplicas, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            return await Server.Raw.SendAsync<long>(
                $"{RedisCommand.WAIT}{numReplicas}{timeout:msblock}", cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// <c>WAITAOF</c>: wait until the writes made on this connection have been written to the append-only file locally
        /// and by at least <paramref name="numReplicas"/> replicas, or <paramref name="timeout"/> passes.
        /// </summary>
        /// <param name="numLocal">1 to require the local append-only file, 0 not to.</param>
        /// <param name="numReplicas">How many replicas must have written them to their append-only file.</param>
        /// <param name="timeout">How long the server waits; <see cref="TimeSpan.Zero"/> waits for ever.</param>
        /// <param name="cancellationToken">Cancels the wait.</param>
        public ValueTask<WaitAofResult> WaitAofAsync(int numLocal, int numReplicas, TimeSpan timeout, CancellationToken cancellationToken = default)
            => Server.Raw.SendAsync(
                $"{RedisCommand.WAITAOF}{numLocal}{numReplicas}{timeout:msblock}", handler: WaitAofHandler.Instance, cancellationToken: cancellationToken);

        /// <summary>Give the lease back: its connection to the pool when it is clean, closed when it is not.</summary>
        /// <remarks>
        /// A command still waiting for its reply - a blocking one whose caller gave up, say - is released on the server
        /// with <c>CLIENT UNBLOCK</c> first, and the connection pooled once its reply has drained; if that cannot be done
        /// promptly, the connection is closed instead.
        /// </remarks>
        public ValueTask DisposeAsync()
        {
            if (_pool is null || Interlocked.Exchange(ref _disposed, 1) != 0) return default;
            return ReleaseAsync(_pool);
        }

        /// <inheritdoc cref="DisposeAsync"/>
        /// <remarks>Does not wait: a connection that needs releasing first is released in the background.</remarks>
        public void Dispose()
        {
            if (_pool is null || Interlocked.Exchange(ref _disposed, 1) != 0) return;
            var connection = _executor.LeasedConnection;
            if (connection is null or { IsClosed: true } or { PendingCount: 0 })
            {
                _pool.Release(_id, _executor, clean: connection is { IsClosed: false });
            }
            else
            {
                _ = ReleaseAsync(_pool).AsTask();
            }
        }

        /// <summary>A view of this lease for a context that is already on it: its connection, owning nothing.</summary>
        internal RespConnectionLease Borrow(RespContext template) => new(this, template);

        /// <summary>Whether a context's executor is this lease's: commands sent through it are already on the lease.</summary>
        internal static RespConnectionLease? Of(RespExecutorBase? executor) => executor switch
        {
            RespEndpointExecutor { Leased: true, LeaseOwner: RespConnectionLease lease } => lease,
            RespDatabaseExecutor { Inner: { Leased: true, LeaseOwner: RespConnectionLease lease } } => lease,
            _ => null,
        };

        /// <summary>A context on this lease's connection; refused once the lease is disposed.</summary>
        private RespContext Build(RespContext context)
        {
            if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(RespConnectionLease));
            return context.WithExecutor(_executor.WithDatabase(context.Database));
        }

        private async ValueTask ReleaseAsync(RespConnectionManager.LeasePool pool)
        {
            var connection = _executor.LeasedConnection;
            var clean = connection is { IsClosed: false };
            if (clean && connection!.PendingCount != 0)
            {
                clean = await QuiesceAsync(pool, connection).ConfigureAwait(false);
            }

            pool.Release(_id, _executor, clean);
        }

        /// <summary>Release whatever the server is still holding this connection for, and wait for its replies to drain.</summary>
        private async ValueTask<bool> QuiesceAsync(RespConnectionManager.LeasePool pool, RespConnection connection)
        {
            var muxer = pool.Multiplexer;
            if (connection is RespClientConnection { ConnectionId: { } id } && muxer.CommandMap.IsAvailable(RedisCommand.CLIENT))
            {
                try
                {
                    // on the SHARED connection: this one is the one that is stuck. CLIENT UNBLOCK ... TIMEOUT makes the
                    // blocked command reply as if it had timed out (a null), which is what lets the connection be reused
                    await muxer.Connections.ServerContext(EndPoint).Raw.SendAsync<long>(
                        $"{RedisCommand.CLIENT}{RespLiterals.Unblock}{id}{RespLiterals.Timeout}",
                        CommandFlagsInternal.InternalCallFlag | CommandFlags.NoRedirect).ConfigureAwait(false);
                }
                catch (Exception) when (!muxer.IsDisposed)
                {
                    // an older server, a proxy, a command map without it: the connection is closed instead
                    return false;
                }
            }

            var deadline = Environment.TickCount + Math.Max(muxer.AsyncTimeoutMilliseconds, 1000);
            while (!connection.IsClosed && connection.PendingCount != 0)
            {
                if (unchecked(Environment.TickCount - deadline) > 0) return false;
                await Task.Delay(QuiescePollMilliseconds).ConfigureAwait(false);
            }

            return !connection.IsClosed;
        }

        private const int QuiescePollMilliseconds = 5;
    }

    /// <summary>Reads <c>WAITAOF</c>'s two counts straight off the reply: no array, and no state machine around the send.</summary>
    internal sealed class WaitAofHandler : IRespHandler<WaitAofResult>
    {
        public static WaitAofHandler Instance { get; } = new();

        private WaitAofHandler()
        {
        }

        public WaitAofResult Parse(ref RespReader reader)
        {
            if (reader.IsAggregate && reader.AggregateLength() == 2
                && reader.TryMoveNext() && reader.TryReadInt64(out var local)
                && reader.TryMoveNext() && reader.TryReadInt64(out var replicas))
            {
                return new WaitAofResult(local, replicas);
            }

            throw new RespException("Unexpected reply to WAITAOF: expected two counts.");
        }
    }

    /// <summary>What <c>WAITAOF</c> reports: how many append-only files the writes reached.</summary>
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public readonly struct WaitAofResult
    {
        internal WaitAofResult(long local, long replicas)
        {
            Local = local;
            Replicas = replicas;
        }

        /// <summary>1 if the local append-only file has the writes, else 0.</summary>
        public long Local { get; }

        /// <summary>How many replicas have the writes in their append-only file.</summary>
        public long Replicas { get; }

        /// <inheritdoc/>
        public override string ToString() => $"local: {Local}, replicas: {Replicas}";
    }
}
