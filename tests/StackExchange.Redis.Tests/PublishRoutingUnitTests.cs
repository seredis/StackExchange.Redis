using System;
using System.Diagnostics;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis.Server;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// A publish to a subscribed channel goes to the server the channel is subscribed on - but not when that server no longer
/// satisfies the caller's primary/replica demand (#3357), or is now a replica and the caller prefers a primary (#3358), as after a
/// role change, since the subscription itself stays put.
/// </summary>
[RunPerProtocol]
public class PublishRoutingUnitTests(ITestOutputHelper log)
{
    private sealed class RecordingServer : InProcessTestServer
    {
        public EndPoint Replica { get; }
        private object? _lastPublishNode;

        public RecordingServer(ITestOutputHelper log) : base(log)
        {
            Replica = AddEmptyNode();
            SetReplicaOf(Replica, DefaultEndPoint);
        }

        protected override TypedRedisValue Publish(RedisClient client, in RedisRequest request)
        {
            Volatile.Write(ref _lastPublishNode, client.Node);
            return base.Publish(client, request);
        }

        public bool LastPublishWasOn(EndPoint endpoint)
            => TryGetNode(endpoint, out var node) && ReferenceEquals(Volatile.Read(ref _lastPublishNode), node);

        // the replica is promoted, and the old primary follows it; nothing is announced and no connection drops
        public void SwapRoles()
        {
            SetReplicaOf(Replica, null!);
            SetReplicaOf(DefaultEndPoint, Replica);
        }
    }

    private static async Task<ConnectionMultiplexer> ConnectAndSubscribeAsync(RecordingServer server, RedisChannel channel, CommandFlags subscribeFlags)
    {
        var conn = await server.ConnectAsync();
        Assert.False(conn.GetServer(server.DefaultEndPoint).IsReplica);
        Assert.True(conn.GetServer(server.Replica).IsReplica);

        await conn.GetSubscriber().SubscribeAsync(channel, static (_, _) => { }, subscribeFlags);
        Assert.Equal(server.DefaultEndPoint, conn.GetSubscriber().SubscribedEndpoint(channel));
        return conn;
    }

    private static async Task SwapRolesAndWaitForClientAsync(RecordingServer server, ConnectionMultiplexer conn)
    {
        server.SwapRoles();

        // ConfigureAsync is a no-op (returning false) while another reconfigure is in flight, so keep asking
        var timer = Stopwatch.StartNew();
        while (!(conn.GetServer(server.DefaultEndPoint).IsReplica && !conn.GetServer(server.Replica).IsReplica))
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(10)) Assert.Fail("the client did not see the role change");
            await conn.ConfigureAsync();
            await Task.Delay(50);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DemandMasterPublishFollowsTheNewPrimary(bool viaDatabase)
    {
        using var server = new RecordingServer(log);
        var channel = RedisChannel.Literal(nameof(DemandMasterPublishFollowsTheNewPrimary));
        await using var conn = await ConnectAndSubscribeAsync(server, channel, CommandFlags.DemandMaster);

        await SwapRolesAndWaitForClientAsync(server, conn);

        // the subscription stays where it was made...
        Assert.Equal(server.DefaultEndPoint, conn.GetSubscriber().SubscribedEndpoint(channel));

        // ...but a publish that demands a primary goes to the primary, rather than failing on the now-replica
        if (viaDatabase)
        {
            await conn.GetDatabase().PublishAsync(channel, "async", CommandFlags.DemandMaster);
            Assert.True(server.LastPublishWasOn(server.Replica));
            conn.GetDatabase().Publish(channel, "sync", CommandFlags.DemandMaster);
        }
        else
        {
            await conn.GetSubscriber().PublishAsync(channel, "async", CommandFlags.DemandMaster);
            Assert.True(server.LastPublishWasOn(server.Replica));
            conn.GetSubscriber().Publish(channel, "sync", CommandFlags.DemandMaster);
        }
        Assert.True(server.LastPublishWasOn(server.Replica));
    }

    [Fact]
    public async Task DemandReplicaPublishDoesNotUseAPrimarySubscription()
    {
        using var server = new RecordingServer(log);
        var channel = RedisChannel.Literal(nameof(DemandReplicaPublishDoesNotUseAPrimarySubscription));
        await using var conn = await ConnectAndSubscribeAsync(server, channel, CommandFlags.DemandMaster);

        await conn.GetSubscriber().PublishAsync(channel, "replica", CommandFlags.DemandReplica);
        Assert.True(server.LastPublishWasOn(server.Replica));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DefaultPublishFollowsTheNewPrimary(bool viaDatabase)
    {
        using var server = new RecordingServer(log);
        var channel = RedisChannel.Literal(nameof(DefaultPublishFollowsTheNewPrimary));
        // DemandMaster only pins where the subscription starts; the publishes below use the default flags
        await using var conn = await ConnectAndSubscribeAsync(server, channel, CommandFlags.DemandMaster);

        await SwapRolesAndWaitForClientAsync(server, conn);
        Assert.Equal(server.DefaultEndPoint, conn.GetSubscriber().SubscribedEndpoint(channel));

        // A publish on the now-replica would reach only that replica's subscribers (#3358): with the default
        // flags it goes to the primary, which reaches every subscriber.
        if (viaDatabase)
        {
            await conn.GetDatabase().PublishAsync(channel, "async");
            Assert.True(server.LastPublishWasOn(server.Replica));
            conn.GetDatabase().Publish(channel, "sync");
        }
        else
        {
            await conn.GetSubscriber().PublishAsync(channel, "async");
            Assert.True(server.LastPublishWasOn(server.Replica));
            conn.GetSubscriber().Publish(channel, "sync");
        }
        Assert.True(server.LastPublishWasOn(server.Replica));
    }

    [Fact]
    public async Task DefaultPublishUsesTheSubscribedServerWhileItIsPrimary()
    {
        using var server = new RecordingServer(log);
        var channel = RedisChannel.Literal(nameof(DefaultPublishUsesTheSubscribedServerWhileItIsPrimary));
        await using var conn = await ConnectAndSubscribeAsync(server, channel, CommandFlags.DemandMaster);

        await conn.GetSubscriber().PublishAsync(channel, "default");
        Assert.True(server.LastPublishWasOn(server.DefaultEndPoint));
    }

    [Theory]
    [InlineData(false, CommandFlags.None)]
    [InlineData(true, CommandFlags.None)]
    [InlineData(false, CommandFlags.DemandMaster)]
    [InlineData(true, CommandFlags.DemandMaster)]
    public async Task UnsubscribeFollowsTheSubscriptionAfterRoleChange(bool useAsync, CommandFlags unsubscribeFlags)
    {
        using var server = new RecordingServer(log);
        var channel = RedisChannel.Literal(nameof(UnsubscribeFollowsTheSubscriptionAfterRoleChange));
        await using var conn = await ConnectAndSubscribeAsync(server, channel, CommandFlags.DemandMaster);
        var subscriber = conn.GetSubscriber();

        await SwapRolesAndWaitForClientAsync(server, conn);
        Assert.Equal(server.DefaultEndPoint, subscriber.SubscribedEndpoint(channel));
        Assert.Equal(1, ProbeSubscribers());

        if (useAsync)
        {
            await subscriber.UnsubscribeAsync(channel, flags: unsubscribeFlags);
        }
        else
        {
            subscriber.Unsubscribe(channel, flags: unsubscribeFlags);
        }

        Assert.Null(subscriber.SubscribedEndpoint(channel));
        Assert.Equal(0, ProbeSubscribers());

        // The client can forget the channel even when no unsubscribe was sent.
        int ProbeSubscribers() => server.ForAllClients(channel, static (client, ch) => client.Publish(ch, "probe"));
    }

    [Fact]
    public async Task ResubscribingAfterRoleChangeDeliversEachMessageOnce()
    {
        using var server = new RecordingServer(log);
        var channel = RedisChannel.Literal(nameof(ResubscribingAfterRoleChangeDeliversEachMessageOnce));
        await using var conn = await ConnectAndSubscribeAsync(server, channel, CommandFlags.DemandMaster);
        var subscriber = conn.GetSubscriber();

        await SwapRolesAndWaitForClientAsync(server, conn);
        Assert.Equal(server.DefaultEndPoint, subscriber.SubscribedEndpoint(channel));

        // An application may log an unsubscribe failure during cleanup and later subscribe to the same channel
        // on the same multiplexer. Defer checking the exception so we can detect duplicate delivery in that case.
        var error = await Record.ExceptionAsync(() => subscriber.UnsubscribeAsync(channel));
        var queue = await subscriber.SubscribeAsync(channel, CommandFlags.DemandMaster);
        Assert.Equal(server.Replica, subscriber.SubscribedEndpoint(channel));
        await subscriber.PublishAsync(channel, "once", CommandFlags.DemandMaster);

        // A stale subscription can deliver a second copy on the old primary. Drain both connections before checking.
        foreach (var endpoint in conn.GetEndPoints())
        {
            var ping = Message.Create(-1, CommandFlags.None, RedisCommand.PING);
            ping.SetForSubscriptionBridge();
            var target = conn.GetServerEndPoint(endpoint, ServerProvenance.Configured);
            await conn.ExecuteAsyncImpl(ping, ResultProcessor.ResponseTimer, null, target).WithTimeout(5000);
        }

        Assert.True(queue.TryRead(out var message));
        Assert.Equal("once", message.Message);
        Assert.False(queue.TryRead(out _));
        Assert.Null(error);
    }
}
