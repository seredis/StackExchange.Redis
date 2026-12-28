using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// Leased connections across a maintenance handoff. A lease never asks for maintenance notifications, so it is the
/// multiplexer's own connection that hears the <c>MOVING</c>; what it does to the lease pool is what is checked here.
/// </summary>
public class LeaseHandoffTests(ITestOutputHelper log)
{
    private static readonly IPEndPoint Successor = new(IPAddress.Parse("127.0.0.9"), 6380);

    private async Task<(InProcessTestServer Server, ConnectionMultiplexer Connection)> ConnectAsync()
    {
        var server = new InProcessTestServer(log);
        var config = server.GetClientConfig(defaultOnly: true);
        config.Protocol = RedisProtocol.Resp3;
        config.MaintenanceNotifications = MaintenanceNotificationMode.Enabled;
        return (server, await ConnectionMultiplexer.ConnectAsync(config));
    }

    private static RespConnectionManager.LeasePool Pool(ConnectionMultiplexer conn)
        => conn.Connections.LeasePoolIfCreated(conn.GetEndPoints().Single()) ?? throw new InvalidOperationException("No lease pool");

    private static ServerEndPoint ServerOf(ConnectionMultiplexer conn, InProcessTestServer server)
        => ((IInternalConnectionMultiplexer)conn).GetServerEndPoint(server.DefaultEndPoint);

    private static Task<long> IdOf(RespConnectionLease lease)
        => lease.Server.Raw.SendAsync<long>($"{RedisCommand.CLIENT}{(RedisValue)"ID"}").AsTask();

    [Fact]
    public async Task APooledLeaseIsClosedByAHandoff()
    {
        var (server, conn) = await ConnectAsync();
        using (server)
        await using (conn)
        {
            var endpoint = conn.GetEndPoints().Single();
            long before;
            await using (var lease = await conn.LeaseConnectionAsync(endpoint))
            {
                before = await IdOf(lease);
            }

            Assert.Equal(1, Pool(conn).Idle);

            server.SendMoving(null!, timeSeconds: 2, newEndpoint: Successor, sequenceId: 0);
            Assert.True(await Poll.UntilAsync(() => Pool(conn).Idle == 0, timeoutMilliseconds: 5_000), "the pooled lease should be closed as the handoff begins");

            // the next lease dials, rather than being handed the connection to the old server
            await using var again = await conn.LeaseConnectionAsync(endpoint);
            Assert.NotEqual(before, await IdOf(again));
        }
    }

    [Fact]
    public async Task ALeaseInUseIsLeftAloneByAHandoffAndClosedWhenReleased()
    {
        var (server, conn) = await ConnectAsync();
        using (server)
        await using (conn)
        {
            var endpoint = conn.GetEndPoints().Single();
            var lease = await conn.LeaseConnectionAsync(endpoint);
            var id = await IdOf(lease);

            server.SendMoving(null!, timeSeconds: 2, newEndpoint: Successor, sequenceId: 0);
            var modelled = ServerOf(conn, server);
            Assert.True(await Poll.UntilAsync(() => modelled.HandoffRecycles > 0, timeoutMilliseconds: 15_000), "the handoff should have recycled the shared connection");

            // nothing closed it under the caller: the in-process server leaves sockets open unless told to
            Assert.Equal(id, await IdOf(lease));

            await lease.DisposeAsync();
            Assert.Equal(0, Pool(conn).Idle); // dialled before the handoff: closed on release, not pooled

            await using var again = await conn.LeaseConnectionAsync(endpoint);
            Assert.NotEqual(id, await IdOf(again));
            await again.DisposeAsync();
            Assert.Equal(1, Pool(conn).Idle); // and one dialled since is pooled as usual
        }
    }

    [Fact]
    public async Task ADemotionClosesPooledLeasesToo()
    {
        var (server, conn) = await ConnectAsync();
        using (server)
        await using (conn)
        {
            var endpoint = conn.GetEndPoints().Single();
            await (await conn.LeaseConnectionAsync(endpoint)).DisposeAsync();
            Assert.Equal(1, Pool(conn).Idle);

            conn.Connections.RecycleConnections(endpoint, ConnectionFailureType.PrimaryDemoted, "test");
            Assert.Equal(0, Pool(conn).Idle);
        }
    }
}
