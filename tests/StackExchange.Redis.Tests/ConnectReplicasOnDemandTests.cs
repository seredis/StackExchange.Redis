using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using StackExchange.Redis.Availability;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <see cref="ConnectMode.ReplicasOnDemand"/>: every primary dialled while connecting, a shard's replicas when a
/// read first wants one, with the primary serving <see cref="CommandFlags.PreferReplica"/> reads meanwhile.
/// </summary>
public class ConnectReplicasOnDemandTests(ITestOutputHelper output) : TestBase(output)
{
    [Theory]
    [InlineData("connectMode=replicasOnDemand")]
    [InlineData("connectMode=ReplicasOnDemand")]
    public void ParsesFromConfigurationString(string option)
    {
        var config = ConfigurationOptions.Parse("localhost:6379," + option);
        Assert.Equal(ConnectMode.ReplicasOnDemand, config.ConnectMode);

        var text = config.ToString();
        Assert.Contains("connectMode=replicasOnDemand", text);
        Assert.Equal(ConnectMode.ReplicasOnDemand, ConfigurationOptions.Parse(text).ConnectMode);
        Assert.Equal(ConnectMode.ReplicasOnDemand, config.Clone().ConnectMode);
    }

    [Fact]
    public async Task ConnectDialsEveryPrimaryAndNoReplica()
    {
        Skip.IfNoCluster();

        var watch = Stopwatch.StartNew();
        await using var conn = Create(
            configuration: TestConfig.Current.ClusterServersAndPorts + ",connectTimeout=5000",
            connectMode: ConnectMode.ReplicasOnDemand,
            shared: false,
            log: Writer);
        watch.Stop();
        Log($"connected in {watch.ElapsedMilliseconds}ms");
        Assert.True(watch.ElapsedMilliseconds < 4000, $"connect took {watch.ElapsedMilliseconds}ms; undialled replicas should not be waited on");

        var servers = conn.GetServers();
        Assert.Equal(6, servers.Length);
        foreach (var server in servers) Log($"{server.EndPoint}: replica={server.IsReplica} connected={server.IsConnected}");

        Assert.All(servers.Where(s => !s.IsReplica), s => Assert.True(s.IsConnected, $"{s.EndPoint} is a primary and should be connected"));
        Assert.All(servers.Where(s => s.IsReplica), s => Assert.False(s.IsConnected, $"{s.EndPoint} is a replica and should not be dialled yet"));
    }

    [Fact]
    public async Task APreferReplicaReadUsesThePrimaryWhileThatShardsReplicasDial()
    {
        Skip.IfNoCluster();

        await using var conn = Create(
            configuration: TestConfig.Current.ClusterServersAndPorts,
            connectMode: ConnectMode.ReplicasOnDemand,
            shared: false,
            log: Writer);
        var db = conn.GetDatabase();
        RedisKey key = Me();
        await db.StringSetAsync(key, "value");

        var primary = ClusterNode(conn, key);
        var replicas = primary.Children.Select(c => c.EndPoint!).ToArray();
        Assert.NotEmpty(replicas);
        Assert.All(replicas, r => Assert.False(conn.GetServer(r).IsConnected));

        // the first read is not made to wait for a dial
        Assert.Equal("value", await db.StringGetAsync(key, CommandFlags.PreferReplica));

        // ...but it started one, for this shard's replicas and no others
        await UntilAsync(() => replicas.All(r => conn.GetServer(r).IsConnected));
        var otherReplicas = conn.GetServers().Where(s => s.IsReplica && !replicas.Contains(s.EndPoint)).ToArray();
        Assert.All(otherReplicas, s => Assert.False(s.IsConnected, $"{s.EndPoint} serves another shard and should not be dialled"));

        // and once they are up, the preference is honoured
        Assert.Contains(await db.IdentifyEndpointAsync(key, CommandFlags.PreferReplica), replicas);
    }

    [Fact]
    public async Task ADemandReplicaReadWaitsForAReplica()
    {
        Skip.IfNoCluster();

        await using var conn = Create(
            configuration: TestConfig.Current.ClusterServersAndPorts,
            connectMode: ConnectMode.ReplicasOnDemand,
            shared: false,
            log: Writer);
        var db = conn.GetDatabase();
        RedisKey key = Me();
        await db.StringSetAsync(key, "value");
        var replicas = ClusterNode(conn, key).Children.Select(c => c.EndPoint!).ToArray();

        // replication is asynchronous, so the replica may not have the value yet; what matters is where it ran
        await db.StringGetAsync(key, CommandFlags.DemandReplica);
        Assert.Contains(replicas, r => conn.GetServer(r).IsConnected);
    }

    [Fact]
    public async Task UndialledReplicasDoNotMakeAHealthCheckUnhealthy()
    {
        Skip.IfNoCluster();

        await using var conn = Create(
            configuration: TestConfig.Current.ClusterServersAndPorts,
            connectMode: ConnectMode.ReplicasOnDemand,
            shared: false,
            log: Writer);
        HealthCheck check = new HealthCheck.Builder { Probe = HealthCheckProbe.Ping };

        var replica = conn.GetServers().First(s => s.IsReplica);
        Assert.False(replica.IsConnected);
        Assert.Equal(HealthCheckResult.Inconclusive, await check.CheckHealthAsync(replica));
        Assert.False(replica.IsConnected);
        Assert.Equal(HealthCheckResult.Healthy, await check.CheckHealthAsync(conn));
    }

    private static ClusterNode ClusterNode(IConnectionMultiplexer conn, RedisKey key)
        => conn.GetServers().First(s => s.IsConnected).ClusterConfiguration!.GetBySlot(key)!;

    private static async Task UntilAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.ElapsedMilliseconds < 5000, "timed out waiting for the condition");
            await Task.Delay(20);
        }
    }
}
