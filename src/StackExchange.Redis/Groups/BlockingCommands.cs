using System;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis.Protocol;

namespace StackExchange.Redis;

/// <summary>What every <c>Blocking*</c> group method does around its one command: lease, send, return.</summary>
/// <remarks>
/// Nothing here is private to the library: it is the public lease (<see cref="RespConnectionLeasing"/>), used exactly as an
/// extension library would use it for its own blocking commands. It is shared only so that the rules - no fire-and-forget,
/// the timeout's shape, the synchronous path - are written once.
/// </remarks>
internal static class BlockingCommands
{
    /// <summary>The checks every blocking method makes before it renders anything: so a bad argument costs neither a buffer nor a lease.</summary>
    /// <param name="timeout">How long the command blocks on the server, as the caller gave it.</param>
    /// <param name="flags">The caller's flags.</param>
    internal static void Validate(TimeSpan timeout, CommandFlags flags)
    {
        if ((flags & CommandFlags.FireAndForget) != 0)
        {
            // the lease is returned when the command completes; fire-and-forget would return it with the command still blocking
            throw new ArgumentException("A blocking command cannot be fire-and-forget: it holds a connection until it replies.", nameof(flags));
        }

        _ = RespRequestBuilder.BlockMilliseconds(timeout); // the rule sblock/msblock render with; throwing mid-render would strand the buffer
    }

    /// <summary>Send one rendered blocking command on a lease taken for it.</summary>
    /// <typeparam name="T">The reply.</typeparam>
    /// <param name="context">The caller's context: its routing picks the server, and the lease keeps its database and key prefix.</param>
    /// <param name="routeKey">The key the command routes by (its first).</param>
    /// <param name="flags">The caller's flags, already through <see cref="Validate"/>.</param>
    /// <param name="frame">
    /// The command, rendered on <paramref name="context"/> before any lease is taken: the frame is a plain struct, so it waits for
    /// the lease with no copy of the caller's arguments, and the lease's contexts share <paramref name="context"/>'s command map
    /// and key prefix, so what was rendered is what the lease would have rendered. Owned from here: sent, or returned to the pool.
    /// </param>
    /// <param name="handler">The reply handler; null for the built-in one for <typeparamref name="T"/>.</param>
    /// <param name="cancellationToken">Cancels the wait for a lease, and the command; a command already blocking is released with <c>CLIENT UNBLOCK</c>.</param>
    internal static ValueTask<T> SendAsync<T>(
        RespContext context,
        in RedisKey routeKey,
        CommandFlags flags,
        RespRequestFrame frame,
        IRespHandler<T>? handler,
        CancellationToken cancellationToken)
    {
        // keys in more than one slot are refused here, before a lease is taken, as every other multi-key command is
        // refused before it is sent (RespMultiplexerExecutor.Route, and v3's ServerSelectionStrategy): the lease
        // routes by the first key alone, so without this the server's CROSSSLOT was the only report
        if (frame.Slot == ServerSelectionStrategy.MultipleSlots && context.Executor is { SplitsCrossSlot: true })
        {
            frame.Dispose();
            throw new RedisCommandException(ExceptionFactory.MultiSlotMessage);
        }

        var pending = SendCoreAsync(context, routeKey, flags, frame, handler, cancellationToken);

        // through ctx.Blocking(): the caller asked to hold their thread, and the lease is taken asynchronously
        return context.IsBlocking ? new(pending.AsTask().GetAwaiter().GetResult()) : pending;
    }

    private static async ValueTask<T> SendCoreAsync<T>(
        RespContext context,
        RedisKey routeKey,
        CommandFlags flags,
        RespRequestFrame frame,
        IRespHandler<T>? handler,
        CancellationToken cancellationToken)
    {
        try
        {
            var lease = await RespConnectionLeasing.LeaseAsync(context, routeKey, frame.Command, flags, null, cancellationToken).ConfigureAwait(false);
            try
            {
                // no client-side deadline: the server's block time is the command's, and the token is the way out
                return await lease.Database.Raw.SendAsync(ref frame, flags, handler, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            frame.Dispose(); // a no-op once sent - the send takes the buffer - so this returns it only when no lease was had
        }
    }
}
