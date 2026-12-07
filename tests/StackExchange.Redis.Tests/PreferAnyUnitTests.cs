using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Xunit;
using static StackExchange.Redis.Server.RedisServer;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <see cref="CommandFlags.PreferAny"/> lets a read go to the primary or a replica, so the primary takes part
/// in spreading reads instead of only being the fallback for <see cref="CommandFlags.PreferReplica"/>. See #2974.
/// </summary>
[RunPerProtocol]
public class PreferAnyUnitTests(ITestOutputHelper log)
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

            Assert.Equal(new HashSet<EndPoint> { primary, replica }, Select(conn, key, CommandFlags.PreferAny));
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
                var endpoint = await db.IdentifyEndpointAsync(flags: CommandFlags.PreferAny);
                Assert.NotNull(endpoint);
                seen.Add(endpoint);
            }
            Assert.Equal(new HashSet<EndPoint> { primary, replica }, seen);
        }
    }

    [Theory]
    [InlineData(CommandFlags.PreferAny | CommandFlags.DemandReplica)]
    [InlineData(CommandFlags.PreferAny | CommandFlags.PreferReplica)]
    [InlineData(CommandFlags.PreferAny | CommandFlags.DemandMaster)]
    public async Task CombiningPreferAnyWithOtherPrimaryReplicaOptionsThrows(CommandFlags flags)
    {
        var (server, _, _) = Create(log, ServerType.Standalone);
        using (server)
        {
            await using var conn = await server.ConnectAsync(withPubSub: false);
            var ex = Assert.Throws<ArgumentException>(() => conn.GetServer("key", flags: flags));
            Assert.Equal("flags", ex.ParamName);

            var db = conn.GetDatabase();
            ex = await Assert.ThrowsAsync<ArgumentException>(() => db.StringGetAsync("key", flags));
            Assert.Equal("flags", ex.ParamName);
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
            Assert.Equal(new HashSet<EndPoint> { primary, replica }, Select(conn, "key", CommandFlags.PreferAny));
            Assert.Equal(new HashSet<EndPoint> { otherPrimary, otherReplica }, Select(conn, otherKey, CommandFlags.PreferAny));
        }
    }

    [Fact]
    public async Task WithoutReplicasReadsUseThePrimary()
    {
        using var server = new InProcessTestServer(log);
        await using var conn = await server.ConnectAsync(withPubSub: false);
        Assert.Equal(new HashSet<EndPoint> { server.DefaultEndPoint }, Select(conn, "key", CommandFlags.PreferAny));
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
                Assert.True(await db.StringSetAsync("key", i, flags: CommandFlags.PreferAny));
                Assert.True(db.StringSet("key", i, flags: CommandFlags.PreferAny));
            }
            Assert.Equal(Attempts - 1, (int)await db.StringGetAsync("key", CommandFlags.DemandMaster));
        }
    }

    [Fact]
    public void PrimaryOnlyMessagesDemandThePrimary()
    {
        var message = Message.Create(0, CommandFlags.PreferAny | CommandFlags.FireAndForget, RedisCommand.SET, (RedisKey)"key", (RedisValue)"value");
        Assert.True(message.IsPrimaryOnly());
        Assert.Equal(CommandFlags.DemandMaster | CommandFlags.FireAndForget, message.Flags & (CommandFlags)0x1F);

        var read = Message.Create(0, CommandFlags.PreferAny, RedisCommand.GET, (RedisKey)"key");
        Assert.False(read.IsPrimaryOnly());
        Assert.Equal(CommandFlags.PreferAny, Message.GetPrimaryReplicaFlags(read.Flags));
    }

    [Theory]
    [InlineData(CommandFlags.PreferAny, CommandFlags.PreferAny)]
    [InlineData(CommandFlags.PreferAny | CommandFlags.FireAndForget | CommandFlags.NoRedirect, CommandFlags.PreferAny)]
    [InlineData(CommandFlags.PreferMaster, CommandFlags.PreferMaster)]
    [InlineData(CommandFlags.DemandMaster, CommandFlags.DemandMaster)]
    [InlineData(CommandFlags.PreferReplica, CommandFlags.PreferReplica)]
    [InlineData(CommandFlags.DemandReplica, CommandFlags.DemandReplica)]
    public void GetPrimaryReplicaFlags(CommandFlags flags, CommandFlags expected)
        => Assert.Equal(expected, Message.GetPrimaryReplicaFlags(flags));

    [Theory]
    [InlineData(CommandFlags.PreferAny | CommandFlags.DemandMaster)]
    [InlineData(CommandFlags.PreferAny | CommandFlags.PreferReplica)]
    [InlineData(CommandFlags.PreferAny | CommandFlags.DemandReplica)]
    public void CombiningPreferAnyWithOtherPrimaryReplicaOptionsThrowsAtMessageCreation(CommandFlags flags)
    {
        var ex = Assert.Throws<ArgumentException>(() => Message.Create(0, flags, RedisCommand.GET, (RedisKey)"key"));
        Assert.Equal("flags", ex.ParamName);
        ex = Assert.Throws<ArgumentException>(() => Message.GetPrimaryReplicaFlags(flags));
        Assert.Equal("flags", ex.ParamName);
    }

    [Theory]
    [InlineData(CommandFlags.DemandMaster)]
    [InlineData(CommandFlags.PreferReplica)]
    [InlineData(CommandFlags.PreferMaster)]
    public void SetPrimaryReplicaFlagsReplacesPreferAny(CommandFlags replacement)
    {
        var flags = Message.SetPrimaryReplicaFlags(CommandFlags.PreferAny | CommandFlags.FireAndForget, replacement);
        Assert.Equal(replacement | CommandFlags.FireAndForget, flags);
    }
}
