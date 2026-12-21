using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using RESPite;
using RESPite.Messages;
using StackExchange.Redis.Protocol;

namespace StackExchange.Redis;

/// <content>The blocking sorted-set commands, each on a connection leased for the call.</content>
public static partial class SortedSets
{
    /// <summary>BZPOPMIN / BZPOPMAX: take the lowest (or highest) scored member of the first of several sorted sets that has one, waiting until one does.</summary>
    /// <param name="sortedSets">The sorted-set command group.</param>
    /// <param name="keys">The keys to try, in order.</param>
    /// <param name="timeout">How long the server waits for a member; <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> for ever.</param>
    /// <param name="order">Which end to take from: <see cref="Order.Ascending"/> the lowest score, <see cref="Order.Descending"/> the highest.</param>
    /// <param name="flags">Command flags.</param>
    /// <param name="cancellationToken">Cancels the wait: a command already blocking on the server is released with <c>CLIENT UNBLOCK</c>.</param>
    /// <returns>The key that answered and the one member taken from it; <see cref="SortedSetPopResult.Null"/> if the wait timed out.</returns>
    /// <remarks>
    /// Runs on a connection leased for the call (see <see cref="RespConnectionLease"/>), so it does not hold up the shared
    /// connection; it does hold one of the server's <see cref="ConfigurationOptions.MaxLeasedConnections"/> until it returns.
    /// </remarks>
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public static ValueTask<SortedSetPopResult> BlockingPopAsync(this RedisSortedSets sortedSets, ReadOnlySpan<RedisKey> keys, TimeSpan timeout, Order order = Order.Ascending, CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default)
    {
        if (keys.IsEmpty) throw new ArgumentOutOfRangeException(nameof(keys), "keys must have a size of at least 1");
        var command = order == Order.Descending ? RedisCommand.BZPOPMAX : RedisCommand.BZPOPMIN;
        return BlockingCommands.SendAsync(
            sortedSets.Context,
            keys[0],
            command,
            timeout,
            flags,
            new BlockingPopState(command, keys.ToArray(), 0, order, BlockingCommands.Seconds(timeout)),
            static (db, state, flags, cancellationToken) => db.Raw.SendAsync(
                $"{state.Command}{(ReadOnlySpan<RedisKey>)state.Keys}{state.Timeout}",
                flags,
                BlockingPopHandler.Instance,
                cancellationToken),
            cancellationToken).Unprefix(sortedSets.Context);
    }

    /// <summary>BZMPOP: take up to <paramref name="count"/> members from the first of several sorted sets that has any, waiting until one does.</summary>
    /// <param name="sortedSets">The sorted-set command group.</param>
    /// <param name="keys">The keys to try, in order.</param>
    /// <param name="count">How many to take from whichever key answers.</param>
    /// <param name="timeout">How long the server waits for a member; <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> for ever.</param>
    /// <param name="order">Which end to take from: <see cref="Order.Ascending"/> the lowest scores, <see cref="Order.Descending"/> the highest.</param>
    /// <param name="flags">Command flags.</param>
    /// <param name="cancellationToken">Cancels the wait: a command already blocking on the server is released with <c>CLIENT UNBLOCK</c>.</param>
    /// <returns>The key that answered and what was taken from it; <see cref="SortedSetPopResult.Null"/> if the wait timed out.</returns>
    /// <remarks>
    /// Runs on a connection leased for the call (see <see cref="RespConnectionLease"/>), so it does not hold up the shared
    /// connection; it does hold one of the server's <see cref="ConfigurationOptions.MaxLeasedConnections"/> until it returns.
    /// </remarks>
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public static ValueTask<SortedSetPopResult> BlockingPopAsync(this RedisSortedSets sortedSets, ReadOnlySpan<RedisKey> keys, long count, TimeSpan timeout, Order order = Order.Ascending, CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default)
    {
        if (keys.IsEmpty) throw new ArgumentOutOfRangeException(nameof(keys), "keys must have a size of at least 1");
        return BlockingCommands.SendAsync(
            sortedSets.Context,
            keys[0],
            RedisCommand.BZMPOP,
            timeout,
            flags,
            new BlockingPopState(RedisCommand.BZMPOP, keys.ToArray(), count, order, BlockingCommands.Seconds(timeout)),
            static (db, state, flags, cancellationToken) => db.Raw.SendAsync<SortedSetPopResult>(
                $"{RedisCommand.BZMPOP}{state.Timeout}{state.Keys.Length}{(ReadOnlySpan<RedisKey>)state.Keys}{(state.Order == Order.Descending ? RespLiterals.Max : RespLiterals.Min)}{RespLiterals.Count}{state.Count}",
                flags,
                cancellationToken: cancellationToken),
            cancellationToken).Unprefix(sortedSets.Context);
    }

    private sealed class BlockingPopState(RedisCommand command, RedisKey[] keys, long count, Order order, RedisValue timeout)
    {
        public RedisCommand Command { get; } = command;

        public RedisKey[] Keys { get; } = keys; // copied: the caller's span does not survive the wait for a lease

        public long Count { get; } = count;

        public Order Order { get; } = order;

        public RedisValue Timeout { get; } = timeout;
    }

    /// <summary><c>BZPOPMIN</c>/<c>BZPOPMAX</c>: the key that answered, its one member and that member's score, or a null for a timeout.</summary>
    internal sealed class BlockingPopHandler : IRespHandler<SortedSetPopResult>
    {
        public static BlockingPopHandler Instance { get; } = new();

        private BlockingPopHandler()
        {
        }

        public SortedSetPopResult Parse(ref RespReader reader)
        {
            if (reader.IsNull) return SortedSetPopResult.Null; // RESP2 *-1, RESP3 _: the wait timed out
            if (reader.IsAggregate && reader.AggregateLength() == 3
                && reader.TryMoveNext() && reader.IsScalar)
            {
                var key = reader.ReadRedisKey();
                if (reader.TryMoveNext() && reader.IsScalar)
                {
                    var member = reader.ReadRedisValue();
                    if (reader.TryMoveNext() && reader.IsScalar && reader.TryReadDouble(out var score))
                    {
                        return new SortedSetPopResult(key, [new SortedSetEntry(member, score)]);
                    }
                }
            }

            throw new RespException("Unexpected reply to a blocking sorted-set pop: expected [key, member, score] or null.");
        }
    }
}
