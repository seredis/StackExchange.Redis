using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests.Issues
{
    // AbandonPendingBacklog (on dispose, or on connection failure with AbortPendingOnConnectionFailure) used to
    // dequeue without the backlog lock, racing CheckBacklogForTimeouts: that peeks, locks, then dequeues, and
    // relies on being the only dequeuer. Losing the race dequeued a message that was then never completed.
    // Adapted from the test in #2430 by Kornel Pal.
    public class Issue2430Tests(ITestOutputHelper output) : TestBase(output)
    {
        [Fact]
        [Trait(TestCategories.Category, TestCategories.SimulatedConnectionFailure)]
        public async Task DisposeWhileTimingOutBacklogCompletesEverything()
        {
            var options = ConfigurationOptions.Parse(GetConfiguration());
            options.Protocol = TestContext.Current.GetProtocol();
            options.BacklogPolicy = new()
            {
                QueueWhileDisconnected = true,
                AbortPendingOnConnectionFailure = false,
            };
            options.AbortOnConnectFail = false;
            options.ConnectRetry = 0;
            options.AsyncTimeout = 1;
            options.SyncTimeout = 1;
            options.AllowAdmin = true;
            options.AllowSimulateConnectionFailure = true;

            var conn = await ConnectionMultiplexer.ConnectAsync(options, Writer);
            Task[] backlog;
            try
            {
                var db = conn.GetDatabase();
                var server = conn.GetServerSnapshot()[0];
                Assert.SkipUnless(server.CanSimulateConnectionFailure, "Skipping because server cannot simulate connection failure");

                // disconnect, and stay disconnected, so everything below goes to the backlog
                conn.AllowConnect = false;
                server.SimulateConnectionFailure(SimulatedFailureType.All);
                Assert.False(conn.IsConnected);

                // a long backlog widens the window in which the timeout sweep and the dispose overlap
                backlog = new Task[25_000];
                for (int i = 0; i < backlog.Length; i++)
                {
                    backlog[i] = db.PingAsync();
                }

                // wait until the timeout sweep has started on the backlog
                Assert.True(Task.WaitAny(backlog, 5000) != -1, "Nothing timed out");
            }
            finally
            {
                conn.Dispose();
            }

            // every backlogged command must reach a terminal state; a lost one would never complete.
            //
            // Polled, rather than awaiting Task.WhenAll: that builds one aggregate of every fault, and if the wait
            // gave up first, nothing observed it - the finalizer then reported it later, in some other test, and
            // formatting an aggregate that size is quadratic on .NET Framework. Every task is observed on the way
            // out instead, whether or not the wait succeeded.
            int incomplete;
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(30);
                while ((incomplete = backlog.Count(static t => !t.IsCompleted)) > 0 && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(100);
                }
            }
            finally
            {
                foreach (var task in backlog)
                {
                    _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
            Assert.Equal(0, incomplete);
            foreach (var task in backlog)
            {
                Assert.True(task.IsFaulted, "Not faulted");
                var ex = task.Exception!.InnerException;
                Assert.True(ex is RedisTimeoutException or RedisConnectionException or ObjectDisposedException, $"Wrong exception: {ex}");
            }
        }
    }
}
