using System;
using System.Threading;
using System.Threading.Tasks;

namespace StackExchange.Redis;

/// <summary>What every <c>Blocking*</c> group method does around its one command: lease, extend the deadline, send, return.</summary>
/// <remarks>
/// Nothing here is private to the library: it is the public lease (<see cref="RespConnectionLeasing"/>), used exactly as an
/// extension library would use it for its own blocking commands. It is shared only so that the rules - no fire-and-forget,
/// the timeout's shape, the synchronous path - are written once.
/// </remarks>
internal static class BlockingCommands
{
    /// <summary>A server-side block time in seconds, as <c>BLPOP</c> and its relatives take it; 0 blocks for ever.</summary>
    /// <remarks>
    /// Whole seconds are written as an integer, which every server accepts; a fraction as a decimal, which needs 6.0 or
    /// later - only a caller who asked for one pays that.
    /// </remarks>
    internal static RedisValue Seconds(TimeSpan timeout)
    {
        var ms = Milliseconds(timeout);
        return ms % 1000 == 0 ? (RedisValue)(ms / 1000) : (RedisValue)(ms / 1000.0);
    }

    /// <summary>A server-side block time in milliseconds, as <c>XREAD BLOCK</c> takes it; 0 blocks for ever.</summary>
    internal static long Milliseconds(TimeSpan timeout)
    {
        if (timeout == Timeout.InfiniteTimeSpan || timeout == TimeSpan.Zero) return 0;
        if (timeout < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout), "A block time is positive, or TimeSpan.Zero / Timeout.InfiniteTimeSpan to block for ever.");
        return (long)Math.Ceiling(timeout.TotalMilliseconds);
    }

    /// <summary>Send one blocking command on a lease taken for it.</summary>
    /// <typeparam name="TState">What the command is rendered from.</typeparam>
    /// <typeparam name="T">The reply.</typeparam>
    /// <param name="context">The caller's context: its routing picks the server, and the lease keeps its database and key prefix.</param>
    /// <param name="routeKey">The key the command routes by (its first).</param>
    /// <param name="command">The command, for routing: a pop is a write, and goes to a primary.</param>
    /// <param name="timeout">How long the command blocks on the server, as the caller gave it.</param>
    /// <param name="flags">The caller's flags.</param>
    /// <param name="state">What <paramref name="send"/> needs, without a closure.</param>
    /// <param name="send">Renders and sends the command on the lease's database context.</param>
    /// <param name="cancellationToken">Cancels the wait for a lease, and the command; a command already blocking is released with <c>CLIENT UNBLOCK</c>.</param>
    internal static ValueTask<T> SendAsync<TState, T>(
        RespContext context,
        in RedisKey routeKey,
        RedisCommand command,
        TimeSpan timeout,
        CommandFlags flags,
        TState state,
        Func<RespDatabaseContext, TState, CommandFlags, CancellationToken, ValueTask<T>> send,
        CancellationToken cancellationToken)
    {
        if ((flags & CommandFlags.FireAndForget) != 0)
        {
            // the lease is returned when the command completes; fire-and-forget would return it with the command still blocking
            throw new ArgumentException("A blocking command cannot be fire-and-forget: it holds a connection until it replies.", nameof(flags));
        }

        var blockFor = TimeSpan.FromMilliseconds(Milliseconds(timeout)); // validates, and normalises "for ever" to zero
        var pending = SendCoreAsync(context, routeKey, command, blockFor, flags, state, send, cancellationToken);

        // through ctx.Blocking(): the caller asked to hold their thread, and the lease is taken asynchronously
        return context.IsBlocking ? new(pending.AsTask().GetAwaiter().GetResult()) : pending;
    }

    private static async ValueTask<T> SendCoreAsync<TState, T>(
        RespContext context,
        RedisKey routeKey,
        RedisCommand command,
        TimeSpan blockFor,
        CommandFlags flags,
        TState state,
        Func<RespDatabaseContext, TState, CommandFlags, CancellationToken, ValueTask<T>> send,
        CancellationToken cancellationToken)
    {
        var lease = await RespConnectionLeasing.LeaseAsync(context, routeKey, command, flags, null, cancellationToken).ConfigureAwait(false);
        try
        {
            using (lease.Block(blockFor))
            {
                return await send(lease.Database, state, flags, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
    }
}
