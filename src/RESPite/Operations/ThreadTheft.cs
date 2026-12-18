using System;
using System.Threading;

namespace RESPite.Operations;

/// <summary>
/// The thread-theft guard: an await that captured a context is resumed from the thread pool rather than from the
/// thread that completed the operation.
/// </summary>
/// <remarks>
/// <para>
/// A captured <see cref="SynchronizationContext"/> is resumed by calling its <c>Post</c> from the completing thread, which
/// is normally the reader. A context whose <c>Post</c> runs the callback inline - classic ASP.NET's
/// <c>LegacyAspNetSynchronizationContext</c> - then runs the caller's code on the reader, stalling every reply behind it.
/// With the guard on, the context is posted to from the thread pool instead: still the caller's context, but never the
/// reader. See <c>docs/ThreadTheft.md</c>.
/// </para>
/// <para>
/// Not generic, unlike the operations that use it, so that there is one switch rather than one per response type.
/// </para>
/// </remarks>
internal static class ThreadTheft
{
    private static bool s_prevent;

    /// <summary>The <c>preventthreadtheft</c> feature flag, which the host sets.</summary>
    /// <remarks>Off by default: it costs an allocation and a thread-pool hop per such await, and most contexts queue already.</remarks>
    internal static bool Prevent
    {
        get => Volatile.Read(ref s_prevent);
        set => Volatile.Write(ref s_prevent, value);
    }

    private static readonly SendOrPostCallback Run = static box =>
    {
        var post = (PostToContext)box!;
        post.Continuation(post.State);
    };

    /// <summary>Runs on the thread pool, and posts the wrapped continuation to its context.</summary>
    internal static readonly Action<object?> Dispatch = static box =>
    {
        var post = (PostToContext)box!;
        post.Context.Post(Run, post);
    };

    /// <summary>Carry a continuation, and the context it must run on, to the thread pool together.</summary>
    internal static object Wrap(SynchronizationContext context, Action<object?> continuation, object? state)
        => new PostToContext(context, continuation, state);

    private sealed class PostToContext(SynchronizationContext context, Action<object?> continuation, object? state)
    {
        public readonly SynchronizationContext Context = context;
        public readonly Action<object?> Continuation = continuation;
        public readonly object? State = state;
    }
}
