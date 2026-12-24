using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using StackExchange.Redis.Server;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// #2264: a primary configured by host name is demoted in place while the name moves to the new primary, as on an
/// ElastiCache failover. The old connections stay healthy, so only a deliberate reconnect looks the name up again.
/// </summary>
public class DemotedDnsPrimaryUnitTests(ITestOutputHelper log)
{
    // documentation-range addresses (RFC 5737): a node that is not in-process can never be reached by accident
    private static readonly EndPoint NodeA = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 6379);
    private static readonly EndPoint NodeB = new IPEndPoint(IPAddress.Parse("192.0.2.2"), 6379);
    private static readonly DnsEndPoint PrimaryName = new("primary.example", 6379);

    /// <summary>Refuses writes on a replica, as a real server with <c>replica-read-only yes</c> does.</summary>
    private sealed class ReadOnlyReplicaServer(ITestOutputHelper log, EndPoint endpoint) : InProcessTestServer(log, endpoint)
    {
        protected override TypedRedisValue Set(RedisClient client, in RedisRequest request)
            => string.IsNullOrEmpty(client.Node?.PrimaryId)
                ? base.Set(client, in request)
                : TypedRedisValue.Error("READONLY You can't write against a read only replica.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WritesFollowTheNameToTheNewPrimary(bool byName)
    {
        using var data = new ReadOnlyReplicaServer(log, NodeA);
        data.AddReplicaNode(NodeB, NodeA);
        data.AddAlias(PrimaryName, NodeA);

        var config = data.GetClientConfig();
        config.EndPoints.Clear();
        config.EndPoints.Add(byName ? PrimaryName : NodeA); // only the primary's address, as a managed service hands out
        config.ConfigCheckSeconds = 60; // the default: the periodic role check must not be what rescues us

        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
        var recycled = new ConcurrentQueue<ConnectionFailedEventArgs>();
        conn.ConnectionFailed += (_, e) =>
        {
            if (e.FailureType == ConnectionFailureType.PrimaryDemoted) recycled.Enqueue(e);
        };
        var db = conn.GetDatabase();
        await db.StringSetAsync("k", "before");

        // the failover: B promoted, A demoted in place, and the name moved to B
        data.SetReplicaOf(NodeB, null!);
        data.SetReplicaOf(NodeA, NodeB);
        data.MoveAlias(PrimaryName, NodeB);
        var sinceSwitch = Stopwatch.StartNew();

        TimeSpan? recovered = null;
        while (sinceSwitch.Elapsed < TimeSpan.FromSeconds(6))
        {
            try
            {
                await db.StringSetAsync("k", "after");
                recovered = sinceSwitch.Elapsed;
                break;
            }
            catch (Exception ex) when (ex is RedisServerException or RedisConnectionException)
            {
            }
            await Task.Delay(50);
        }
        log.WriteLine($"recovered: {recovered?.TotalSeconds:0.00}s; {recycled.Count} PrimaryDemoted reports");

        if (byName)
        {
            Assert.NotNull(recovered);
            Assert.True(recovered < TimeSpan.FromSeconds(4), $"took {recovered?.TotalSeconds:0.0}s");
            Assert.NotEmpty(recycled);
            Assert.All(recycled, e => Assert.Equal(PrimaryName, e.EndPoint));
        }
        else
        {
            // an IP address cannot be looked up again: nothing to gain from reconnecting, so nothing is recycled
            Assert.Empty(recycled);
        }
    }
}
