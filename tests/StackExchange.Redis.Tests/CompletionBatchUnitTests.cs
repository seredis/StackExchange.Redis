#if NET8_0_OR_GREATER
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RESPite.Operations;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>Batched completion (the <c>BatchCompletions</c> feature flag); see <see cref="CompletionBatch"/>.</summary>
[Collection(NonParallelCollection.Name)]
public class CompletionBatchUnitTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static void WithChunkSize(int chunkSize, Action test)
    {
        var before = CompletionBatch.ChunkSize;
        CompletionBatch.ChunkSize = chunkSize;
        try
        {
            test();
        }
        finally
        {
            CompletionBatch.ChunkSize = before;
        }
    }

    [Fact]
    public void OffMeansNoBatch() => WithChunkSize(0, () =>
    {
        Assert.Null(CompletionBatch.Enter());
        Assert.False(CompletionBatch.IsCollecting);
    });

    [Fact]
    public void EveryEntryRunsOnceAndOnlyAfterTheBatchEnds() => WithChunkSize(4, () =>
    {
        const int Count = 19; // not a multiple of the chunk, so the last chunk is short
        var runs = new int[Count];
        var threads = new int[Count];
        using var allDone = new CountdownEvent(Count);
        var collector = Environment.CurrentManagedThreadId;

        var batch = CompletionBatch.Enter();
        Assert.NotNull(batch);
        Assert.True(CompletionBatch.IsCollecting);
        for (var i = 0; i < Count; i++)
        {
            CompletionBatch.Dispatch(
                static state =>
                {
                    var (index, runs, threads, done) = ((int, int[], int[], CountdownEvent))state!;
                    Interlocked.Increment(ref runs[index]);
                    threads[index] = Environment.CurrentManagedThreadId;
                    done.Signal();
                },
                (i, runs, threads, allDone));
        }

        Assert.All(runs, count => Assert.Equal(0, count)); // collected, not run
        CompletionBatch.Exit(batch);
        Assert.False(CompletionBatch.IsCollecting);

        Assert.True(allDone.Wait(Patience));
        Assert.All(runs, count => Assert.Equal(1, count));
        Assert.DoesNotContain(collector, threads); // never on the thread that collected them (the reader)
    });

    [Fact]
    public void WorkItemsAreBatchedToo() => WithChunkSize(8, () =>
    {
        var items = Enumerable.Range(0, 10).Select(_ => new CountingWorkItem()).ToArray();
        var batch = CompletionBatch.Enter();
        foreach (var item in items) CompletionBatch.Dispatch(item);
        Assert.All(items, item => Assert.Equal(0, item.Runs));
        CompletionBatch.Exit(batch);

        Assert.All(items, item => Assert.True(item.Done.Wait(Patience)));
        Assert.All(items, item => Assert.Equal(1, item.Runs));
    });

    [Fact]
    public void WithoutABatchADispatchIsQueuedAtOnce() => WithChunkSize(8, () =>
    {
        // completions that happen off the reader - a timeout, a cancellation - are dispatched as they always were
        using var done = new ManualResetEventSlim();
        CompletionBatch.Dispatch(static state => ((ManualResetEventSlim)state!).Set(), done);
        Assert.True(done.Wait(Patience));
    });

    [Fact]
    public void AnEntryBlockedOnALaterEntryInItsChunkIsRescued() => WithChunkSize(8, () =>
    {
        // sync-over-async in the worst place: the first continuation in a chunk waits for something only the second
        // one does. One worker running the chunk in order would wait forever; the watchdog gives it another
        using var secondRan = new ManualResetEventSlim();
        using var firstFinished = new ManualResetEventSlim();
        var firstSawSecond = false;

        var batch = CompletionBatch.Enter();
        CompletionBatch.Dispatch(
            _ =>
            {
                firstSawSecond = secondRan.Wait(Patience);
                firstFinished.Set();
            },
            null);
        CompletionBatch.Dispatch(static state => ((ManualResetEventSlim)state!).Set(), secondRan);
        CompletionBatch.Exit(batch);

        Assert.True(firstFinished.Wait(Patience + Patience));
        Assert.True(firstSawSecond, "the second continuation never ran while the first was blocked");
    });

    private static readonly AsyncLocal<string?> Ambient = new();

    [Fact]
    public void WhatOneEntryLeavesInItsContextsTheNextDoesNotSee() => WithChunkSize(8, () =>
    {
        string? ambientSeen = "unset";
        SynchronizationContext? contextSeen = new();
        using var done = new ManualResetEventSlim();

        var batch = CompletionBatch.Enter();
        CompletionBatch.Dispatch(
            static _ =>
            {
                // as an async method that sets an AsyncLocal and then awaits would leave it
                Ambient.Value = "leaked";
                SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
            },
            null);
        CompletionBatch.Dispatch(
            _ =>
            {
                ambientSeen = Ambient.Value;
                contextSeen = SynchronizationContext.Current;
                done.Set();
            },
            null);
        CompletionBatch.Exit(batch);

        Assert.True(done.Wait(Patience));
        Assert.Null(ambientSeen);
        Assert.Null(contextSeen);
    });

    [Fact]
    public void TheFlagSetsTheChunkSize()
    {
        var before = ConnectionMultiplexer.GetFeatureFlag("batchcompletions");
        try
        {
            ConnectionMultiplexer.SetFeatureFlag("BatchCompletions", true);
            Assert.Equal(CompletionBatch.DefaultChunkSize, CompletionBatch.ChunkSize);

            ConnectionMultiplexer.SetFeatureFlag("BatchCompletions", 16L);
            Assert.Equal(16, CompletionBatch.ChunkSize);

            ConnectionMultiplexer.SetFeatureFlag("BatchCompletions", false);
            Assert.Equal(0, CompletionBatch.ChunkSize);
        }
        finally
        {
            ConnectionMultiplexer.SetFeatureFlag("BatchCompletions", before);
        }
    }

    private sealed class CountingWorkItem : IThreadPoolWorkItem
    {
        private int _runs;

        public ManualResetEventSlim Done { get; } = new();

        public int Runs => Volatile.Read(ref _runs);

        public void Execute()
        {
            Interlocked.Increment(ref _runs);
            Done.Set();
        }
    }
}

/// <summary>Batched completion end to end: real replies, both surfaces, with the flag on.</summary>
[Collection(NonParallelCollection.Name)]
public class CompletionBatchTests(ITestOutputHelper output, SharedConnectionFixture fixture) : TestBase(output, fixture)
{
    [Fact]
    public async Task ConcurrentCallersAllGetTheirOwnReplies()
    {
        var before = CompletionBatch.ChunkSize;
        CompletionBatch.ChunkSize = 4;
        try
        {
            await using var conn = Create();
            var db = conn.GetDatabase();
            var context = conn.GetDatabaseContext();
            var key = Me();
            await db.KeyDeleteAsync(key);

            // IDatabase (the task bridge) and the context surface (awaited directly) both go through the batch
            const int Callers = 64, PerCaller = 50;
            var seen = new long[Callers * PerCaller * 2];
            var callers = Enumerable.Range(0, Callers).Select(async caller =>
            {
                await Task.Yield();
                for (var i = 0; i < PerCaller; i++)
                {
                    var a = await db.StringIncrementAsync(key);
                    var b = await context.Strings.IncrementAsync(key);
                    Interlocked.Increment(ref seen[a - 1]);
                    Interlocked.Increment(ref seen[b - 1]);
                }
            });
            await Task.WhenAll(callers);

            // every value from 1 to N was handed to exactly one caller: no reply went to the wrong operation
            Assert.All(seen, count => Assert.Equal(1, count));
            Assert.Equal(seen.Length, (long)await db.StringGetAsync(key));
        }
        finally
        {
            CompletionBatch.ChunkSize = before;
        }
    }
}
#endif
