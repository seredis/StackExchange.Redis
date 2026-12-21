using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using RESPite;
using RESPite.Messages;
using StackExchange.Redis.Protocol;

namespace StackExchange.Redis;

/// <content>The blocking list commands, each on a connection leased for the call.</content>
public static partial class Lists
{
    /// <summary>BLPOP: take one element from the head of the first of several lists that has one, waiting until one does.</summary>
    /// <param name="lists">The list command group.</param>
    /// <param name="keys">The keys to try, in order.</param>
    /// <param name="timeout">How long the server waits for an element; <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> for ever.</param>
    /// <param name="flags">Command flags.</param>
    /// <param name="cancellationToken">Cancels the wait: a command already blocking on the server is released with <c>CLIENT UNBLOCK</c>.</param>
    /// <returns>The key that answered and the one element taken from it; <see cref="ListPopResult.Null"/> if the wait timed out.</returns>
    /// <remarks>
    /// Runs on a connection leased for the call (see <see cref="RespConnectionLease"/>), so it does not hold up the shared
    /// connection; it does hold one of the server's <see cref="ConfigurationOptions.MaxLeasedConnections"/> until it returns.
    /// </remarks>
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public static ValueTask<ListPopResult> BlockingLeftPopAsync(this RedisLists lists, ReadOnlySpan<RedisKey> keys, TimeSpan timeout, CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default)
        => BlockingPop(lists, keys, timeout, left: true, flags, cancellationToken);

    /// <summary>BRPOP: take one element from the tail of the first of several lists that has one, waiting until one does.</summary>
    /// <inheritdoc cref="BlockingLeftPopAsync(RedisLists, ReadOnlySpan{RedisKey}, TimeSpan, CommandFlags, CancellationToken)"/>
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public static ValueTask<ListPopResult> BlockingRightPopAsync(this RedisLists lists, ReadOnlySpan<RedisKey> keys, TimeSpan timeout, CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default)
        => BlockingPop(lists, keys, timeout, left: false, flags, cancellationToken);

    /// <summary>BLMPOP: take up to <paramref name="count"/> elements from the head of the first of several lists that has any, waiting until one does.</summary>
    /// <param name="lists">The list command group.</param>
    /// <param name="keys">The keys to try, in order.</param>
    /// <param name="count">How many to take from whichever key answers.</param>
    /// <param name="timeout">How long the server waits for an element; <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> for ever.</param>
    /// <param name="flags">Command flags.</param>
    /// <param name="cancellationToken">Cancels the wait: a command already blocking on the server is released with <c>CLIENT UNBLOCK</c>.</param>
    /// <returns>The key that answered and what was taken from it; <see cref="ListPopResult.Null"/> if the wait timed out.</returns>
    /// <remarks>
    /// Runs on a connection leased for the call (see <see cref="RespConnectionLease"/>), so it does not hold up the shared
    /// connection; it does hold one of the server's <see cref="ConfigurationOptions.MaxLeasedConnections"/> until it returns.
    /// </remarks>
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public static ValueTask<ListPopResult> BlockingLeftPopAsync(this RedisLists lists, ReadOnlySpan<RedisKey> keys, long count, TimeSpan timeout, CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default)
        => BlockingMultiPop(lists, keys, count, timeout, left: true, flags, cancellationToken);

    /// <summary>BLMPOP: take up to <paramref name="count"/> elements from the tail of the first of several lists that has any, waiting until one does.</summary>
    /// <inheritdoc cref="BlockingLeftPopAsync(RedisLists, ReadOnlySpan{RedisKey}, long, TimeSpan, CommandFlags, CancellationToken)"/>
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public static ValueTask<ListPopResult> BlockingRightPopAsync(this RedisLists lists, ReadOnlySpan<RedisKey> keys, long count, TimeSpan timeout, CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default)
        => BlockingMultiPop(lists, keys, count, timeout, left: false, flags, cancellationToken);

    /// <summary>BLMOVE: take one element from an end of one list and put it on an end of another, waiting until there is one.</summary>
    /// <param name="lists">The list command group.</param>
    /// <param name="sourceKey">The key to take from.</param>
    /// <param name="destinationKey">The key to add to.</param>
    /// <param name="sourceSide">Which end to take from.</param>
    /// <param name="destinationSide">Which end to add to.</param>
    /// <param name="timeout">How long the server waits for an element; <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> for ever.</param>
    /// <param name="flags">Command flags.</param>
    /// <param name="cancellationToken">Cancels the wait: a command already blocking on the server is released with <c>CLIENT UNBLOCK</c>.</param>
    /// <returns>The element moved; null if the wait timed out.</returns>
    /// <remarks>
    /// Runs on a connection leased for the call (see <see cref="RespConnectionLease"/>). <c>BRPOPLPUSH</c> is this command
    /// with <see cref="ListSide.Right"/> and <see cref="ListSide.Left"/>, which is why it has no method of its own.
    /// </remarks>
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public static ValueTask<RedisValue> BlockingMoveAsync(
        this RedisLists lists,
        RedisKey sourceKey,
        RedisKey destinationKey,
        ListSide sourceSide,
        ListSide destinationSide,
        TimeSpan timeout,
        CommandFlags flags = CommandFlags.None,
        CancellationToken cancellationToken = default)
    {
        _ = AsFragment(sourceSide); // validated before anything is leased
        _ = AsFragment(destinationSide);
        return BlockingCommands.SendAsync(
            lists.Context,
            sourceKey,
            RedisCommand.BLMOVE,
            timeout,
            flags,
            new MoveState(sourceKey, destinationKey, sourceSide, destinationSide, BlockingCommands.Seconds(timeout)),
            static (db, state, flags, cancellationToken) => db.Raw.SendAsync<RedisValue>(
                $"{RedisCommand.BLMOVE}{state.Source}{state.Destination}{AsFragment(state.SourceSide)}{AsFragment(state.DestinationSide)}{state.Timeout}",
                flags,
                cancellationToken: cancellationToken),
            cancellationToken);
    }

    private static ValueTask<ListPopResult> BlockingPop(RedisLists lists, ReadOnlySpan<RedisKey> keys, TimeSpan timeout, bool left, CommandFlags flags, CancellationToken cancellationToken)
    {
        if (keys.IsEmpty) throw new ArgumentOutOfRangeException(nameof(keys), "keys must have a size of at least 1");
        var command = left ? RedisCommand.BLPOP : RedisCommand.BRPOP;
        return BlockingCommands.SendAsync(
            lists.Context,
            keys[0],
            command,
            timeout,
            flags,
            new PopState(command, keys.ToArray(), 0, left, BlockingCommands.Seconds(timeout)),
            static (db, state, flags, cancellationToken) => db.Raw.SendAsync(
                $"{state.Command}{(ReadOnlySpan<RedisKey>)state.Keys}{state.Timeout}",
                flags,
                BlockingPopHandler.Instance,
                cancellationToken),
            cancellationToken).Unprefix(lists.Context);
    }

    private static ValueTask<ListPopResult> BlockingMultiPop(RedisLists lists, ReadOnlySpan<RedisKey> keys, long count, TimeSpan timeout, bool left, CommandFlags flags, CancellationToken cancellationToken)
    {
        if (keys.IsEmpty) throw new ArgumentOutOfRangeException(nameof(keys), "keys must have a size of at least 1");
        return BlockingCommands.SendAsync(
            lists.Context,
            keys[0],
            RedisCommand.BLMPOP,
            timeout,
            flags,
            new PopState(RedisCommand.BLMPOP, keys.ToArray(), count, left, BlockingCommands.Seconds(timeout)),
            static (db, state, flags, cancellationToken) => db.Raw.SendAsync<ListPopResult>(
                $"{RedisCommand.BLMPOP}{state.Timeout}{state.Keys.Length}{(ReadOnlySpan<RedisKey>)state.Keys}{(state.Left ? RespLiterals.Left : RespLiterals.Right)}{RespLiterals.Count}{state.Count}",
                flags,
                cancellationToken: cancellationToken),
            cancellationToken).Unprefix(lists.Context);
    }

    private sealed class PopState(RedisCommand command, RedisKey[] keys, long count, bool left, RedisValue timeout)
    {
        public RedisCommand Command { get; } = command;

        public RedisKey[] Keys { get; } = keys; // copied: the caller's span does not survive the wait for a lease

        public long Count { get; } = count;

        public bool Left { get; } = left;

        public RedisValue Timeout { get; } = timeout;
    }

    private sealed class MoveState(RedisKey source, RedisKey destination, ListSide sourceSide, ListSide destinationSide, RedisValue timeout)
    {
        public RedisKey Source { get; } = source;

        public RedisKey Destination { get; } = destination;

        public ListSide SourceSide { get; } = sourceSide;

        public ListSide DestinationSide { get; } = destinationSide;

        public RedisValue Timeout { get; } = timeout;
    }

    /// <summary><c>BLPOP</c>/<c>BRPOP</c>: the key that answered and its one element, or a null for a timeout.</summary>
    internal sealed class BlockingPopHandler : IRespHandler<ListPopResult>
    {
        public static BlockingPopHandler Instance { get; } = new();

        private BlockingPopHandler()
        {
        }

        public ListPopResult Parse(ref RespReader reader)
        {
            if (reader.IsNull) return ListPopResult.Null; // RESP2 *-1, RESP3 _: the wait timed out
            if (reader.IsAggregate && reader.AggregateLength() == 2
                && reader.TryMoveNext() && reader.IsScalar)
            {
                var key = reader.ReadRedisKey();
                if (reader.TryMoveNext() && reader.IsScalar)
                {
                    return new ListPopResult(key, [reader.ReadRedisValue()]);
                }
            }

            throw new RespException("Unexpected reply to a blocking list pop: expected [key, element] or null.");
        }
    }
}
