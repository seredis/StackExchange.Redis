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
    public void AtOrAboveTheNewestSampleIsNoOlderThanIt()
    {
        // caught up with what we last saw of the primary - but the primary may have moved on since, so the honest
        // answer is the age of that sample, not zero: the measurement only ever overstates
        var clock = new FakeClock();
        var tracker = Tracker(clock);
        SamplePrimary(tracker, clock, 500);
        clock.Now += 800;
        SampleReplica(tracker, 500);
        Assert.Equal(800, tracker.LagForTest(Replica));

        SampleReplica(tracker, 600); // ahead of what we last asked the primary: still only known up to that sample
        Assert.Equal(800, tracker.LagForTest(Replica));
    }

    [Fact]
    public void AnIdlePrimaryWithACaughtUpReplicaReadsUnderAHeartbeat()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock);
        for (int i = 0; i < 10; i++)
        {
            SamplePrimary(tracker, clock, 42); // nothing written
            clock.Now += 1000;
        }

        SampleReplica(tracker, 42);
        Assert.Equal(1000, tracker.LagForTest(Replica)); // the newest sample's age: one heartbeat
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
    public void BehindAShortHistoryIsUnknownNotLagging()
    {
        // just after connecting, the history is a sample or two; a replica a few bytes behind it is "at least 10ms
        // old", which is no evidence of lag - so it is unknown (in date without a cutoff), not flagged and logged
        var clock = new FakeClock();
        var logger = new ListLogger();
        var tracker = new ReplicaLagTracker(TimeSpan.FromSeconds(3), null, TimeSpan.FromSeconds(1), logger, clock.Read);
        tracker.OnRole(Primary, PrimaryRole(1000), clock.Now, null);
        clock.Now += 10;
        tracker.OnRole(Replica, ReplicaRole(999), 0, Primary);
        Assert.Null(tracker.LagForTest(Replica));
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));
        Assert.False(tracker.IsFlaggedForTest(Replica));
        Assert.Empty(logger.Messages);
    }

    [Fact]
    public void BehindAShortHistoryWithACutoffIsPastIt()
    {
        // the same, where unknown is not trusted
        var clock = new FakeClock();
        var tracker = Tracker(clock, cutoff: 5000);
        SamplePrimary(tracker, clock, 1000);
        clock.Now += 10;
        SampleReplica(tracker, 999);
        Assert.Equal(ReplicaFreshness.PastCutoff, Judge(tracker));
    }

    [Fact]
    public void BehindAHistoryThatSpansTheThresholdIsLagging()
    {
        // behind everything recorded, where that already goes back further than the threshold: at least that old
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 1000, heartbeat: 100);
        for (int i = 0; i < 12; i++) // within the history's 14
        {
            SamplePrimary(tracker, clock, 1000 + i);
            clock.Now += 100;
        }

        SampleReplica(tracker, 999);

        // the oldest sample's age (1200, the lower bound) plus one byte at 11 bytes per 1100ms: ranked as 1300
        Assert.Equal(1300, tracker.LagForTest(Replica));
        Assert.Equal(ReplicaFreshness.Lagging, Judge(tracker));
    }

    [Fact]
    public void TwoReplicasBehindTheHistoryAreRankedByHowFar()
    {
        // both behind everything recorded share the same lower bound; the estimate still says which is further behind,
        // so the least-lagged fallback picks the nearer one rather than alternating
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 400, heartbeat: 100);
        for (int i = 0; i < 20; i++)
        {
            SamplePrimary(tracker, clock, 1_000_000 + (i * 100_000L)); // 1000 bytes a millisecond
            clock.Now += 100;
        }

        var far = new IPEndPoint(IPAddress.Loopback, 7002);
        SampleReplica(tracker, 500_000);
        tracker.OnRole(far, ReplicaRole(100_000), 0, Primary);
        Assert.Equal(ReplicaFreshness.Lagging, tracker.Freshness(Replica, out var near));
        Assert.Equal(ReplicaFreshness.Lagging, tracker.Freshness(far, out var farther));
        Assert.True(near < farther, $"{near} vs {farther}");
    }

    [Fact]
    public void ALongCutoffIsMeasuredNotAssumed()
    {
        // a cutoff of ten minutes at one sample a second needs 600-odd samples; the history grows to hold them, so a
        // replica five minutes behind is measured as that - lagging, but not past the cutoff
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 1000, cutoff: 600_000, heartbeat: 1000);
        Assert.True(tracker.HistoryLength > 600);
        for (int i = 0; i < 700; i++)
        {
            SamplePrimary(tracker, clock, i * 100L);
            clock.Now += 1000;
        }

        Assert.True(tracker.HistoryCapacityForTest(Primary) > 600);
        var fiveMinutesAgo = 400 * 100L; // the offset of the sample taken at 410,000; now is 710,000
        SampleReplica(tracker, fiveMinutesAgo);
        Assert.Equal(300_000, tracker.LagForTest(Replica));
        Assert.Equal(ReplicaFreshness.Lagging, Judge(tracker));
    }

    [Fact]
    public void TheHistoryStartsSmall()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 1000, cutoff: 600_000, heartbeat: 1000);
        SamplePrimary(tracker, clock, 100);
        Assert.Equal(16, tracker.HistoryCapacityForTest(Primary));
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
        Assert.Equal(10, tracker.LagForTest(Replica)); // measured against the new stream's one sample
    }

    [Fact]
    public void AReplicaThatDoesNotAnswerIsLagging()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 1000, heartbeat: 100);
        Assert.True(tracker.BeginProbe(Replica));
        SamplePrimary(tracker, clock, 100);
        SampleReplica(tracker, 100);
        tracker.EndProbe(Replica);
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));

        Assert.True(tracker.BeginProbe(Replica));
        clock.Now += 500;
        Assert.False(tracker.BeginProbe(Replica)); // still outstanding: no second one
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));

        clock.Now += 600; // outstanding for 1100ms, over the threshold: a stalled replica
        Assert.False(tracker.BeginProbe(Replica));
        Assert.Equal(ReplicaFreshness.Lagging, Judge(tracker));

        SamplePrimary(tracker, clock, 100);
        SampleReplica(tracker, 100); // it answers, caught up
        tracker.EndProbe(Replica);
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));
        Assert.True(tracker.BeginProbe(Replica));
    }

    [Fact]
    public void AStalledReplicaIsPastTheCutoff()
    {
        // its true lag is at least how long it has not answered, and not known to be under the cutoff: with a
        // cutoff set, that is past it
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 1000, cutoff: 60_000, heartbeat: 100);
        SamplePrimary(tracker, clock, 100);
        SampleReplica(tracker, 100);
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));

        Assert.True(tracker.BeginProbe(Replica));
        clock.Now += 1100;
        Assert.False(tracker.BeginProbe(Replica));
        Assert.Equal(ReplicaFreshness.PastCutoff, Judge(tracker));
    }

    [Fact]
    public void ProbingAPrimaryLeavesNoReplicaState()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock);
        for (int i = 0; i < 3; i++)
        {
            Assert.True(tracker.BeginProbe(Primary));
            SamplePrimary(tracker, clock, 100 + i);
            tracker.EndProbe(Primary);
            Assert.False(tracker.HasReplicaStateForTest(Primary));
        }
    }

    [Fact]
    public void AnOutstandingHeartbeatProbeIsNotClearedByAHandshake()
    {
        // the handshake's ROLE is not the heartbeat's: answering it must not let a second heartbeat probe go out
        var clock = new FakeClock();
        var tracker = Tracker(clock);
        SamplePrimary(tracker, clock, 100);
        Assert.True(tracker.BeginProbe(Replica));
        SampleReplica(tracker, 100); // a reconnect's handshake, say
        Assert.False(tracker.BeginProbe(Replica));
    }

    [Fact]
    public void AnExpiredFlagIsSweptAway()
    {
        // a flagged replica that stops being sampled (disconnected) must not keep routing looking things up
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 1000, heartbeat: 100);
        SamplePrimary(tracker, clock, 100);
        SampleReplica(tracker, 100, connected: false);
        Assert.True(tracker.MayExclude);

        tracker.Sweep();
        Assert.True(tracker.MayExclude); // not expired yet

        clock.Now += 1000 + (2 * 100) + 1;
        tracker.Sweep();
        Assert.False(tracker.MayExclude);
        Assert.Equal(ReplicaFreshness.InDate, Judge(tracker));
    }

    [Fact]
    public void LagIsLoggedOnTransitionsOnly()
    {
        var clock = new FakeClock();
        var logger = new ListLogger();
        var tracker = new ReplicaLagTracker(TimeSpan.FromSeconds(1), null, TimeSpan.FromMilliseconds(100), logger, clock.Read);
        tracker.OnRole(Primary, PrimaryRole(100), clock.Now, null);
        tracker.OnRole(Replica, ReplicaRole(100, connected: false), 0, Primary);
        tracker.OnRole(Replica, ReplicaRole(100, connected: false), 0, Primary);
        Assert.Single(logger.Messages);
        Assert.Contains("lagging", logger.Messages[0]);

        // unknown (a primary not yet heard from) is not "caught up"
        tracker.OnRole(Replica, ReplicaRole(100), 0, null);
        Assert.Single(logger.Messages);

        tracker.OnRole(Replica, ReplicaRole(100), 0, Primary);
        Assert.Equal(2, logger.Messages.Count);
        Assert.Contains("caught up", logger.Messages[1]);
    }

    [Fact]
    public void TheSoleLivePrimaryIsTheOneThatAnswered()
    {
        var clock = new FakeClock();
        var tracker = Tracker(clock, maxLag: 1000, heartbeat: 100);
        var other = new IPEndPoint(IPAddress.Loopback, 7002);
        Assert.Null(tracker.SoleLivePrimary());

        SamplePrimary(tracker, clock, 100);
        Assert.Equal(Primary, tracker.SoleLivePrimary());

        tracker.OnRole(other, PrimaryRole(100), clock.Now, null);
        Assert.Null(tracker.SoleLivePrimary()); // two answering: ambiguous

        // the old one goes quiet (failed over, not back yet); the one still answering is the primary
        clock.Now += 1000 + (2 * 100) + 1;
        tracker.OnRole(other, PrimaryRole(200), clock.Now, null);
        Assert.Equal(other, tracker.SoleLivePrimary());
    }

    [Fact]
    public void CannotMeasureIsLoggedOnce()
    {
        var logger = new ListLogger();
        var tracker = new ReplicaLagTracker(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), logger);
        tracker.CannotMeasure("a refused ROLE (NOPERM)");
        tracker.CannotMeasure("a refused ROLE (NOPERM)");
        Assert.Equal(2, tracker.CannotMeasureCount);
        var message = Assert.Single(logger.Messages);
        Assert.Contains("NOPERM", message);
        Assert.Contains("go to the primary", message); // says what that means, with a cutoff
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public readonly List<string> Messages = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Messages) Messages.Add(formatter(state, exception));
        }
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
        Assert.Equal(50, lag); // the newest sample's age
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
        Assert.True(Tracker(clock, maxLag: maxLag, heartbeat: heartbeat).HistoryLength >= Math.Min(expected, ReplicaLagTracker.MaxHistoryLength));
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

        // what a replica's ROLE names as its primary, when it should not be the address the client was given: the
        // replication layer's spelling (an IP where we were given a host name, a container's own address)
        public string? ReportPrimaryAs { get; set; }

        // ROLE refused, as an ACL without @admin refuses it
        public bool RefuseRole { get; set; }

        // 1000 bytes a millisecond
        private long PrimaryOffset => 1_000_000 + (_clock.ElapsedMilliseconds * 1000);

        protected override TypedRedisValue Role(RedisClient client, in RedisRequest request)
        {
            if (RefuseRole) return TypedRedisValue.Error("NOPERM User default has no permissions to run the 'role' command");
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
                span[1] = ReportPrimaryAs is { } reported ? TypedRedisValue.BulkString(reported) : TypedRedisValue.BulkString(parts[1].AsRedisValue());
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
    internal static HashSet<EndPoint> Select(ConnectionMultiplexer conn, string? key, CommandFlags flags, int attempts = 30)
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

    internal static async Task<bool> EventuallyAsync(Func<bool> condition, int timeoutMilliseconds = 5000)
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

    [Fact]
    public async Task AReplicaNamingItsPrimaryDifferentlyIsStillMeasured()
    {
        // the replica's ROLE names its primary as replication sees it, not as we were told it (a host name we were
        // given, an IP it reports; an address inside a container). Pairing must come from our own view, or the
        // replica is never measured - silently
        var (server, primary, a, b) = CreateLagServer(log, ServerType.Standalone);
        using (server)
        {
            server.ReportPrimaryAs = "10.255.0.1";
            await using var conn = await ConnectAsync(server, maxLag: 400);
            await conn.ReconfigureAsync("test"); // the role refresh (ConfigCheckSeconds) records the replica's view of its primary

            GetHost(b, out var bPort);
            server.Stuck[bPort] = server.StuckNow();
            Assert.True(await EventuallyAsync(() => Select(conn, "key", CommandFlags.PreferReplica).SetEquals(new[] { a })), "b was never passed over");
            Assert.NotNull(conn.ConnectionsIfCreated!.ReplicaLagForTest!.LagForTest(b));
        }
    }

    [Fact]
    public async Task ARefusedRoleIsReported()
    {
        // no @admin in the ACL: nothing can be measured, and with a cutoff that means every preferred read goes to the
        // primary - which must not happen silently
        var (server, primary, a, b) = CreateLagServer(log, ServerType.Cluster);
        using (server)
        {
            server.RefuseRole = true;
            await using var conn = await ConnectAsync(server, maxLag: 400, cutoff: 400);
            var lag = conn.ConnectionsIfCreated!.ReplicaLagForTest!;
            Assert.True(await EventuallyAsync(() => lag.CannotMeasureCount > 0), "the refusal was never noticed");
            Assert.Equal(new HashSet<EndPoint> { primary }, Select(conn, "key", CommandFlags.PreferReplica));
        }
    }

    [Fact]
    public async Task AfterAFailoverReplicasAreMeasuredAgainstTheNewPrimary()
    {
        var (server, primary, a, b) = CreateLagServer(log, ServerType.Cluster);
        using (server)
        {
            await using var conn = await ConnectAsync(server, maxLag: 400);
            Assert.True(await EventuallyAsync(() => Select(conn, "key", CommandFlags.PreferReplica).SetEquals(new[] { a, b })), "replicas never in date");

            server.Failover(a); // a leads now; the old primary and b replicate it
            await conn.ReconfigureAsync("test");
            Assert.True(await EventuallyAsync(() => Select(conn, "key", CommandFlags.PreferReplica).SetEquals(new[] { primary, b })), "the new replicas were never used");

            // b paired with a stale primary would be unmeasured (in date, without a cutoff), and never passed over
            GetHost(b, out var bPort);
            server.Stuck[bPort] = server.StuckNow();
            Assert.True(await EventuallyAsync(() => Select(conn, "key", CommandFlags.PreferReplica).SetEquals(new[] { primary })), "b was never passed over");
        }
    }
}
