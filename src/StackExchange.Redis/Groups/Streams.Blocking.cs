using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using RESPite;

namespace StackExchange.Redis;

/// <content>The blocking stream reads, each on a connection leased for the call.</content>
public static partial class Streams
{
    /// <summary>XREAD ... BLOCK against one stream: the entries after <paramref name="position"/>, waiting until there are some.</summary>
    /// <param name="streams">The stream command group.</param>
    /// <param name="key">The stream to read.</param>
    /// <param name="position">Read entries after this id; <see cref="StreamPosition.NewMessages"/> for entries added while the call waits.</param>
    /// <param name="timeout">How long the server waits for an entry; <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> for ever.</param>
    /// <param name="count">How many entries to return at most; the server's default when omitted.</param>
    /// <param name="flags">Command flags.</param>
    /// <param name="cancellationToken">Cancels the wait: a command already blocking on the server is released with <c>CLIENT UNBLOCK</c>.</param>
    /// <returns>The entries read; empty if the wait timed out.</returns>
    /// <remarks>
    /// Runs on a connection leased for the call (see <see cref="RespConnectionLease"/>), so it does not hold up the shared
    /// connection; it does hold one of the server's <see cref="ConfigurationOptions.MaxLeasedConnections"/> until it returns.
    /// Unlike the non-blocking read, <see cref="StreamPosition.NewMessages"/> (<c>$</c>) is accepted, since here it has a meaning.
    /// </remarks>
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public static ValueTask<RespReadReply> BlockingReadAsync(
        this RedisStreams streams,
        RedisKey key,
        RedisValue position,
        TimeSpan timeout,
        int? count = null,
        CommandFlags flags = CommandFlags.None,
        CancellationToken cancellationToken = default)
    {
        DemandPositiveCount(count);
        return BlockingCommands.SendAsync(
            streams.Context,
            key,
            RedisCommand.XREAD,
            timeout,
            flags,
            new BlockingReadState(key, position, null, default, default, count, false, null, BlockingCommands.Milliseconds(timeout)),
            static (db, state, flags, cancellationToken) =>
            {
                var cmd = ReadCommand(db.Raw, state.Key, state.Position, state.Count, state.Block);
                return db.Raw.SendAsync(ref cmd, flags, ReadReplyHandler, cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>XREADGROUP ... BLOCK against one stream: the entries the group has for this consumer, waiting until there are some.</summary>
    /// <param name="streams">The stream command group.</param>
    /// <param name="key">The stream to read.</param>
    /// <param name="group">The consumer group.</param>
    /// <param name="consumer">The consumer reading.</param>
    /// <param name="timeout">How long the server waits for an entry; <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> for ever.</param>
    /// <param name="position">Read after this id; undelivered messages (<c>&gt;</c>) when omitted.</param>
    /// <param name="count">How many entries to return at most; the server's default when omitted.</param>
    /// <param name="noAck">Whether the server should skip adding these to the pending list.</param>
    /// <param name="claimMinIdleTime">Also claim entries idle for at least this long.</param>
    /// <param name="flags">Command flags.</param>
    /// <param name="cancellationToken">Cancels the wait: a command already blocking on the server is released with <c>CLIENT UNBLOCK</c>.</param>
    /// <returns>The entries read; empty if the wait timed out.</returns>
    /// <remarks>
    /// Runs on a connection leased for the call (see <see cref="RespConnectionLease"/>), so it does not hold up the shared
    /// connection; it does hold one of the server's <see cref="ConfigurationOptions.MaxLeasedConnections"/> until it returns.
    /// </remarks>
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public static ValueTask<RespReadReply> BlockingReadGroupAsync(
        this RedisStreams streams,
        RedisKey key,
        RedisValue group,
        RedisValue consumer,
        TimeSpan timeout,
        RedisValue? position = null,
        int? count = null,
        bool noAck = false,
        TimeSpan? claimMinIdleTime = null,
        CommandFlags flags = CommandFlags.None,
        CancellationToken cancellationToken = default)
    {
        DemandPositiveCount(count);
        return BlockingCommands.SendAsync(
            streams.Context,
            key,
            RedisCommand.XREADGROUP,
            timeout,
            flags,
            new BlockingReadState(key, position ?? default, position, group, consumer, count, noAck, claimMinIdleTime, BlockingCommands.Milliseconds(timeout)),
            static (db, state, flags, cancellationToken) =>
            {
                var cmd = ReadGroupCommand(db.Raw, state.Key, state.Group, state.Consumer, state.GroupPosition, state.Count, state.NoAck, state.ClaimMinIdleTime, state.Block);
                return db.Raw.SendAsync(ref cmd, flags, ReadReplyHandler, cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>XREAD ... BLOCK across several streams: each stream's entries after its own position, waiting until any has some.</summary>
    /// <param name="streams">The stream command group.</param>
    /// <param name="positions">The streams, and where to read each from; <see cref="StreamPosition.NewMessages"/> for entries added while the call waits.</param>
    /// <param name="timeout">How long the server waits for an entry; <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> for ever.</param>
    /// <param name="countPerStream">How many entries to return from each stream at most; the server's default when omitted.</param>
    /// <param name="maxCount">How many entries to return in all, at most.</param>
    /// <param name="maxSize">How large the reply may grow, at most.</param>
    /// <param name="flags">Command flags.</param>
    /// <param name="cancellationToken">Cancels the wait: a command already blocking on the server is released with <c>CLIENT UNBLOCK</c>.</param>
    /// <returns>The streams that had entries, and their entries; empty if the wait timed out.</returns>
    /// <remarks>
    /// Runs on a connection leased for the call (see <see cref="RespConnectionLease"/>). The streams must share a slot on a
    /// cluster, as for any multi-key command. Each <see cref="StreamPosition.NewMessages"/> is sent as <c>$</c>.
    /// </remarks>
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public static ValueTask<RespMultiReadReply> BlockingReadAsync(
        this RedisStreams streams,
        scoped ReadOnlySpan<StreamPosition> positions,
        TimeSpan timeout,
        int? countPerStream = null,
        int? maxCount = null,
        int? maxSize = null,
        CommandFlags flags = CommandFlags.None,
        CancellationToken cancellationToken = default)
    {
        DemandStreams(positions);
        return BlockingCommands.SendAsync(
            streams.Context,
            positions[0].Key,
            RedisCommand.XREAD,
            timeout,
            flags,
            new BlockingMultiReadState(positions.ToArray(), default, default, countPerStream, false, null, maxCount, maxSize, BlockingCommands.Milliseconds(timeout)),
            static (db, state, flags, cancellationToken) =>
            {
                var cmd = MultiReadCommand(db.Raw, state.Positions, state.CountPerStream, state.MaxCount, state.MaxSize, state.Block);
                return db.Raw.SendAsync(ref cmd, flags, MultiReadReplyHandlerFor(db.Raw), cancellationToken);
            },
            cancellationToken);
    }

    /// <summary>XREADGROUP ... BLOCK across several streams: each stream's entries for this consumer, waiting until any has some.</summary>
    /// <param name="streams">The stream command group.</param>
    /// <param name="positions">The streams, and where to read each from.</param>
    /// <param name="group">The consumer group.</param>
    /// <param name="consumer">The consumer reading.</param>
    /// <param name="timeout">How long the server waits for an entry; <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> for ever.</param>
    /// <param name="countPerStream">How many entries to return from each stream at most; the server's default when omitted.</param>
    /// <param name="noAck">Whether the server should skip adding these to the pending list.</param>
    /// <param name="claimMinIdleTime">Also claim entries idle for at least this long.</param>
    /// <param name="maxCount">How many entries to return in all, at most.</param>
    /// <param name="maxSize">How large the reply may grow, at most.</param>
    /// <param name="flags">Command flags.</param>
    /// <param name="cancellationToken">Cancels the wait: a command already blocking on the server is released with <c>CLIENT UNBLOCK</c>.</param>
    /// <returns>The streams that had entries, and their entries; empty if the wait timed out.</returns>
    /// <remarks>
    /// Runs on a connection leased for the call (see <see cref="RespConnectionLease"/>). The streams must share a slot on a
    /// cluster, as for any multi-key command.
    /// </remarks>
    [Experimental(Experiments.LeasedConnections, UrlFormat = Experiments.UrlFormat)]
    public static ValueTask<RespMultiReadReply> BlockingReadGroupAsync(
        this RedisStreams streams,
        scoped ReadOnlySpan<StreamPosition> positions,
        RedisValue group,
        RedisValue consumer,
        TimeSpan timeout,
        int? countPerStream = null,
        bool noAck = false,
        TimeSpan? claimMinIdleTime = null,
        int? maxCount = null,
        int? maxSize = null,
        CommandFlags flags = CommandFlags.None,
        CancellationToken cancellationToken = default)
    {
        DemandStreams(positions);
        return BlockingCommands.SendAsync(
            streams.Context,
            positions[0].Key,
            RedisCommand.XREADGROUP,
            timeout,
            flags,
            new BlockingMultiReadState(positions.ToArray(), group, consumer, countPerStream, noAck, claimMinIdleTime, maxCount, maxSize, BlockingCommands.Milliseconds(timeout)),
            static (db, state, flags, cancellationToken) =>
            {
                var cmd = MultiReadGroupCommand(db.Raw, state.Positions, state.Group, state.Consumer, state.CountPerStream, state.NoAck, state.ClaimMinIdleTime, state.MaxCount, state.MaxSize, state.Block);
                return db.Raw.SendAsync(ref cmd, flags, MultiReadReplyHandlerFor(db.Raw), cancellationToken);
            },
            cancellationToken);
    }

    private sealed class BlockingReadState(
        RedisKey key, RedisValue position, RedisValue? groupPosition, RedisValue group, RedisValue consumer, int? count, bool noAck, TimeSpan? claimMinIdleTime, long block)
    {
        public RedisKey Key { get; } = key;

        public RedisValue Position { get; } = position;

        public RedisValue? GroupPosition { get; } = groupPosition;

        public RedisValue Group { get; } = group;

        public RedisValue Consumer { get; } = consumer;

        public int? Count { get; } = count;

        public bool NoAck { get; } = noAck;

        public TimeSpan? ClaimMinIdleTime { get; } = claimMinIdleTime;

        public long Block { get; } = block;
    }

    private sealed class BlockingMultiReadState(
        StreamPosition[] positions, RedisValue group, RedisValue consumer, int? countPerStream, bool noAck, TimeSpan? claimMinIdleTime, int? maxCount, int? maxSize, long block)
    {
        public StreamPosition[] Positions { get; } = positions; // copied: the caller's span does not survive the wait for a lease

        public RedisValue Group { get; } = group;

        public RedisValue Consumer { get; } = consumer;

        public int? CountPerStream { get; } = countPerStream;

        public bool NoAck { get; } = noAck;

        public TimeSpan? ClaimMinIdleTime { get; } = claimMinIdleTime;

        public int? MaxCount { get; } = maxCount;

        public int? MaxSize { get; } = maxSize;

        public long Block { get; } = block;
    }
}
