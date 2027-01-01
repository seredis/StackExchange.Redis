using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

[Collection(NonParallelCollection.Name)] // because I need to measure some things that could get confused
public class GarbageCollectionTests(ITestOutputHelper helper) : TestBase(helper)
{
    private static void ForceGC()
    {
        for (int i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced);
            GC.WaitForPendingFinalizers();
        }
    }

    [Fact]
    public async Task MuxerIsCollected()
    {
#if DEBUG
        Assert.Skip("Only predictable in release builds");
#endif
        // this is more nuanced than it looks; multiple sockets with
        // async callbacks, plus a heartbeat on a timer

        // deliberately not "using" - we *want* to leak this
        var conn = Create();
        await conn.GetDatabase().PingAsync(); // smoke-test

        ForceGC();

// #if DEBUG // this counter only exists in debug
//            int before = ConnectionMultiplexer.CollectedWithoutDispose;
// #endif
        var wr = new WeakReference(conn);
        conn = null;

        for (int i = 0; i < 5 && wr.IsAlive; i++)
        {
            ForceGC();
            await Task.Delay(2000).ForAwait(); // GC is twitchy
            ForceGC();
        }

        // should be collectable
        Assert.Null(wr.Target);
        // just to ensure we wrote conn, and to suppress a warning
        Assert.Null(conn);

// #if DEBUG // this counter only exists in debug
//            int after = ConnectionMultiplexer.CollectedWithoutDispose;
//            Assert.Equal(before + 1, after);
// #endif
    }

    [Fact]
    public async Task DisposedResp3MuxerIsCollectedWithinTheSyncTimeout()
    {
#if DEBUG
        Assert.Skip("Only predictable in release builds");
#endif
        // On RESP3 against a server that can't share its connection with pub/sub, the handshake dials the
        // subscription connection with a publish hold, and the dial waited on a timer for the full sync
        // timeout. The pending timer kept the multiplexer reachable for that long after Dispose, on every such
        // connect (#3397 made it every one, by making sharing `Auto`). The sync timeout here is far longer
        // than the test waits, so a pass means the wait was cut short, not that the timer ran out.
        var wr = await ConnectPingAndDisposeAsync();

        for (int i = 0; i < 10 && wr.IsAlive; i++)
        {
            ForceGC();
            await Task.Delay(100).ForAwait();
        }

        Assert.False(wr.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)] // so no local in the caller keeps the multiplexer alive
    private async Task<WeakReference> ConnectPingAndDisposeAsync()
    {
        var conn = Create(protocol: RedisProtocol.Resp3, syncTimeout: 30_000, asyncTimeout: 30_000, shared: false, require: RedisFeatures.v6_0_0);
        await conn.GetDatabase().PingAsync();
        var wr = new WeakReference(conn);
        conn.Dispose();
        conn = null;
        return wr;
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.SimulatedConnectionFailure)]
    public async Task UnrootedBackloggedAsyncTaskIsCompletedOnTimeout()
    {
        Skip.UnlessLongRunning();
        // Run the test on a separate thread without keeping a reference to the task to ensure
        // that there are no references to the variables in test task from the main thread.
        // WithTimeout must not be used within Task.Run because timers are rooted and would keep everything alive.
        var startGC = new TaskCompletionSource<bool>();
        Task? completedTestTask = null;
        _ = Task.Run(async () =>
        {
            await using var conn = await ConnectionMultiplexer.ConnectAsync(
                new ConfigurationOptions()
                {
                    BacklogPolicy = BacklogPolicy.Default,
                    AbortOnConnectFail = false,
                    ConnectTimeout = 50,
                    SyncTimeout = 1000,
                    AllowAdmin = true,
                    AllowSimulateConnectionFailure = true,
                    EndPoints = { GetConfiguration() },
                },
                Writer);
            var db = conn.GetDatabase();

            // Disconnect and don't allow re-connection
            conn.AllowConnect = false;
            var server = conn.GetServerSnapshot()[0];
            server.SimulateConnectionFailure(SimulatedFailureType.All);
            Assert.False(conn.IsConnected);

            var pingTask = Assert.ThrowsAsync<RedisConnectionException>(() => db.PingAsync());
            startGC.SetResult(true);
            await pingTask;
        }).ContinueWith(testTask => Volatile.Write(ref completedTestTask, testTask));

        // Use sync wait and sleep to ensure a more timely GC.
        var timeoutTask = Task.Delay(5000);
        Task.WaitAny(startGC.Task, timeoutTask);
        while (Volatile.Read(ref completedTestTask) == null && !timeoutTask.IsCompleted)
        {
            ForceGC();
            Thread.Sleep(200);
        }

        var testTask = Volatile.Read(ref completedTestTask);
        if (testTask == null) Assert.Fail("Timeout.");

        await testTask;
    }
}
