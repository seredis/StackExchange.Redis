using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// A conditional transaction sent as soon as the connect returns must not stall behind the handshake's own
/// follow-up work. On v3 the handshake's <c>INFO replication</c> waited on the read loop for the write lock a
/// conditional transaction held, until the timeout (#3348, fixed on main by #3447); v4's core has no such lock,
/// and this pins that the scenario stays fast. (Main's mechanism test, which drives v3's write lock directly,
/// has no v4 counterpart.)
/// </summary>
public class TransactionAfterConnectTests(ITestOutputHelper log) : TestBase(log)
{
    // The scenario itself: racy by nature, so this is many rounds of "connect, then a conditional transaction at
    // once". A round that deadlocks runs to the 5s timeout, where a healthy one takes milliseconds.
    [Fact]
    public async Task ConditionalTransactionStraightAfterConnect()
    {
        const int Rounds = 150, Parallel = 16;
        using var server = new InProcessTestServer(Output);
        var config = server.GetClientConfig(withPubSub: false);

        using (var seed = await ConnectionMultiplexer.ConnectAsync(config))
        {
            Assert.True(await seed.GetDatabase().StringSetAsync("fresh:key", "seed"));
        }

        var worst = TimeSpan.Zero;
        for (int round = 0; round < Rounds; round++)
        {
            var conns = new ConnectionMultiplexer?[Parallel];
            var watch = Stopwatch.StartNew();
            try
            {
                await Task.WhenAll(Enumerable.Range(0, Parallel).Select(i => Task.Run(async () =>
                {
                    conns[i] = await ConnectionMultiplexer.ConnectAsync(config);
                    var tran = conns[i]!.GetDatabase().CreateTransaction();
                    tran.AddCondition(Condition.KeyExists("fresh:key"));
                    _ = tran.StringSetAsync("fresh:out", i);
                    Assert.True(await tran.ExecuteAsync());
                })));
                watch.Stop();
            }
            finally
            {
                foreach (var conn in conns) conn?.Dispose();
            }

            if (watch.Elapsed > worst) worst = watch.Elapsed;
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2.5), $"round {round} took {watch.ElapsedMilliseconds}ms");
        }
        Log($"worst round: {worst.TotalMilliseconds:F0}ms");
    }
}
