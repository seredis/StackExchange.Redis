using System;
using System.Threading;

namespace RESPite.Operations;

/// <summary>
/// Batched completion: the continuations released by one receive pass run as a few thread-pool work items, rather
/// than one work item each.
/// </summary>
/// <remarks>
/// <para>
/// <b>What it saves.</b> A reply's continuation is never run on the reader (see <c>docs/ThreadTheft.md</c>), so each
/// one was its own work item. A busy connection completes dozens of replies per read, and each work item can wake a
/// worker that then runs one short continuation and spins idle before it sleeps again; measured on 64 concurrent
/// callers, that idle spinning was a third of the client's CPU. Here the reader collects what one pass releases and
/// queues them in chunks: a worker runs a chunk's continuations one after another, so a read wakes a few workers
/// rather than one per reply.
/// </para>
/// <para>
/// <b>Still never the reader.</b> The reader only collects; the continuations run on pool threads, exactly as before.
/// What changes is that the continuations in one chunk share a thread, so one that blocks delays the others in its
/// chunk - and if it is waiting for one of them (sync-over-async on a later reply in the same read), it would wait
/// forever. A watchdog covers that: a chunk that has entries left and has started none of them for a tick gets
/// another worker, which takes the next entry. Entries are claimed one at a time, so any number of workers can
/// share a chunk and each entry still runs exactly once.
/// </para>
/// <para>
/// <b>Context hygiene.</b> The thread pool resets the execution context and synchronization context between work
/// items, and a continuation can leave either changed (an async method that sets an <c>AsyncLocal</c> and then
/// awaits). Between entries this does the same, so nothing one continuation leaves behind is seen by the next.
/// </para>
/// </remarks>
internal sealed class CompletionBatch
{
    private static int s_chunkSize;

    /// <summary>How many continuations one work item runs; zero turns batching off. Set by the host's feature flag.</summary>
    internal static int ChunkSize
    {
        get => Volatile.Read(ref s_chunkSize);
        set => Volatile.Write(ref s_chunkSize, value < 0 ? 0 : value);
    }

    /// <summary>The chunk size when the flag is on without a number.</summary>
    internal const int DefaultChunkSize = 8;

#if NET8_0_OR_GREATER
    [ThreadStatic]
    private static CompletionBatch? t_current;

    [ThreadStatic]
    private static CompletionBatch? t_spare;

    private Entry[] _entries = new Entry[32];
    private int _count;
    private int _chunkSize;

    /// <summary>Whether this thread is collecting completions now.</summary>
    internal static bool IsCollecting => t_current is not null;

    /// <summary>Start collecting the completions this thread releases; <see langword="null"/> if batching is off.</summary>
    internal static CompletionBatch? Enter()
    {
        var chunkSize = ChunkSize;
        if (chunkSize == 0 || t_current is not null) return null;

        var batch = t_spare ?? new CompletionBatch();
        t_spare = null;
        batch._chunkSize = chunkSize;
        t_current = batch;
        return batch;
    }

    /// <summary>Stop collecting, and queue what was collected.</summary>
    internal static void Exit(CompletionBatch? batch)
    {
        if (batch is null) return;
        t_current = null;
        try
        {
            batch.Flush();
        }
        finally
        {
            t_spare = batch;
        }
    }

    /// <summary>Run <paramref name="continuation"/> on the pool: in this thread's batch if it has one, otherwise now.</summary>
    internal static void Dispatch(Action<object?> continuation, object? state)
    {
        if (t_current is { } batch)
        {
            batch.Add(new(continuation, state));
        }
        else
        {
            ThreadPool.UnsafeQueueUserWorkItem(continuation, state, preferLocal: false);
        }
    }

    /// <inheritdoc cref="Dispatch(Action{object?}, object?)"/>
    internal static void Dispatch(IThreadPoolWorkItem workItem)
    {
        if (t_current is { } batch)
        {
            batch.Add(new(workItem, null));
        }
        else
        {
            ThreadPool.UnsafeQueueUserWorkItem(workItem, preferLocal: false);
        }
    }

    private void Add(in Entry entry)
    {
        if (_count == _entries.Length) Array.Resize(ref _entries, _count * 2);
        _entries[_count++] = entry;
    }

    private void Flush()
    {
        var count = _count;
        if (count == 0) return;
        _count = 0;

        var entries = _entries;
        try
        {
            if (count == 1)
            {
                // nothing to share a thread with: as it always was
                entries[0].Queue();
                return;
            }

            for (var start = 0; start < count; start += _chunkSize)
            {
                var run = new Run(entries, start, Math.Min(count, start + _chunkSize));
                if (Watchdog.TryRegister(run))
                {
                    ThreadPool.UnsafeQueueUserWorkItem(run, preferLocal: false);
                }
                else
                {
                    run.QueueEach(); // nowhere to watch it from: one work item each, as before
                }
            }
        }
        finally
        {
            Array.Clear(entries, 0, count); // the runs have their own copies
        }
    }

    /// <summary>A continuation: a delegate and its state, or a work item.</summary>
    private readonly struct Entry(object target, object? state)
    {
        private readonly object _target = target;
        private readonly object? _state = state;

        public void Invoke()
        {
            if (_target is IThreadPoolWorkItem workItem) workItem.Execute();
            else ((Action<object?>)_target)(_state);
        }

        public void Queue()
        {
            if (_target is IThreadPoolWorkItem workItem) ThreadPool.UnsafeQueueUserWorkItem(workItem, preferLocal: false);
            else ThreadPool.UnsafeQueueUserWorkItem((Action<object?>)_target, _state, preferLocal: false);
        }
    }

    /// <summary>One chunk: entries claimed one at a time, by as many workers as the watchdog has given it.</summary>
    private sealed class Run : IThreadPoolWorkItem
    {
        private readonly Entry[] _entries;
        private int _next = -1; // the last index claimed
        internal int Slot = -1;
        internal int LastSeen = -2;

        public Run(Entry[] source, int start, int end)
        {
            _entries = new Entry[end - start];
            Array.Copy(source, start, _entries, 0, _entries.Length);
        }

        /// <summary>How many entries have been claimed so far.</summary>
        internal int Claimed => Math.Min(Volatile.Read(ref _next) + 1, _entries.Length);

        internal bool IsFullyClaimed => Volatile.Read(ref _next) + 1 >= _entries.Length;

        public void Execute()
        {
            var entries = _entries;
            var baseline = ExecutionContext.Capture(); // a work item starts in the pool's default context
            int index;
            while ((index = Interlocked.Increment(ref _next)) < entries.Length)
            {
                if (index == entries.Length - 1) Watchdog.Unregister(this); // nothing left for anyone to rescue

                var entry = entries[index];
                entries[index] = default;
                try
                {
                    entry.Invoke();
                }
                finally
                {
                    // what the pool does between work items, since these used to be work items
                    if (baseline is not null && !ReferenceEquals(ExecutionContext.Capture(), baseline)) ExecutionContext.Restore(baseline);
                    if (SynchronizationContext.Current is not null) SynchronizationContext.SetSynchronizationContext(null);
                }
            }
        }

        /// <summary>Queue what nobody has claimed, one work item each.</summary>
        internal void QueueEach()
        {
            int index;
            while ((index = Interlocked.Increment(ref _next)) < _entries.Length)
            {
                var entry = _entries[index];
                _entries[index] = default;
                entry.Queue();
            }
        }
    }

    /// <summary>
    /// Gives a chunk that has stopped making progress another worker; see <see cref="CompletionBatch"/>.
    /// </summary>
    private static class Watchdog
    {
        // a run is watched from registration until its last entry is claimed
        private static readonly Run?[] s_slots = new Run?[256];
        private static int s_active;
        private static Timer? s_timer;

        /// <summary>How often stalled runs are looked for; a stalled run gets help within two of these.</summary>
        internal const int PeriodMilliseconds = 50;

        [ThreadStatic]
        private static int t_probe;

        internal static bool TryRegister(Run run)
        {
            var slots = s_slots;
            var probe = t_probe;
            for (var i = 0; i < 16; i++)
            {
                var slot = (probe + i) & (slots.Length - 1);
                if (Volatile.Read(ref slots[slot]) is null && Interlocked.CompareExchange(ref slots[slot], run, null) is null)
                {
                    run.Slot = slot;
                    t_probe = slot + 1;
                    if (Interlocked.Increment(ref s_active) == 1) EnsureTimer();
                    return true;
                }
            }

            t_probe = probe + 16;
            return false;
        }

        internal static void Unregister(Run run)
        {
            var slot = run.Slot;
            if (slot >= 0 && Interlocked.CompareExchange(ref s_slots[slot], null, run) == run)
            {
                Interlocked.Decrement(ref s_active);
            }
        }

        private static void EnsureTimer()
        {
            if (Volatile.Read(ref s_timer) is not null) return;
            var timer = new Timer(static _ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
            if (Interlocked.CompareExchange(ref s_timer, timer, null) is null)
            {
                timer.Change(PeriodMilliseconds, PeriodMilliseconds);
            }
            else
            {
                timer.Dispose();
            }
        }

        private static void Tick()
        {
            if (Volatile.Read(ref s_active) == 0) return;
            var slots = s_slots;
            for (var i = 0; i < slots.Length; i++)
            {
                if (Volatile.Read(ref slots[i]) is not { } run) continue;
                if (run.IsFullyClaimed)
                {
                    Unregister(run);
                    continue;
                }

                var claimed = run.Claimed;
                if (claimed == run.LastSeen)
                {
                    // nothing new started for a whole tick: whoever holds it is blocked, or it was never picked up
                    ThreadPool.UnsafeQueueUserWorkItem(run, preferLocal: false);
                }

                run.LastSeen = claimed;
            }
        }
    }
#else
    // downlevel: no IThreadPoolWorkItem, and no ExecutionContext.Restore to keep entries apart; completions stay one
    // work item each
    internal static bool IsCollecting => false;

    internal static CompletionBatch? Enter() => null;

    internal static void Exit(CompletionBatch? batch)
    {
    }
#endif
}
