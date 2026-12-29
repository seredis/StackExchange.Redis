using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using StackExchange.Redis.Availability;
using Xunit;

namespace StackExchange.Redis.Tests.MultiGroupTests;

/// <summary>Leased connections (SER104) through a multi-group connection: from the active member, and retired on a switch.</summary>
public class GroupLeaseTests(ITestOutputHelper log)
{
    private static readonly EndPoint Germany = new DnsEndPoint("germany", 6379);
    private static readonly EndPoint Canada = new DnsEndPoint("canada", 6379);

    private static RespConnectionManager.LeasePool? PoolOf(ConnectionGroupMember member)
        => member.MultiplexerOrNull is { } muxer ? muxer.Connections.LeasePoolIfCreated(muxer.GetEndPoints().Single()) : null;

    private static Task<long> IdOf(RespConnectionLease lease)
        => lease.Server.Raw.SendAsync<long>($"{RedisCommand.CLIENT}{(RedisValue)"ID"}").AsTask();

    private static async Task SwitchToAsync(IConnectionMultiplexer conn, ConnectionGroupMember[] members, int index)
    {
        for (var i = 0; i < members.Length; i++) members[i].Weight = i == index ? 9 : 1;
        var typed = (MultiGroupMultiplexer)conn;
        var expected = members[index].Multiplexer.GetEndPoints().Single();
        Assert.True(
            await Poll.UntilAsync(
                () =>
                {
                    typed.SelectPreferredGroup();
                    return Equals(((IConnectionGroup)conn).ActiveMember?.Multiplexer.GetEndPoints().Single(), expected);
                },
                timeoutMilliseconds: 10_000),
            $"the group should have moved to {expected}");
    }

    [Fact]
    public async Task EveryWayOfLeasingComesFromTheActiveMember()
    {
        using var germany = new InProcessTestServer(log, endpoint: Germany);
        using var canada = new InProcessTestServer(log, endpoint: Canada);
        ConnectionGroupMember[] members = [new(germany.GetClientConfig()) { Weight = 9 }, new(canada.GetClientConfig()) { Weight = 1 }];
        await using var conn = await ConnectionMultiplexer.ConnectGroupAsync(members);
        await GroupWait.AssertConnectedAsync(conn);
        await SwitchToAsync(conn, members, 0);

        await using (var byKey = await conn.LeaseConnectionAsync(RedisKey.Null))
        {
            Assert.Equal(Germany, byKey.EndPoint);
        }

        await using (var byEndpoint = await conn.LeaseConnectionAsync(Germany))
        {
            Assert.Equal(Germany, byEndpoint.EndPoint);
        }

        await using (var byContext = await conn.GetDatabaseContext().LeaseConnectionAsync("k"))
        {
            Assert.Equal(Germany, byContext.EndPoint);
            Assert.Equal(1, await byContext.Database.Raw.SendAsync<long>($"{RedisCommand.INCR}{(RedisKey)"k"}"));
        }

        await using (var retrying = await conn.GetDatabaseContext().WithRetry().LeaseConnectionAsync("k"))
        {
            Assert.Equal(Germany, retrying.EndPoint);
        }

        // all four reused the one pooled connection, on the active member, and none went near the other
        Assert.Equal(1, PoolOf(members[0])?.Idle);
        Assert.Null(PoolOf(members[1]));

        // a server that is not the active member's is refused by name, as for any multiplexer
        await Assert.ThrowsAsync<ArgumentException>(async () => await conn.LeaseConnectionAsync(Canada));
    }

    [Fact]
    public async Task ASwitchRetiresTheOldMembersLeases()
    {
        using var germany = new InProcessTestServer(log, endpoint: Germany);
        using var canada = new InProcessTestServer(log, endpoint: Canada);
        ConnectionGroupMember[] members = [new(germany.GetClientConfig()) { Weight = 9 }, new(canada.GetClientConfig()) { Weight = 1 }];
        await using var conn = await ConnectionMultiplexer.ConnectGroupAsync(members);
        await GroupWait.AssertConnectedAsync(conn);
        await SwitchToAsync(conn, members, 0);

        var held = await conn.LeaseConnectionAsync(RedisKey.Null);
        await (await conn.LeaseConnectionAsync(RedisKey.Null)).DisposeAsync();
        var heldId = await IdOf(held);
        Assert.Equal(1, PoolOf(members[0])?.Idle);

        await SwitchToAsync(conn, members, 1);
        Assert.Equal(0, PoolOf(members[0])?.Idle); // pooled: closed at the switch

        // in use: left alone, on the member it was taken from
        Assert.Equal(Germany, held.EndPoint);
        Assert.Equal(heldId, await IdOf(held));
        await held.DisposeAsync();
        Assert.Equal(0, PoolOf(members[0])?.Idle); // and closed on release, not pooled

        await using var next = await conn.LeaseConnectionAsync(RedisKey.Null);
        Assert.Equal(Canada, next.EndPoint);
    }

    [Fact]
    public async Task ABlockingPopThroughAGroupWaitsForAPush()
    {
        // a real server, because the in-process one has no blocking commands; two members over the same one is
        // enough, since what is tested is that the pop finds a lease at all
        var primary = TestConfig.Current.PrimaryServerAndPort;
        ConnectionGroupMember[] members = [new(ConfigurationOptions.Parse(primary), "first") { Weight = 9 }, new(ConfigurationOptions.Parse(primary), "second")];
        await using var conn = await ConnectionMultiplexer.ConnectGroupAsync(members);
        Assert.SkipUnless(conn.IsConnected, $"{primary} is not available");
        await GroupWait.AssertConnectedAsync(conn);

        var db = conn.GetDatabaseContext();
        RedisKey key = $"{nameof(GroupLeaseTests)}:{Guid.NewGuid():N}";
        var pop = db.Lists.BlockingLeftPopAsync([key], TimeSpan.FromSeconds(10)).AsTask();
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(pop.IsCompleted);

        await db.Lists.RightPushAsync(key, "hello");
        var result = await pop;
        Assert.Equal("hello", Assert.Single(result.Values));
        await db.Keys.DeleteAsync(key);
    }
}
