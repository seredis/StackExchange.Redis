﻿using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// Replica lag (#3470) against real servers: a replica stalled with <c>DEBUG SLEEP</c>, on the DEBUG-enabled pair
/// (6386/6387) kept apart from the servers other tests share. See design/replica-lag.md, "Tests".
/// </summary>
public class ReplicaLagServerTests(ITestOutputHelper log)
{
    private const int HeartbeatMilliseconds = 250;
    private const int MaxLagMilliseconds = 1000;
    private const int SleepSeconds = 3;

    // how late either transition may be beyond what the design promises: scheduling on a busy runner, and the
    // round trips the measurement already allows for
    private const int SlackMilliseconds = 1500;

    [Fact]
    public async Task AStalledReplicaIsFlaggedAndRecovers()
    {
        Skip.IfNoDebugPair();
        var config = TestConfig.Current;

        var options = ConfigurationOptions.Parse($"{config.DebugPrimaryServerAndPort},{config.DebugReplicaServerAndPort}");
        options.HeartbeatInterval = TimeSpan.FromMilliseconds(HeartbeatMilliseconds);
        options.MaxReplicaLag = TimeSpan.FromMilliseconds(MaxLagMilliseconds);
        options.MaxReplicaFallbackLag = TimeSpan.FromMilliseconds(MaxLagMilliseconds); // so routing shows it too
        await using var conn = await ConnectionMultiplexer.ConnectAsync(options);

        var primary = conn.GetServer(config.DebugPrimaryServerAndPort).EndPoint;
        var replica = conn.GetServer(config.DebugReplicaServerAndPort).EndPoint;
        var lag = conn.ConnectionsIfCreated!.ReplicaLagForTest!;
        ReplicaFreshness Freshness() => lag.Freshness(replica, out _);

        // steady writes, so the primary's offset moves and the replica has something to fall behind on
        using var stop = new CancellationTokenSource();
        var db = conn.GetDatabase();
        var writer = Task.Run(async () =>
        {
            var key = Me();
            while (!stop.IsCancellationRequested)
            {
                await db.StringSetAsync(key, Guid.NewGuid().ToString());
                await Task.Delay(20);
            }
        });

        try
        {
            Assert.True(await ReplicaLagTests.EventuallyAsync(() => Freshness() == ReplicaFreshness.InDate), "the replica was never measured in date");
            Assert.Equal(new HashSet<EndPoint> { replica }, ReplicaLagTests.Select(conn, null, CommandFlags.PreferReplica));

            // stall the replica from a connection of its own: the server stops answering anything, ROLE included
            var admin = ConfigurationOptions.Parse(config.DebugReplicaServerAndPort);
            admin.AllowAdmin = true;
            await using var stall = await ConnectionMultiplexer.ConnectAsync(admin);
            var clock = Stopwatch.StartNew();
            var sleeping = stall.GetServer(config.DebugReplicaServerAndPort).ExecuteAsync("DEBUG", "SLEEP", SleepSeconds);

            // flagged within MaxReplicaLag plus two heartbeats: the outstanding ROLE is what gives it away, and it is sent
            // up to a heartbeat after the stall starts and noticed as overdue at the heartbeat after the threshold
            Assert.True(
                await ReplicaLagTests.EventuallyAsync(() => Freshness() != ReplicaFreshness.InDate, (SleepSeconds * 1000) + SlackMilliseconds),
                "the stalled replica was never flagged");
            var flaggedAfter = clock.ElapsedMilliseconds;
            log.WriteLine($"flagged after {flaggedAfter}ms (promised: within {MaxLagMilliseconds + (2 * HeartbeatMilliseconds)}ms)");
            Assert.True(flaggedAfter <= MaxLagMilliseconds + (2 * HeartbeatMilliseconds) + SlackMilliseconds, $"flagged after {flaggedAfter}ms");
            Assert.Equal(new HashSet<EndPoint> { primary }, ReplicaLagTests.Select(conn, null, CommandFlags.PreferReplica)); // past the cutoff

            await sleeping;
            var awake = clock.ElapsedMilliseconds;

            // back in date within a heartbeat or two of answering again
            Assert.True(
                await ReplicaLagTests.EventuallyAsync(() => Freshness() == ReplicaFreshness.InDate, (2 * HeartbeatMilliseconds) + SlackMilliseconds),
                "the replica never came back in date");
            log.WriteLine($"back in date {clock.ElapsedMilliseconds - awake}ms after it woke (promised: a heartbeat or two, {HeartbeatMilliseconds}ms each)");
            Assert.True(await ReplicaLagTests.EventuallyAsync(() => ReplicaLagTests.Select(conn, null, CommandFlags.PreferReplica).SetEquals(new[] { replica })), "reads never came back to the replica");
        }
        finally
        {
            stop.Cancel();
            await writer;
        }
    }

    private static string Me([System.Runtime.CompilerServices.CallerMemberName] string caller = "") => "replica-lag:" + caller;
}
