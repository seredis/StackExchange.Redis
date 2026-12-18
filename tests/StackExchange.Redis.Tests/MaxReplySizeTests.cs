using System;
using System.Threading.Tasks;
using StackExchange.Redis.Configuration;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <see cref="ConfigurationOptions.MaxReplySize"/> bounds how much a single reply may buffer (GHSA-xwcw-j975-4rq6).
/// </summary>
[RunPerProtocol]
public class MaxReplySizeTests(ITestOutputHelper log)
{
    [Fact]
    public void DefaultIs2GiB()
    {
        Assert.Equal(2L * 1024 * 1024 * 1024, new ConfigurationOptions().MaxReplySize);
        Assert.Equal(2L * 1024 * 1024 * 1024, DefaultOptionsProvider.GetProvider(new ConfigurationOptions().EndPoints).MaxReplySize);
        Assert.DoesNotContain("maxReplySize", new ConfigurationOptions().ToString());
    }

    [Theory]
    [InlineData("maxReplySize=1024", 1024)]
    [InlineData("maxReplySize=0", 0)]
    [InlineData("maxReplySize=-1", -1)]
    [InlineData("MAXREPLYSIZE=4294967296", 4294967296)]
    public void ParsesAndRoundTrips(string config, long expected)
    {
        var options = ConfigurationOptions.Parse("localhost," + config);
        Assert.Equal(expected, options.MaxReplySize);
        Assert.Equal(expected, options.Clone().MaxReplySize);
        Assert.Contains($"maxReplySize={expected}", options.ToString());
        Assert.Equal(expected, ConfigurationOptions.Parse(options.ToString()).MaxReplySize);
    }

    [Fact]
    public void RejectsNonInteger()
        => Assert.Throws<ArgumentOutOfRangeException>(() => ConfigurationOptions.Parse("localhost,maxReplySize=big"));

    // a frame is handed on in int, so whatever is configured, nothing larger than the largest array is read
    [Theory]
    [InlineData(0, PhysicalConnection.MaxSupportedReplySize)]
    [InlineData(-1, PhysicalConnection.MaxSupportedReplySize)]
    [InlineData(2L * 1024 * 1024 * 1024, PhysicalConnection.MaxSupportedReplySize)] // the default is just over
    [InlineData(long.MaxValue, PhysicalConnection.MaxSupportedReplySize)]
    [InlineData(4096, 4096)]
    public void EffectiveLimitNeverExceedsWhatCanBeRead(long configured, long expected)
        => Assert.Equal(expected, PhysicalConnection.EffectiveMaxReplySize(configured));

    [Fact]
    public void NestingWithinTheLimitIsMaterialized()
    {
        var reader = Nested(RedisResult.MaxNestingDepth);
        Assert.True(RedisResult.TryCreate(null, ref reader, out var result));
        for (int i = 0; i < RedisResult.MaxNestingDepth; i++) result = Assert.Single((RedisResult[])result!)!;
        Assert.Equal(1, (int)result!);
    }

    // materializing recurses per level; unbounded, a few hundred KB of "*1\r\n" overflows the stack and kills the process
    [Theory]
    [InlineData(RedisResult.MaxNestingDepth + 1)]
    [InlineData(200_000)]
    public void NestingBeyondTheLimitIsRefused(int depth)
    {
        var reader = Nested(depth);
        Assert.False(RedisResult.TryCreate(null, ref reader, out _));
    }

    private static RESPite.Messages.RespReader Nested(int depth)
    {
        var payload = new System.Text.StringBuilder();
        for (int i = 0; i < depth; i++) payload.Append("*1\r\n");
        payload.Append(":1\r\n");
        return new RESPite.Messages.RespReader(System.Text.Encoding.ASCII.GetBytes(payload.ToString()));
    }

    [Fact]
    public void SetterWinsAndClones()
    {
        var options = new ConfigurationOptions { MaxReplySize = 2048 };
        Assert.Equal(2048, options.Clone().MaxReplySize);
        Assert.Contains("maxReplySize=2048", options.ToString());
    }

    [Theory]
    [InlineData(100)] // well under
    [InlineData(4000)] // a bulk string just under: $4000\r\n + payload + \r\n = 4008 bytes
    public async Task RepliesUnderTheLimitAreDelivered(int size) => await RoundTrip(size, limit: 4096, expectFailure: false);

    [Theory]
    [InlineData(4096)] // just over, once framing is counted
    [InlineData(64 * 1024)] // declared length rejects it before the payload is buffered
    public async Task RepliesOverTheLimitFailTheConnection(int size) => await RoundTrip(size, limit: 4096, expectFailure: true);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ZeroOrNegativeMeansNoLimit(long limit) => await RoundTrip(256 * 1024, limit, expectFailure: false);

    [Fact]
    public async Task AggregateRepliesCountAsAWhole()
    {
        using var server = new InProcessTestServer(log);
        var config = server.GetClientConfig(withPubSub: false);
        config.MaxReplySize = 4096;
        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
        var db = conn.GetDatabase();
        // 100 values of 100 bytes: each element is well under the limit, the reply as a whole is not
        var value = new string('x', 100);
        var keys = new RedisKey[100];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = "agg" + i;
            await db.StringSetAsync(keys[i], value);
        }
        var ex = await Assert.ThrowsAnyAsync<RedisException>(() => db.StringGetAsync(keys));
        log.WriteLine(ex.ToString());
        Assert.Contains("MaxReplySize", ex.ToString());
    }

    private async Task RoundTrip(int size, long limit, bool expectFailure)
    {
        using var server = new InProcessTestServer(log);
        var config = server.GetClientConfig(withPubSub: false);
        config.MaxReplySize = limit;
        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
        var db = conn.GetDatabase();
        RedisKey key = "big";
        var value = new string('x', size);
        Assert.True(await db.StringSetAsync(key, value)); // the request is not limited, only replies

        if (expectFailure)
        {
            var ex = await Assert.ThrowsAnyAsync<RedisException>(() => db.StringGetAsync(key));
            log.WriteLine(ex.ToString());
            Assert.Contains("MaxReplySize", ex.ToString());

            // the connection recovers, and small replies still work on it
            await UntilConnected(conn);
            Assert.True(await db.StringSetAsync("small", "ok"));
            Assert.Equal("ok", (string?)await db.StringGetAsync("small"));
        }
        else
        {
            Assert.Equal(size, ((string?)await db.StringGetAsync(key))?.Length);
        }
    }

    private static async Task UntilConnected(ConnectionMultiplexer conn)
    {
        for (int i = 0; i < 100 && !conn.IsConnected; i++) await Task.Delay(50);
        Assert.True(conn.IsConnected);
    }
}
