using System.Linq;
using System.Net;
using System.Threading.Tasks;
using StackExchange.Redis.Server;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// High integrity follows every command with an <c>ECHO</c>, which sentinel does not support. Connecting through
/// sentinel with <c>highIntegrity=true</c> used to fail every command on the sentinel connection, so the primary
/// was never found (#2992). The sentinel connection now goes without it; the primary keeps it.
/// </summary>
public class SentinelHighIntegrityUnitTests(ITestOutputHelper log)
{
    private const string ServiceName = "mymaster";

    // documentation-range addresses (RFC 5737): a node that is not in-process can never be reached by accident
    private static readonly EndPoint Primary = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 6379);
    private static readonly EndPoint SentinelEndPoint = new IPEndPoint(IPAddress.Parse("192.0.2.10"), 26379);

    [Fact]
    public async Task ServiceNameConnectsAndKeepsHighIntegrityOnThePrimary()
    {
        using var data = new InProcessTestServer(log, Primary);
        using var sentinel = new InProcessSentinelServer(data, ServiceName, Primary, SentinelEndPoint, log);

        var config = CreateConfig(data, sentinel);
        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);

        // the primary was found, and works
        var db = conn.GetDatabase();
        RedisKey key = nameof(ServiceNameConnectsAndKeepsHighIntegrityOnThePrimary);
        await db.StringSetAsync(key, "value");
        Assert.Equal("value", (string?)await db.StringGetAsync(key));

        // ...with high integrity still on for the primary
        var primary = conn.GetServerSnapshot().ToArray().Single(s => s.EndPoint.Equals(Primary));
        Assert.True(primary.GetBridge(ConnectionType.Interactive, create: false)?.IsHighIntegrity);

        // ...and off for the sentinel connection, which cannot send ECHO
        var sentinelConn = conn.sentinelConnection;
        Assert.NotNull(sentinelConn);
        var sentinelServer = sentinelConn.GetServerSnapshot().ToArray().Single(s => s.EndPoint.Equals(SentinelEndPoint));
        Assert.False(sentinelServer.GetBridge(ConnectionType.Interactive, create: false)?.IsHighIntegrity);
    }

    [Fact]
    public async Task SentinelConnectWithHighIntegrityCanQuerySentinel()
    {
        using var data = new InProcessTestServer(log, Primary);
        using var sentinel = new InProcessSentinelServer(data, ServiceName, Primary, SentinelEndPoint, log);

        var config = CreateConfig(data, sentinel);
        config.ServiceName = null;
        await using var conn = await ConnectionMultiplexer.SentinelConnectAsync(config);

        var server = conn.GetServer(SentinelEndPoint);
        var address = await server.SentinelGetMasterAddressByNameAsync(ServiceName);
        Assert.Equal(Primary, address);
    }

    private static ConfigurationOptions CreateConfig(InProcessTestServer data, InProcessSentinelServer sentinel)
    {
        var config = data.GetClientConfig();
        config.EndPoints.Clear();
        config.EndPoints.Add(SentinelEndPoint);
        config.ServiceName = ServiceName;
        config.Tunnel = InProcessSentinelServer.CreateTunnel(data, sentinel);
        config.HighIntegrity = true;
        return config;
    }
}
