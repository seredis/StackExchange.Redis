using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Xunit;
using static StackExchange.Redis.Server.RedisServer;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <see cref="CommandFlags.PreferAnyServer"/> lets a read go to the primary or a replica, so the primary takes part
/// in spreading reads instead of only being the fallback for <see cref="CommandFlags.PreferReplica"/>. See #2974.
/// </summary>
[RunPerProtocol]
public class PreferAnyServerUnitTests(ITestOutputHelper log)
{
    private const int Attempts = 20;

    private static (InProcessTestServer Server, EndPoint Primary, EndPoint Replica) Create(ITestOutputHelper log, ServerType serverType)
    {
        var server = new InProcessTestServer(log) { ServerType = serverType };
        GetHost(server.DefaultEndPoint, out var port);
        var replica = server.AddReplicaNode(new IPEndPoint(IPAddress.Loopback, port + 1), server.DefaultEndPoint);
        return (server, server.DefaultEndPoint, replica);
    }

    // which server would be picked, without sending anything: the in-process server's replicas do not serve keyed reads
    // (they answer -MOVED), so keyed routing is checked at selection, and keyless (PING) routing end-to-end below
    private static HashSet<EndPoint> Select(IConnectionMultiplexer conn, RedisKey key, CommandFlags flags)
    {
        var seen = new HashSet<EndPoint>();
        for (int i = 0; i < Attempts; i++)
        {
            seen.Add(conn.GetServer(key, flags: flags).EndPoint);
        }
        return seen;
    }

    [Theory]
    [InlineData(ServerType.Standalone, "key")]
    [InlineData(ServerType.Standalone, null)] // keyless
    [InlineData(ServerType.Cluster, "key")]
    public async Task ReadsAreSpreadOverPrimaryAndReplica(ServerType serverType, string? key)
    {
        var (server, primary, replica) = Create(log, serverType);
        using (server)
        {
            await using var conn = await server.ConnectAsync(withPubSub: false);
            Assert.True(conn.GetServer(replica).IsReplica);

            Assert.Equal(new HashSet<EndPoint> { primary, replica }, Select(conn, key, CommandFlags.PreferAnyServer));
        }
    }

    [Fact]
    public async Task KeylessCommandsAreSentToPrimaryAndReplica()
    {
        var (server, primary, replica) = Create(log, ServerType.Standalone);
        using (server)
        {
            await using var conn = await server.ConnectAsync(withPubSub: false);
            var db = conn.GetDatabase();
            var seen = new HashSet<EndPoint>();
            for (int i = 0; i < Attempts; i++)
            {
                // PING; the endpoint comes back from the connection that actually answered
                var endpoint = await db.IdentifyEndpointAsync(flags: CommandFlags.PreferAnyServer);
                Assert.NotNull(endpoint);
                seen.Add(endpoint);
            }
            Assert.Equal(new HashSet<EndPoint> { primary, replica }, seen);
        }
    }

    [Theory]
    [InlineData(CommandFlags.PreferAnyServer | CommandFlags.DemandReplica, false, true)]
    [InlineData(CommandFlags.PreferAnyServer | CommandFlags.PreferReplica, false, true)]
    [InlineData(CommandFlags.PreferAnyServer | CommandFlags.DemandMaster, true, false)]
    public async Task OtherPrimaryReplicaOptionsTakePrecedence(CommandFlags flags, bool expectPrimary, bool expectReplica)
    {
        var (server, primary, replica) = Create(log, ServerType.Standalone);
        using (server)
        {
            await using var conn = await server.ConnectAsync(withPubSub: false);
            var seen = Select(conn, "key", flags);
            Assert.Equal(expectPrimary, seen.Contains(primary));
            Assert.Equal(expectReplica, seen.Contains(replica));
        }
    }

    [Fact]
    public async Task ClusterReadsStayWithinTheShardThatOwnsTheKey()
    {
        var (server, primary, replica) = Create(log, ServerType.Cluster);
        using (server)
        {
            GetHost(server.DefaultEndPoint, out var port);
            var otherPrimary = server.AddEmptyNode(new IPEndPoint(IPAddress.Loopback, port + 2));
            var otherReplica = server.AddReplicaNode(new IPEndPoint(IPAddress.Loopback, port + 3), otherPrimary);
            RedisKey otherKey = "other";
            server.Migrate(otherKey, otherPrimary);

            await using var conn = await server.ConnectAsync(withPubSub: false);
            Assert.Equal(new HashSet<EndPoint> { primary, replica }, Select(conn, "key", CommandFlags.PreferAnyServer));
            Assert.Equal(new HashSet<EndPoint> { otherPrimary, otherReplica }, Select(conn, otherKey, CommandFlags.PreferAnyServer));
        }
    }

    [Fact]
    public async Task WithoutReplicasReadsUseThePrimary()
    {
        using var server = new InProcessTestServer(log);
        await using var conn = await server.ConnectAsync(withPubSub: false);
        Assert.Equal(new HashSet<EndPoint> { server.DefaultEndPoint }, Select(conn, "key", CommandFlags.PreferAnyServer));
    }

    [Theory]
    [InlineData(ServerType.Standalone)]
    [InlineData(ServerType.Cluster)]
    public async Task PrimaryOnlyCommandsRunOnThePrimary(ServerType serverType)
    {
        var (server, _, _) = Create(log, serverType);
        using (server)
        {
            await using var conn = await server.ConnectAsync(withPubSub: false);
            var db = conn.GetDatabase();
            for (int i = 0; i < Attempts; i++)
            {
                Assert.True(await db.StringSetAsync("key", i, flags: CommandFlags.PreferAnyServer));
                Assert.True(db.StringSet("key", i, flags: CommandFlags.PreferAnyServer));
            }
            Assert.Equal(Attempts - 1, (int)await db.StringGetAsync("key", CommandFlags.DemandMaster));
        }
    }

    [Fact]
    public void PrimaryOnlyMessagesDemandThePrimary()
    {
        var message = Message.Create(0, CommandFlags.PreferAnyServer | CommandFlags.FireAndForget, RedisCommand.SET, (RedisKey)"key", (RedisValue)"value");
        Assert.True(message.IsPrimaryOnly());
        Assert.Equal(CommandFlags.DemandMaster | CommandFlags.FireAndForget, message.Flags & (CommandFlags)0x1F);

        var read = Message.Create(0, CommandFlags.PreferAnyServer, RedisCommand.GET, (RedisKey)"key");
        Assert.False(read.IsPrimaryOnly());
        Assert.Equal(CommandFlags.PreferAnyServer, Message.GetPrimaryReplicaFlags(read.Flags));
    }

    [Theory]
    [InlineData(CommandFlags.PreferAnyServer, CommandFlags.PreferAnyServer)]
    [InlineData(CommandFlags.PreferAnyServer | CommandFlags.FireAndForget | CommandFlags.NoRedirect, CommandFlags.PreferAnyServer)]
    [InlineData(CommandFlags.PreferAnyServer | CommandFlags.DemandMaster, CommandFlags.DemandMaster)]
    [InlineData(CommandFlags.PreferAnyServer | CommandFlags.PreferReplica, CommandFlags.PreferReplica)]
    [InlineData(CommandFlags.PreferAnyServer | CommandFlags.DemandReplica, CommandFlags.DemandReplica)]
    [InlineData(CommandFlags.PreferMaster, CommandFlags.PreferMaster)]
    [InlineData(CommandFlags.DemandMaster, CommandFlags.DemandMaster)]
    [InlineData(CommandFlags.PreferReplica, CommandFlags.PreferReplica)]
    [InlineData(CommandFlags.DemandReplica, CommandFlags.DemandReplica)]
    public void GetPrimaryReplicaFlags(CommandFlags flags, CommandFlags expected)
        => Assert.Equal(expected, Message.GetPrimaryReplicaFlags(flags));

    [Theory]
    [InlineData(CommandFlags.DemandMaster)]
    [InlineData(CommandFlags.PreferReplica)]
    [InlineData(CommandFlags.PreferMaster)]
    public void SetPrimaryReplicaFlagsReplacesPreferAnyServer(CommandFlags replacement)
    {
        var flags = Message.SetPrimaryReplicaFlags(CommandFlags.PreferAnyServer | CommandFlags.FireAndForget, replacement);
        Assert.Equal(replacement | CommandFlags.FireAndForget, flags);
    }
}
