using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Xunit;
using static StackExchange.Redis.Server.RedisServer;

namespace StackExchange.Redis.Tests;

/// <summary>
/// How <see cref="ConnectMode.OnDemand"/> chooses among a shard's servers when not all of them are connected:
/// the first read that could use a replica dials ALL of that shard's replicas in the background, a read never
/// waits for a dial while something connected can serve it, and reads spread over the replicas once they are up.
/// Two replicas per shard, because with one the pinning this guards against cannot happen.
/// </summary>
public class ConnectOnDemandRoutingTests(ITestOutputHelper log)
{
    private const int Attempts = 20;
    private static readonly RedisKey Key = "key";

    private sealed class Shard(InProcessTestServer server, EndPoint primary, EndPoint replicaA, EndPoint replicaB) : System.IDisposable
    {
        public InProcessTestServer Server { get; } = server;
        public EndPoint Primary { get; } = primary;
        public EndPoint ReplicaA { get; } = replicaA;
        public EndPoint ReplicaB { get; } = replicaB;
        public EndPoint[] Replicas => [ReplicaA, ReplicaB];
        public void Dispose() => Server.Dispose();
    }

    private static Shard Create(ITestOutputHelper log)
    {
        var server = new InProcessTestServer(log) { ServerType = ServerType.Cluster };
        GetHost(server.DefaultEndPoint, out var port);
        var a = server.AddReplicaNode(new IPEndPoint(IPAddress.Loopback, port + 1), server.DefaultEndPoint);
        var b = server.AddReplicaNode(new IPEndPoint(IPAddress.Loopback, port + 2), server.DefaultEndPoint);
        return new(server, server.DefaultEndPoint, a, b);
    }

    private static async Task<ConnectionMultiplexer> ConnectAsync(Shard shard, ConnectMode mode)
    {
        // only the primary is configured, so it is the seed whatever order the server lists its nodes in; the
        // replicas are found from the cluster's own view
        var config = shard.Server.GetClientConfig(withPubSub: false, defaultOnly: true);
        config.ConnectMode = mode;
        var conn = await ConnectionMultiplexer.ConnectAsync(config);
        if (mode is ConnectMode.OnDemand)
        {
            // the seed is the primary, and nothing else has been dialled
            Assert.False(conn.Connections.IsDeferred(shard.Primary));
            Assert.True(conn.Connections.IsDeferred(shard.ReplicaA));
            Assert.True(conn.Connections.IsDeferred(shard.ReplicaB));
        }
        return conn;
    }

    private static EndPoint? Route(ConnectionMultiplexer conn, CommandFlags flags, RedisCommand command = RedisCommand.GET)
        => conn.Connections.EndpointForSlotForTest(conn.HashSlot(Key), command, flags);

    private static HashSet<EndPoint> RouteMany(ConnectionMultiplexer conn, CommandFlags flags)
    {
        var seen = new HashSet<EndPoint>();
        for (int i = 0; i < Attempts; i++)
        {
            if (Route(conn, flags) is { } endpoint) seen.Add(endpoint);
        }
        return seen;
    }

    private static Task<bool> BothReplicasUp(ConnectionMultiplexer conn, Shard shard)
        => Poll.UntilAsync(() => conn.Connections.IsConnectedForTest(shard.ReplicaA) && conn.Connections.IsConnectedForTest(shard.ReplicaB));

    [Fact]
    public async Task PreferReplicaUsesThePrimaryWhileEveryReplicaDialsThenSpreadsOverThem()
    {
        using var shard = Create(log);
        await using var conn = await ConnectAsync(shard, ConnectMode.OnDemand);

        // the primary is up and the replicas are not: the read does not wait for a dial
        Assert.Equal(shard.Primary, Route(conn, CommandFlags.PreferReplica));

        // ...and that one read dialled BOTH replicas, not just one; one would be used for every read from then on
        Assert.True(await BothReplicasUp(conn, shard));
        Assert.Equal(new HashSet<EndPoint>(shard.Replicas), RouteMany(conn, CommandFlags.PreferReplica));
    }

    [Fact]
    public async Task DemandReplicaWaitsForAReplicaAndDialsThemAll()
    {
        using var shard = Create(log);
        await using var conn = await ConnectAsync(shard, ConnectMode.OnDemand);

        Assert.Contains(Route(conn, CommandFlags.DemandReplica), shard.Replicas);

        Assert.True(await BothReplicasUp(conn, shard));
        Assert.Equal(new HashSet<EndPoint>(shard.Replicas), RouteMany(conn, CommandFlags.DemandReplica));
    }

    [Fact]
    public async Task PreferAnyUsesWhatIsUpWhileTheReplicasDialThenSpreadsOverAll()
    {
        using var shard = Create(log);
        await using var conn = await ConnectAsync(shard, ConnectMode.OnDemand);

        Assert.Equal(shard.Primary, Route(conn, CommandFlags.PreferAny));

        Assert.True(await BothReplicasUp(conn, shard));
        Assert.Equal(new HashSet<EndPoint> { shard.Primary, shard.ReplicaA, shard.ReplicaB }, RouteMany(conn, CommandFlags.PreferAny));
    }

    [Fact]
    public async Task WritesAndPrimaryReadsDialNoReplica()
    {
        using var shard = Create(log);
        await using var conn = await ConnectAsync(shard, ConnectMode.OnDemand);

        for (int i = 0; i < Attempts; i++)
        {
            Assert.Equal(shard.Primary, Route(conn, CommandFlags.None));
            Assert.Equal(shard.Primary, Route(conn, CommandFlags.PreferReplica, RedisCommand.SET));
        }

        await Task.Delay(100);
        Assert.True(conn.Connections.IsDeferred(shard.ReplicaA));
        Assert.True(conn.Connections.IsDeferred(shard.ReplicaB));
    }

    [Fact]
    public async Task AKeylessReplicaReadDialsOneReplicaNotEvery()
    {
        using var shard = Create(log);
        await using var conn = await ConnectAsync(shard, ConnectMode.OnDemand);

        var first = conn.Connections.EndpointForAnyForTest(RedisCommand.PING, CommandFlags.DemandReplica);
        Assert.Contains(first, shard.Replicas);
        Assert.True(await Poll.UntilAsync(() => conn.Connections.IsConnectedForTest(first!)));

        // with one up, further keyless replica reads use it, and do not dial the rest of the deployment
        for (int i = 0; i < Attempts; i++)
        {
            Assert.Equal(first, conn.Connections.EndpointForAnyForTest(RedisCommand.PING, CommandFlags.PreferReplica));
        }

        await Task.Delay(100);
        var other = first!.Equals(shard.ReplicaA) ? shard.ReplicaB : shard.ReplicaA;
        Assert.True(conn.Connections.IsDeferred(other));
    }

    [Fact]
    public async Task EagerSpreadsOverEveryReplicaAsBefore()
    {
        using var shard = Create(log);
        await using var conn = await ConnectAsync(shard, ConnectMode.Eager);

        Assert.True(await BothReplicasUp(conn, shard));
        Assert.Equal(new HashSet<EndPoint>(shard.Replicas), RouteMany(conn, CommandFlags.PreferReplica));
        Assert.Equal(new HashSet<EndPoint> { shard.Primary, shard.ReplicaA, shard.ReplicaB }, RouteMany(conn, CommandFlags.PreferAny));
    }
}
