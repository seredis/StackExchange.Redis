using System;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis.Server;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// A subscribe that fails while its connection stays up (the server declined it, e.g. <c>BUSY</c>) leaves the handler
/// registered (#3371); the subscription must then be brought up by the library, not wait for something else to cause a
/// reconnect, or the caller stays deaf indefinitely.
/// </summary>
[RunPerProtocol]
public class FailedSubscribeUnitTests(ITestOutputHelper log)
{
    private sealed class BusyServer(ITestOutputHelper log) : InProcessTestServer(log)
    {
        private int _refusals;
        private int _delayMs;
        public int SubscribeCount;

        /// <summary>Makes the server reply <c>BUSY</c> to the next <paramref name="count"/> subscribes.</summary>
        public void RefuseSubscribes(int count) => Volatile.Write(ref _refusals, count);

        /// <summary>Delays the next subscribe reply by <paramref name="milliseconds"/>.</summary>
        public void DelayNextSubscribe(int milliseconds) => Volatile.Write(ref _delayMs, milliseconds);

        private bool TryRefuse(out TypedRedisValue reply)
        {
            Interlocked.Increment(ref SubscribeCount);
            int delay = Interlocked.Exchange(ref _delayMs, 0);
            if (delay > 0) Thread.Sleep(delay);
            if (Interlocked.Decrement(ref _refusals) >= 0)
            {
                reply = TypedRedisValue.Error("BUSY Redis is busy running a script. You can only call SCRIPT KILL or SHUTDOWN NOSAVE.");
                return true;
            }
            reply = default;
            return false;
        }

        protected override TypedRedisValue Subscribe(RedisClient client, in RedisRequest request)
            => TryRefuse(out var reply) ? reply : base.Subscribe(client, request);

        protected override TypedRedisValue PSubscribe(RedisClient client, in RedisRequest request)
            => TryRefuse(out var reply) ? reply : base.PSubscribe(client, request);
    }

    private static async Task<long> PublishUntil(ISubscriber subscriber, RedisChannel channel, Func<long, bool> condition, TimeSpan? limit = null)
    {
        var deadline = DateTime.UtcNow + (limit ?? TimeSpan.FromSeconds(10));
        long received;
        do
        {
            received = await subscriber.PublishAsync(channel, "probe");
            if (condition(received)) break;
            await Task.Delay(50);
        }
        while (DateTime.UtcNow < deadline);
        return received;
    }

    [Fact]
    public async Task DeclinedSubscribeIsRetried()
    {
        using var server = new BusyServer(log);
        await using var conn = await server.ConnectAsync();
        var subscriber = await WarmUpAsync(conn);
        var channel = RedisChannel.Literal(nameof(DeclinedSubscribeIsRetried));
        int delivered = 0;
        Action<RedisChannel, RedisValue> handler = (_, _) => Interlocked.Increment(ref delivered);

        server.RefuseSubscribes(3);
        var ex = await Assert.ThrowsAsync<RedisServerException>(() => subscriber.SubscribeAsync(channel, handler));
        Assert.Equal(RedisErrorKind.Busy, ex.Kind); // the caller still learns that it failed
        Assert.True(conn.IsConnected);

        // ...but the subscription comes up anyway, with the connection never having dropped
        Assert.Equal(1, await PublishUntil(subscriber, channel, static received => received == 1));
        Assert.NotNull(subscriber.SubscribedEndpoint(channel));
        await UntilAsync(() => Volatile.Read(ref delivered) > 0, "handler received nothing");
    }

    [Fact]
    public async Task DeclinedSyncSubscribeIsRetried()
    {
        using var server = new BusyServer(log);
        await using var conn = await server.ConnectAsync();
        var subscriber = await WarmUpAsync(conn);
        var channel = RedisChannel.Literal(nameof(DeclinedSyncSubscribeIsRetried));

        server.RefuseSubscribes(1);
        Assert.Throws<RedisServerException>(() => subscriber.Subscribe(channel, static (_, _) => { }));
        Assert.Equal(1, await PublishUntil(subscriber, channel, static received => received == 1));
    }

    [Fact]
    public async Task DeclinedPatternSubscribeIsRetried()
    {
        using var server = new BusyServer(log);
        await using var conn = await server.ConnectAsync();
        var subscriber = await WarmUpAsync(conn);
        var pattern = RedisChannel.Pattern(nameof(DeclinedPatternSubscribeIsRetried) + ":*");

        server.RefuseSubscribes(1);
        await Assert.ThrowsAsync<RedisServerException>(() => subscriber.SubscribeAsync(pattern, static (_, _) => { }));
        Assert.Equal(1, await PublishUntil(subscriber, RedisChannel.Literal(nameof(DeclinedPatternSubscribeIsRetried) + ":x"), static received => received == 1));
    }

    [Fact]
    public async Task DeclinedFireAndForgetSubscribeIsRetried()
    {
        using var server = new BusyServer(log);
        await using var conn = await server.ConnectAsync();
        var subscriber = await WarmUpAsync(conn);
        var channel = RedisChannel.Literal(nameof(DeclinedFireAndForgetSubscribeIsRetried));

        // nobody observes the reply of a fire-and-forget subscribe
        server.RefuseSubscribes(1);
        await subscriber.SubscribeAsync(channel, static (_, _) => { }, CommandFlags.FireAndForget);
        Assert.Equal(1, await PublishUntil(subscriber, channel, static received => received == 1));
    }

    // the caller's subscribe times out, and the server then declines it anyway
    [Fact]
    public async Task TimedOutSubscribeIsRetried()
    {
        using var server = new BusyServer(log);
        var config = server.GetClientConfig();
        config.AsyncTimeout = 500;
        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
        var subscriber = await WarmUpAsync(conn);
        var channel = RedisChannel.Literal(nameof(TimedOutSubscribeIsRetried));

        server.DelayNextSubscribe(1500);
        server.RefuseSubscribes(1);
        await Assert.ThrowsAsync<RedisTimeoutException>(() => subscriber.SubscribeAsync(channel, static (_, _) => { }));
        Assert.True(conn.IsConnected);
        Assert.Equal(1, await PublishUntil(subscriber, channel, static received => received == 1));
    }

    // once the caller gives up and removes the handler, nothing is retried
    [Fact]
    public async Task AbandonedSubscribeIsNotRetried()
    {
        using var server = new BusyServer(log);
        await using var conn = await server.ConnectAsync();
        var subscriber = await WarmUpAsync(conn);
        var channel = RedisChannel.Literal(nameof(AbandonedSubscribeIsNotRetried));
        Action<RedisChannel, RedisValue> handler = static (_, _) => { };

        server.RefuseSubscribes(int.MaxValue);
        await Assert.ThrowsAsync<RedisServerException>(() => subscriber.SubscribeAsync(channel, handler));
        await subscriber.UnsubscribeAsync(channel, handler);
        server.RefuseSubscribes(0);

        int attempts = Volatile.Read(ref server.SubscribeCount);
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.Equal(attempts, Volatile.Read(ref server.SubscribeCount));
        Assert.Equal(0, await subscriber.PublishAsync(channel, "probe"));
    }

    // a server that keeps declining is not hammered: at most one attempt per heartbeat
    [Fact]
    public async Task PersistentlyDeclinedSubscribeIsRetriedAtTheHeartbeat()
    {
        using var server = new BusyServer(log);
        await using var conn = await server.ConnectAsync();
        var subscriber = await WarmUpAsync(conn);
        var channel = RedisChannel.Literal(nameof(PersistentlyDeclinedSubscribeIsRetriedAtTheHeartbeat));

        server.RefuseSubscribes(int.MaxValue);
        await Assert.ThrowsAsync<RedisServerException>(() => subscriber.SubscribeAsync(channel, static (_, _) => { }));
        int before = Volatile.Read(ref server.SubscribeCount);
        await Task.Delay(TimeSpan.FromSeconds(4));
        int retries = Volatile.Read(ref server.SubscribeCount) - before;
        log.WriteLine($"{retries} retries in 4s");
        Assert.InRange(retries, 1, 6);

        server.RefuseSubscribes(0);
        Assert.Equal(1, await PublishUntil(subscriber, channel, static received => received == 1));
    }

    // let the subscription connection finish connecting (and its own restore sweep run) before refusing anything
    private static async Task<ISubscriber> WarmUpAsync(ConnectionMultiplexer conn)
    {
        var subscriber = conn.GetSubscriber();
        var warmUp = RedisChannel.Literal("warm-up");
        Action<RedisChannel, RedisValue> handler = static (_, _) => { };
        await subscriber.SubscribeAsync(warmUp, handler);
        await subscriber.UnsubscribeAsync(warmUp, handler);
        return subscriber;
    }

    private static async Task UntilAsync(Func<bool> condition, string failure)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail(failure);
            await Task.Delay(50);
        }
    }
}
