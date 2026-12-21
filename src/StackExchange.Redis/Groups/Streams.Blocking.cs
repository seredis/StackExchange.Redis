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
        BlockingCommands.Validate(timeout, flags);
        var frame = ReadCommand(streams.Context, key, position, count, timeout);
        return BlockingCommands.SendAsync(streams.Context, key, flags, frame, ReadReplyHandler, cancellationToken);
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
        BlockingCommands.Validate(timeout, flags);
        var frame = ReadGroupCommand(streams.Context, key, group, consumer, position, count, noAck, claimMinIdleTime, timeout);
        return BlockingCommands.SendAsync(streams.Context, key, flags, frame, ReadReplyHandler, cancellationToken);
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
        BlockingCommands.Validate(timeout, flags);
        var frame = MultiReadCommand(streams.Context, positions, countPerStream, maxCount, maxSize, timeout);
        return BlockingCommands.SendAsync(streams.Context, positions[0].Key, flags, frame, MultiReadReplyHandlerFor(streams.Context), cancellationToken);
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
        BlockingCommands.Validate(timeout, flags);
        var frame = MultiReadGroupCommand(streams.Context, positions, group, consumer, countPerStream, noAck, claimMinIdleTime, maxCount, maxSize, timeout);
        return BlockingCommands.SendAsync(streams.Context, positions[0].Key, flags, frame, MultiReadReplyHandlerFor(streams.Context), cancellationToken);
    }
}
