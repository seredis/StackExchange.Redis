using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using StackExchange.Redis.Availability;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <see cref="ConnectMode.OnDemand"/>: one server dialled while connecting, the rest when a command needs them,
/// and a server nobody has needed yet is never reported as a failure.
/// </summary>
public class ConnectOnDemandTests(ITestOutputHelper output) : TestBase(output)
{
    [Theory]
    [InlineData("connectMode=onDemand", ConnectMode.OnDemand)]
    [InlineData("connectMode=OnDemand", ConnectMode.OnDemand)]
    [InlineData("connectMode=eager", ConnectMode.Eager)]
    [InlineData("", ConnectMode.Eager)]
    public void ParsesFromConfigurationString(string option, ConnectMode expected)
    {
        var config = ConfigurationOptions.Parse("localhost:6379" + (option.Length == 0 ? "" : "," + option));
        Assert.Equal(expected, config.ConnectMode);

        // only the non-default is written back, and it round-trips
        var text = config.ToString();
        Assert.Equal(expected is ConnectMode.OnDemand, text.Contains("connectMode=onDemand"));
        Assert.Equal(expected, ConfigurationOptions.Parse(text).ConnectMode);
        Assert.Equal(expected, config.Clone().ConnectMode);
    }

    [Theory]
    [InlineData("lazy")]
    [InlineData("2")]
    public void RejectsUnknownValues(string value)
        => Assert.Throws<ArgumentOutOfRangeException>(() => ConfigurationOptions.Parse("localhost:6379,connectMode=" + value));

    [Fact]
    public async Task ConnectDialsOneServerAndDoesNotWaitForTheRest()
    {
        Skip.IfNoCluster();

        var watch = Stopwatch.StartNew();
        await using var conn = Create(
            configuration: TestConfig.Current.ClusterServersAndPorts + ",connectTimeout=5000",
            connectMode: ConnectMode.OnDemand,
            log: Writer);
        watch.Stop();
        Log($"connected in {watch.ElapsedMilliseconds}ms");

        // the old failure: the wait spent the whole ConnectTimeout on undialled nodes, then marked them as not responding
        Assert.True(watch.ElapsedMilliseconds < 4000, $"connect took {watch.ElapsedMilliseconds}ms; undialled servers should not be waited on");
        Assert.True(conn.IsConnected);

        var servers = conn.GetServers();
        Assert.Equal(6, servers.Length);
        Assert.Equal(1, servers.Count(s => s.IsConnected));

        // an undialled node still has the cluster's description of it, not the defaults
        Assert.All(servers, s => Assert.Equal(ServerType.Cluster, s.ServerType));
        Assert.Equal(3, servers.Count(s => s.IsReplica));
    }

    [Fact]
    public async Task HashTaggedTrafficOnlyDialsThatSlotsServers()
    {
        Skip.IfNoCluster();

        await using var conn = Create(
            configuration: TestConfig.Current.ClusterServersAndPorts,
            connectMode: ConnectMode.OnDemand,
            log: Writer);
        var db = conn.GetDatabase();
        var tenant = "{" + Me() + "}";

        for (int i = 0; i < 20; i++)
        {
            await db.StringSetAsync($"{tenant}:k{i}", i);
            Assert.Equal(i, (int)await db.StringGetAsync($"{tenant}:k{i}"));
        }

        // the server we connected through, plus at most the slot's own primary
        var core = ((ConnectionMultiplexer)conn).Connections;
        Log($"interactive connections: {core.ConnectedEndpointCountForTest}");
        Assert.InRange(core.ConnectedEndpointCountForTest, 1, 2);
        Assert.True(conn.GetServer(ClusterOwner(conn, conn.GetHashSlot($"{tenant}:k0"))).IsConnected, "the slot's primary should have been dialled");
    }

    [Fact]
    public async Task ConfigurationChannelSubscribesOnOneServerOnly()
    {
        Skip.IfNoCluster();

        await using var conn = Create(
            configuration: TestConfig.Current.ClusterServersAndPorts,
            connectMode: ConnectMode.OnDemand,
            protocol: RedisProtocol.Resp2,
            log: Writer);
        Assert.NotNull(((ConnectionMultiplexer)conn).ConfigurationChangedChannel);

        // the channel is not sharded, so one subscriber hears it wherever it is
        var core = ((ConnectionMultiplexer)conn).Connections;
        var subscribed = conn.GetEndPoints().Count(core.IsSubscriptionConnected);
        Assert.Equal(1, subscribed);
    }

    [Fact]
    public async Task AnUnreachableFirstEndpointFallsThroughToTheNext()
    {
        Skip.IfNoCluster();

        await using var conn = Create(
            configuration: "127.0.0.1:1," + TestConfig.Current.ClusterServersAndPorts + ",connectTimeout=3000",
            connectMode: ConnectMode.OnDemand,
            shared: false,
            log: Writer);
        Assert.True(conn.IsConnected);
        await conn.GetDatabase().PingAsync();
    }

    [Fact]
    public async Task UndialledServersDoNotMakeAHealthCheckUnhealthy()
    {
        Skip.IfNoCluster();

        await using var conn = Create(
            configuration: TestConfig.Current.ClusterServersAndPorts,
            connectMode: ConnectMode.OnDemand,
            log: Writer);
        HealthCheck check = new HealthCheck.Builder { Probe = HealthCheckProbe.Ping };

        var undialled = conn.GetServers().First(s => !s.IsConnected);
        Assert.Equal(HealthCheckResult.Inconclusive, await check.CheckHealthAsync(undialled));

        // ...and the check did not dial it
        Assert.False(undialled.IsConnected);

        // the member as a whole: the dialled server is healthy, and the others count neither way
        Assert.Equal(HealthCheckResult.Healthy, await check.CheckHealthAsync(conn));
    }

    private static System.Net.EndPoint ClusterOwner(IConnectionMultiplexer conn, int slot)
        => conn.GetServers().First(s => s.IsConnected).ClusterConfiguration!.GetBySlot(slot)!.EndPoint!;
}
