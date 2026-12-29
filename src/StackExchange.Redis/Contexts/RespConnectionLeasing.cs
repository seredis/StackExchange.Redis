using System;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using RESPite;

namespace StackExchange.Redis
{
    /// <summary>Taking a <see cref="RespConnectionLease"/>: a dedicated connection to one server.</summary>
    // RS0026: the overloads are told apart by their leading parameter (a key, or an endpoint), which has no default.
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple overloads with optional parameters", Justification = "Overloads differ in a leading parameter that has no default")]
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public static class RespConnectionLeasing
    {
        /// <summary>Lease a dedicated connection to the server that <paramref name="key"/> routes to.</summary>
        /// <param name="context">The context to lease from: its routing decides the server, and the lease keeps its database and key prefix.</param>
        /// <param name="key">The key whose server to lease; <see cref="RedisKey.Null"/> for any server the context would use.</param>
        /// <param name="flags">Routing flags (for example <see cref="CommandFlags.DemandReplica"/>).</param>
        /// <param name="timeout">How long to wait for a free slot; null for the configured <c>AsyncTimeout</c>.</param>
        /// <param name="cancellationToken">Cancels the wait, and the dial.</param>
        /// <remarks>
        /// <para>
        /// <b>Not from a batch or a transaction</b>, which send nothing until executed, and so have no connection to lend.
        /// </para>
        /// <para>
        /// <b>From a context that is already on a lease</b>, this hands back that same connection, owning nothing:
        /// disposing it does not end the outer lease. That is what lets a blocking command - which leases for itself -
        /// run on a lease you hold.
        /// </para>
        /// </remarks>
        public static ValueTask<RespConnectionLease> LeaseConnectionAsync(
            this RespDatabaseContext context,
            RedisKey key,
            CommandFlags flags = CommandFlags.None,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
            => LeaseAsync(context.Raw, key, CommandFor(flags), flags, timeout, cancellationToken);

        /// <summary>Lease a dedicated connection to the server that <paramref name="key"/> routes to, in the default database.</summary>
        /// <inheritdoc cref="LeaseConnectionAsync(RespDatabaseContext, RedisKey, CommandFlags, TimeSpan?, CancellationToken)"/>
        /// <param name="multiplexer">The multiplexer to lease from.</param>
        /// <param name="key">The key whose server to lease; <see cref="RedisKey.Null"/> for any server.</param>
        /// <param name="flags">Routing flags (for example <see cref="CommandFlags.DemandReplica"/>).</param>
        /// <param name="timeout">How long to wait for a free slot; null for the configured <c>AsyncTimeout</c>.</param>
        /// <param name="cancellationToken">Cancels the wait, and the dial.</param>
        public static ValueTask<RespConnectionLease> LeaseConnectionAsync(
            this IConnectionMultiplexer multiplexer,
            RedisKey key,
            CommandFlags flags = CommandFlags.None,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            if (multiplexer is null) throw new ArgumentNullException(nameof(multiplexer));
            return LeaseAsync(multiplexer.GetDatabaseContext().Raw, key, CommandFor(flags), flags, timeout, cancellationToken);
        }

        /// <summary>Lease a dedicated connection to a specific server, in the default database.</summary>
        /// <param name="multiplexer">The multiplexer to lease from.</param>
        /// <param name="endpoint">The server: one the multiplexer knows.</param>
        /// <param name="timeout">How long to wait for a free slot; null for the configured <c>AsyncTimeout</c>.</param>
        /// <param name="cancellationToken">Cancels the wait, and the dial.</param>
        public static ValueTask<RespConnectionLease> LeaseConnectionAsync(
            this IConnectionMultiplexer multiplexer,
            EndPoint endpoint,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            if (multiplexer is null) throw new ArgumentNullException(nameof(multiplexer));
            if (endpoint is null) throw new ArgumentNullException(nameof(endpoint));
            var template = multiplexer.GetDatabaseContext().Raw;
            var muxer = template.Executor?.LeasingMultiplexer ?? throw NoMultiplexer();
            if (Array.IndexOf(muxer.GetEndPoints(), endpoint) < 0)
            {
                throw new ArgumentException($"{Format.ToString(endpoint)} is not one of this multiplexer's servers.", nameof(endpoint));
            }

            return new(muxer.Connections.LeasePoolFor(endpoint).AcquireAsync(template, timeout, cancellationToken));
        }

        /// <summary>
        /// Routing for a lease nobody has said the purpose of: as a write - so a primary - unless the flags ask for a
        /// replica, in which case as a read.
        /// </summary>
        private static RedisCommand CommandFor(CommandFlags flags)
            => (flags & (CommandFlags.DemandReplica | CommandFlags.PreferReplica)) != 0 ? RedisCommand.GET : RedisCommand.SET;

        /// <summary>Lease for a command: routed as that command would be, so a blocking pop (a write) reaches a primary.</summary>
        internal static ValueTask<RespConnectionLease> LeaseAsync(
            RespContext context, RedisKey key, RedisCommand command, CommandFlags flags, TimeSpan? timeout, CancellationToken cancellationToken)
        {
            var executor = context.Executor ?? throw NoMultiplexer();
            if (RespConnectionLease.Of(executor) is { } existing) return new(existing.Borrow(context));
            if (executor.Accumulates)
            {
                throw new NotSupportedException(
                    "A batch or transaction cannot lease a connection: it sends nothing until it is executed. Lease from the database context instead.");
            }

            return AcquireAsync(context, executor, key, command, flags, timeout, cancellationToken);

            static async ValueTask<RespConnectionLease> AcquireAsync(
                RespContext context, RespExecutorBase executor, RedisKey key, RedisCommand command, CommandFlags flags, TimeSpan? timeout, CancellationToken cancellationToken)
            {
                if (executor.LeasingMultiplexer is null) throw NoMultiplexer();
                var prefixed = context.PrefixKey(in key);

                // the server's own multiplexer where routing names one: under a multi-group connection that is the
                // member it was routed through, which the group's active member may no longer be by the time we ask
                // (no tuple here: the library must not reference System.ValueTuple; see SanityChecks)
                var resolved = executor.ResolveFor(in prefixed, command, flags) switch
                {
                    RespEndpointExecutor direct => direct,
                    RespDatabaseExecutor view => view.Inner,
                    _ => null,
                };
                var endpoint = resolved?.EndPoint;
                var muxer = resolved?.Multiplexer;

                if (endpoint is null)
                {
                    endpoint = await executor.IdentifyEndpointAsync(prefixed, flags, cancellationToken).ConfigureAwait(false);
                    muxer = executor.LeasingMultiplexer;

                    // a group that moved on between the two questions: the endpoint is not this member's to lease
                    if (muxer is not null && endpoint is not null && Array.IndexOf(muxer.GetEndPoints(), endpoint) < 0) endpoint = null;
                }

                if (endpoint is null || muxer is null)
                {
                    throw new RedisConnectionException(
                        ConnectionFailureType.UnableToResolvePhysicalConnection,
                        flags,
                        "No server is available to lease a connection to.",
                        null,
                        CommandStatus.WaitingToBeSent);
                }

                return await muxer.Connections.LeasePoolFor(endpoint).AcquireAsync(context, timeout, cancellationToken).ConfigureAwait(false);
            }
        }

        private static InvalidOperationException NoMultiplexer()
            => new("This context is not connected to a multiplexer, so it has no connection to lease.");
    }
}
