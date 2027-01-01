using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading.Tasks;
using RESPite.Messages;
using StackExchange.Redis.Server;
using Xunit;
using static StackExchange.Redis.Server.RedisServer;

namespace StackExchange.Redis.Tests;

/// <summary>
/// Replica selection by replication lag (#3470): the measurement (a primary's offset history, looked up by a
/// replica's offset), the rules for what is in date, and the routing that reads them. See design/replica-lag.md.
/// </summary>
public class ReplicaLagTests(ITestOutputHelper log)
{
    private static readonly EndPoint Primary = new IPEndPoint(IPAddress.Loopback, 7000);
    private static readonly EndPoint Replica = new IPEndPoint(IPAddress.Loopback, 7001);

    private sealed class FakeClock
    {
        public long Now = 10_000;
        public long Read() => Now;
    }

    private static ReplicaLagTracker Tracker(FakeClock clock, int maxLag = 3000, int? cutoff = null, int heartbeat = 1000)
        => new(
            TimeSpan.FromMilliseconds(maxLag),
            cutoff is { } c ? TimeSpan.FromMilliseconds(c) : null,
            TimeSpan.FromMilliseconds(heartbeat),
            clock: clock.Read);

    private static RespHandshake.RoleReply PrimaryRole(long offset) => new(RespEndpointRole.Primary, RespEndpointRole.Replica, null, offset);

    private static RespHandshake.RoleReply ReplicaRole(long offset, bool connected = true)
        => new(RespEndpointRole.Replica, RespEndpointRole.Primary, null, offset, connected);

    private static void SamplePrimary(ReplicaLagTracker tracker, FakeClock clock, long offset)
        => tracker.OnRole(Primary, PrimaryRole(offset), clock.Now, null);

    private static void SampleReplica(ReplicaLagTracker tracker, long offset, bool connected = true)
        => tracker.OnRole(Replica, ReplicaRole(offset, connected), 0, Primary);

    private static ReplicaFreshness Judge(ReplicaLagTracker tracker) => tracker.Freshness(Replica, out _);

    [Fact]
    public void TheWorkedExample()
    {
        // design/replica-lag.md, "Worked example": ~360 KB/s, one sample a second; a replica at 1,400,000 at 13.0
        // has passed the 11.0 sample but not the 12.0 one, so its data is at most 2.0 s old
        var clock = new FakeClock();
        var tracker = Tracker(clock);
        foreach (var offset in new long[] { 1_000_000, 1_360_000, 1_720_000, 2_080_000 })
        {
            SamplePrimary(tracker, clock, offset);
            clock.Now += 1000;
        }

        clock.Now = 13_000;
        SampleReplica(tracker, 1_400_000);
        Assert.Equal(2000, tracker.LagForTest(Replica));
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker)); // under 3 s
    }

    [Fact]
    public void AtOrAboveTheNewestSampleIsNotBehind()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock);
        SamplePrimary(tracker, clock, 500);
        clock.Now += 800;
        SampleReplica(tracker, 500);
        Assert.Equal(0, tracker.LagForTest(Replica));

        SampleReplica(tracker, 600); // ahead of what we last asked the primary: caught up with it
        Assert.Equal(0, tracker.LagForTest(Replica));
    }

    [Fact]
    public void AnIdlePrimaryWithACaughtUpReplicaReadsZero()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock);
        for (int i = 0; i < 10; i++)
        {
            SamplePrimary(tracker, clock, 42); // nothing written
            clock.Now += 1000;
        }

        SampleReplica(tracker, 42);
        Assert.Equal(0, tracker.LagForTest(Replica));
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));
    }

    [Fact]
    public void LaggingIsFlaggedAboveTheThresholdAndClearedWellBelowIt()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 1000, heartbeat: 100);

        // the primary at offset N*100 at time 10,000 + N*100, so a replica at offset X is (now - (10,000 + X)) behind
        for (int i = 0; i <= 30; i++)
        {
            SamplePrimary(tracker, clock, i * 100);
            clock.Now += 100;
        }

        // now = 13,100; the samples run from 10,000 (offset 0) to 13,000 (offset 3000)
        SampleReplica(tracker, 1900); // the 11,900 sample: 1200 behind
        Assert.Equal(1200, tracker.LagForTest(Replica));
        Assert.Equal(ReplicaFreshness.Lagging, Judge(tracker));
        Assert.False(tracker.Strict);

        SampleReplica(tracker, 2200); // 900 behind: under the threshold, but not under 75% of it - still flagged
        Assert.Equal(ReplicaFreshness.Lagging, Judge(tracker));

        SampleReplica(tracker, 2400); // 700 behind: cleared
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));

        SampleReplica(tracker, 2200); // 900 again, but rising: not flagged until it passes the threshold
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));
    }

    [Fact]
    public void WithoutACutoffUnknownIsInDate()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock);
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker)); // never sampled
        Assert.False(tracker.MayExclude); // so routing does not even look

        SampleReplica(tracker, 100); // no primary history to measure against
        Assert.Null(tracker.LagForTest(Replica));
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));
    }

    [Fact]
    public void WithACutoffUnknownIsPastIt()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 1000, cutoff: 2000, heartbeat: 100);
        Assert.True(tracker.Strict);
        Assert.True(tracker.MayExclude);
        Assert.Equal(ReplicaFreshness.PastCutoff, Judge(tracker)); // never sampled

        SampleReplica(tracker, 100); // nothing to measure against: still unknown
        Assert.Equal(ReplicaFreshness.PastCutoff, Judge(tracker));

        for (int i = 0; i <= 30; i++)
        {
            SamplePrimary(tracker, clock, i * 100);
            clock.Now += 100;
        }

        SampleReplica(tracker, 3000); // caught up
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));

        SampleReplica(tracker, 1600); // 1500 behind: lagging, but under the cutoff
        Assert.Equal(ReplicaFreshness.Lagging, Judge(tracker));

        SampleReplica(tracker, 800); // 2300 behind: past it
        Assert.Equal(ReplicaFreshness.PastCutoff, Judge(tracker));
    }

    [Fact]
    public void AReplicaNotInSyncIsLagging()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock);
        SamplePrimary(tracker, clock, 100);
        SampleReplica(tracker, 100, connected: false); // connecting, syncing: data of no known age
        Assert.Equal(ReplicaFreshness.Lagging, Judge(tracker));

        SampleReplica(tracker, 100);
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));
    }

    [Fact]
    public void ASampleThatHasExpiredSaysNothing()
    {
        // a frozen heartbeat must not pin a replica out of rotation
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 1000, heartbeat: 100);
        SamplePrimary(tracker, clock, 100);
        SampleReplica(tracker, 100, connected: false);
        Assert.Equal(ReplicaFreshness.Lagging, Judge(tracker));

        clock.Now += 1000 + (2 * 100) + 1; // past the threshold plus two heartbeats
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));
    }

    [Fact]
    public void BehindEverythingRecordedIsLagging()
    {
        // the safe way to err: a replica behind the oldest sample is at least that old, and is flagged
        var clock = new FakeClock();
        var tracker = Tracker(clock);
        SamplePrimary(tracker, clock, 1000);
        clock.Now += 10;
        SampleReplica(tracker, 999);
        Assert.Equal(ReplicaFreshness.Lagging, Judge(tracker));
    }

    [Fact]
    public void AnOffsetThatGoesBackwardsStartsTheHistoryAgain()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock);
        SamplePrimary(tracker, clock, 1_000_000);
        clock.Now += 1000;
        SamplePrimary(tracker, clock, 50); // a new replication stream: the old history is not its history
        clock.Now += 10;
        SampleReplica(tracker, 50);
        Assert.Equal(0, tracker.LagForTest(Replica));
    }

    [Fact]
    public void AReplicaThatDoesNotAnswerIsLagging()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 1000, heartbeat: 100);
        Assert.True(tracker.BeginProbe(Replica));
        SamplePrimary(tracker, clock, 100);
        SampleReplica(tracker, 100);
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));

        Assert.True(tracker.BeginProbe(Replica));
        clock.Now += 500;
        Assert.False(tracker.BeginProbe(Replica)); // still outstanding: no second one
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));

        clock.Now += 600; // outstanding for 1100ms, over the threshold: a stalled replica
        Assert.False(tracker.BeginProbe(Replica));
        Assert.Equal(ReplicaFreshness.Lagging, Judge(tracker));

        SampleReplica(tracker, 100); // it answers, caught up
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));
        Assert.True(tracker.BeginProbe(Replica));
    }

    [Fact]
    public void APromotedReplicaStopsBeingMeasuredAsOne()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock);
        SamplePrimary(tracker, clock, 100);
        SampleReplica(tracker, 100, connected: false);
        Assert.Equal(ReplicaFreshness.Lagging, Judge(tracker));

        tracker.OnRole(Replica, PrimaryRole(200), clock.Now, null); // failover
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));
        Assert.Null(tracker.LagForTest(Replica));
    }

    [Theory]
    [InlineData(int.MaxValue - 100L)] // the sample expires after the 32-bit clock wraps
    [InlineData(uint.MaxValue - 100L)] // ...and around the unsigned wrap
    [InlineData(long.MaxValue / 2)]
    public void ExpiryIsRightAcrossTheClockWrapping(long start)
    {
        var clock = new FakeClock { Now = start };
        var tracker = Tracker(clock, maxLag: 1000, heartbeat: 100);
        SamplePrimary(tracker, clock, 100);
        SampleReplica(tracker, 100, connected: false);
        Assert.Equal(ReplicaFreshness.Lagging, Judge(tracker));

        clock.Now += 1000 + (2 * 100); // exactly at expiry: still counts
        Assert.Equal(ReplicaFreshness.Lagging, Judge(tracker));

        clock.Now += 1;
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));
    }

    [Fact]
    public void ALagTooLargeToPackReadsAsAtLeastThat()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 1000, cutoff: 2000, heartbeat: 100);
        SamplePrimary(tracker, clock, 100);
        SampleReplica(tracker, 100, connected: false); // lagging without a bound
        Assert.Equal(ReplicaFreshness.PastCutoff, tracker.Freshness(Replica, out var lag));
        Assert.Equal(long.MaxValue, lag); // ranked last among replicas

        clock.Now += 50;
        SampleReplica(tracker, 100);
        Assert.Equal(ReplicaFreshness.InDate, tracker.Freshness(Replica, out lag));
        Assert.Equal(0, lag);
    }

    [Theory]
    [InlineData(false, false, 0L)]
    [InlineData(true, false, 1234L)]
    [InlineData(false, true, 1L << 29)]
    [InlineData(true, true, (1L << 30) - 3)] // the largest lag stored exactly
    public void PackingKeepsEveryField(bool lagging, bool pastCutoff, long lag)
    {
        var packed = ReplicaLagTracker.Pack(lagging, pastCutoff, lag, -5);
        Assert.Equal(lagging, (packed & 1) != 0);
        Assert.Equal(pastCutoff, (packed & 2) != 0);
        Assert.Equal(lag, (packed >> 2) & ((1L << 30) - 1));
        Assert.Equal(-5, (int)((ulong)packed >> 32));
    }

    [Theory]
    [InlineData(2000, 50, 4)] // at least four samples
    [InlineData(2000, 1000, 6)] // 2s + two heartbeats, plus two
    [InlineData(500, 250, 6)]
    public void TheHistoryCoversTheWidestThreshold(int maxLag, int heartbeat, int expected)
    {
        var clock = new FakeClock();
        Assert.True(Tracker(clock, maxLag: maxLag, heartbeat: heartbeat).HistoryLength >= Math.Min(expected, 256));
    }

    [Fact]
    public void ConfigurationStringRoundTrips()
    {
        var config = ConfigurationOptions.Parse("localhost,maxReplicaLag=2000,maxReplicaFallbackLag=5000");
        Assert.Equal(TimeSpan.FromSeconds(2), config.MaxReplicaLag);
        Assert.Equal(TimeSpan.FromSeconds(5), config.MaxReplicaFallbackLag);

        var text = config.ToString();
        Assert.Contains("maxReplicaLag=2000", text);
        Assert.Contains("maxReplicaFallbackLag=5000", text);

        var clone = config.Clone();
        Assert.Equal(config.MaxReplicaLag, clone.MaxReplicaLag);
        Assert.Equal(config.MaxReplicaFallbackLag, clone.MaxReplicaFallbackLag);

        var plain = ConfigurationOptions.Parse("localhost");
        Assert.Null(plain.MaxReplicaLag);
        Assert.Null(plain.MaxReplicaFallbackLag);
        Assert.DoesNotContain("maxReplica", plain.ToString());
    }

    [Theory]
    [InlineData("maxReplicaLag=0")]
    [InlineData("maxReplicaLag=-5")]
    [InlineData("maxReplicaFallbackLag=0")]
    public void NonPositiveLagsAreRefused(string option)
        => Assert.Throws<ArgumentOutOfRangeException>(() => ConfigurationOptions.Parse("localhost," + option));

    [Fact]
    public void NonPositiveLagsAreRefusedOnTheProperty()
    {
        var config = new ConfigurationOptions();
        Assert.Throws<ArgumentOutOfRangeException>(() => config.MaxReplicaLag = TimeSpan.Zero);
        Assert.Throws<ArgumentOutOfRangeException>(() => config.MaxReplicaFallbackLag = TimeSpan.FromSeconds(-1));
        config.MaxReplicaLag = null; // off
    }

    [Fact]
    public void ACutoffBelowTheThresholdIsTheThreshold()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 3000, cutoff: 1000);
        Assert.Equal(3000, tracker.CutoffMilliseconds);
    }

    /// <summary>
    /// An in-process server whose <c>ROLE</c> reports offsets: the primary's advances with time, as if written to
    /// steadily, and each replica's is whatever the test says - by default caught up.
    /// </summary>
    private sealed class LagServer(ITestOutputHelper log) : InProcessTestServer(log)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        // replica port => its offset; absent means caught up with the primary
        public readonly ConcurrentDictionary<int, long> Stuck = new();

        // 1000 bytes a millisecond
        private long PrimaryOffset => 1_000_000 + (_clock.ElapsedMilliseconds * 1000);

        protected override TypedRedisValue Role(RedisClient client, in RedisRequest request)
        {
            var reply = base.Role(client, in request);
            var node = client?.Node;
            if (node is null) return reply;

            var offset = PrimaryOffset;
            var parts = reply.Span;
            if (parts.Length == 5)
            {
                // <role> <master-host> <master-port> <link-state> <offset>
                if (Stuck.TryGetValue(node.Port, out var stuck)) offset = stuck;
                var replica = TypedRedisValue.Rent(5, out var span, RespPrefix.Array);
                span[0] = TypedRedisValue.BulkString("slave");
                span[1] = TypedRedisValue.BulkString(parts[1].AsRedisValue());
                span[2] = TypedRedisValue.Integer((long)parts[2].AsRedisValue());
                span[3] = TypedRedisValue.BulkString("connected");
                span[4] = TypedRedisValue.Integer(offset);
                return replica;
            }

            var primary = TypedRedisValue.Rent(3, out var primarySpan, RespPrefix.Array);
            primarySpan[0] = TypedRedisValue.BulkString("master");
            primarySpan[1] = TypedRedisValue.Integer(offset);
            primarySpan[2] = TypedRedisValue.EmptyArray(RespPrefix.Array);
            return primary;
        }

        public long StuckNow() => PrimaryOffset;
    }

    private static (LagServer Server, EndPoint Primary, EndPoint A, EndPoint B) CreateLagServer(ITestOutputHelper log, ServerType serverType)
    {
        var server = new LagServer(log) { ServerType = serverType };
        GetHost(server.DefaultEndPoint, out var port);
        var a = server.AddReplicaNode(new IPEndPoint(IPAddress.Loopback, port + 1), server.DefaultEndPoint);
        var b = server.AddReplicaNode(new IPEndPoint(IPAddress.Loopback, port + 2), server.DefaultEndPoint);
        return (server, server.DefaultEndPoint, a, b);
    }

    private static async Task<ConnectionMultiplexer> ConnectAsync(LagServer server, int maxLag, int? cutoff = null)
    {
        var config = server.GetClientConfig(withPubSub: false);
        config.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
        config.MaxReplicaLag = TimeSpan.FromMilliseconds(maxLag);
        if (cutoff is { } c) config.MaxReplicaFallbackLag = TimeSpan.FromMilliseconds(c);
        return await ConnectionMultiplexer.ConnectAsync(config);
    }

    // where the core would send a read, without sending it: the in-process server's cluster replicas do not serve
    // keyed reads (they answer -MOVED). The core's routing, not IServer's GetServer(key), which is the selector's
    // answer and deliberately not lag-aware (design/replica-lag.md, "Routing").
    private static HashSet<EndPoint> Select(ConnectionMultiplexer conn, string? key, CommandFlags flags, int attempts = 30)
    {
        var core = conn.ConnectionsIfCreated!;
        var seen = new HashSet<EndPoint>();
        for (int i = 0; i < attempts; i++)
        {
            var chosen = key is not null && core.RoutesBySlotForTest
                ? core.EndpointForSlotForTest(ServerSelectionStrategy.GetHashSlot(key), RedisCommand.GET, flags)
                : core.EndpointForAnyForTest(RedisCommand.GET, flags);
            if (chosen is not null) seen.Add(chosen);
        }

        return seen;
    }

    private static async Task<bool> EventuallyAsync(Func<bool> condition, int timeoutMilliseconds = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
        while (!condition())
        {
            if (DateTime.UtcNow >= until) return false;
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        return true;
    }

    [Theory]
    [InlineData(ServerType.Cluster, "key")]
    [InlineData(ServerType.Standalone, "key")]
    [InlineData(ServerType.Standalone, null)] // keyless
    public async Task ALaggingReplicaIsPassedOverWhileAnotherIsInDate(ServerType serverType, string? key)
    {
        var (server, primary, a, b) = CreateLagServer(log, serverType);
        using (server)
        {
            await using var conn = await ConnectAsync(server, maxLag: 400);
            Assert.Equal(new HashSet<EndPoint> { a, b }, Select(conn, key, CommandFlags.PreferReplica)); // both in date

            GetHost(b, out var bPort);
            server.Stuck[bPort] = server.StuckNow(); // b stops replicating
            Assert.True(await EventuallyAsync(() => Select(conn, key, CommandFlags.PreferReplica).SetEquals(new[] { a })), "b was never passed over");
            Assert.Equal(new HashSet<EndPoint> { a }, Select(conn, key, CommandFlags.DemandReplica));

            server.Stuck.TryRemove(bPort, out _); // b catches up
            Assert.True(await EventuallyAsync(() => Select(conn, key, CommandFlags.PreferReplica).Contains(b)), "b never came back");
            Assert.DoesNotContain(primary, Select(conn, key, CommandFlags.PreferReplica));
        }
    }

    [Theory]
    [InlineData(ServerType.Cluster)]
    [InlineData(ServerType.Standalone)]
    public async Task WithNoCutoffAllLaggingStillReadsFromAReplica(ServerType serverType)
    {
        var (server, primary, a, b) = CreateLagServer(log, serverType);
        using (server)
        {
            await using var conn = await ConnectAsync(server, maxLag: 400);
            GetHost(a, out var aPort);
            GetHost(b, out var bPort);
            var now = server.StuckNow();
            server.Stuck[aPort] = now;
            server.Stuck[bPort] = now - 1_000_000; // b further behind

            // both lagging: the least-lagged serves, and the primary's load is unchanged
            Assert.True(await EventuallyAsync(() => Select(conn, "key", CommandFlags.PreferReplica).SetEquals(new[] { a })), "a was not preferred");
            Assert.Equal(new HashSet<EndPoint> { a }, Select(conn, "key", CommandFlags.DemandReplica));
        }
    }

    [Theory]
    [InlineData(ServerType.Cluster, "key")]
    [InlineData(ServerType.Standalone, "key")]
    [InlineData(ServerType.Standalone, null)] // keyless
    public async Task PastTheCutoffAPreferredReadGoesToThePrimary(ServerType serverType, string? key)
    {
        var (server, primary, a, b) = CreateLagServer(log, serverType);
        using (server)
        {
            await using var conn = await ConnectAsync(server, maxLag: 400, cutoff: 400);
            Assert.True(await EventuallyAsync(() => Select(conn, key, CommandFlags.PreferReplica).SetEquals(new[] { a, b })), "replicas never in date");

            GetHost(a, out var aPort);
            GetHost(b, out var bPort);
            var now = server.StuckNow();
            server.Stuck[aPort] = now;
            server.Stuck[bPort] = now;

            Assert.True(await EventuallyAsync(() => Select(conn, key, CommandFlags.PreferReplica).SetEquals(new[] { primary })), "reads never moved to the primary");

            // a demand is never moved to the primary: lag is not an outage
            var demanded = Select(conn, key, CommandFlags.DemandReplica);
            Assert.DoesNotContain(primary, demanded);
            Assert.NotEmpty(demanded);

            server.Stuck.Clear();
            Assert.True(await EventuallyAsync(() => !Select(conn, key, CommandFlags.PreferReplica).Contains(primary)), "reads never came back to the replicas");
        }
    }

    [Fact]
    public async Task PreferAnyLeavesOutALaggingReplica()
    {
        var (server, primary, a, b) = CreateLagServer(log, ServerType.Cluster);
        using (server)
        {
            await using var conn = await ConnectAsync(server, maxLag: 400);
            GetHost(b, out var bPort);
            server.Stuck[bPort] = server.StuckNow();

            Assert.True(await EventuallyAsync(() => Select(conn, "key", CommandFlags.PreferAny, attempts: 60).SetEquals(new[] { primary, a })), "b was never left out");
        }
    }

    [Fact]
    public async Task OffTheReplicasAreNeverMeasured()
    {
        var (server, primary, a, b) = CreateLagServer(log, ServerType.Cluster);
        using (server)
        {
            var config = server.GetClientConfig(withPubSub: false);
            config.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
            await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
            Assert.Null(conn.ConnectionsIfCreated!.ReplicaLagForTest);

            GetHost(b, out var bPort);
            server.Stuck[bPort] = 0;
            await Task.Delay(500, TestContext.Current.CancellationToken);
            Assert.Equal(new HashSet<EndPoint> { a, b }, Select(conn, "key", CommandFlags.PreferReplica));
        }
    }
}
