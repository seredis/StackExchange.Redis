using System;
using System.Text;
using System.Threading.Tasks;
using RESPite.Operations;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <see cref="ConfigurationOptions.MaxReplySize"/>: a reply over the limit fails the connection rather than being
/// buffered (GHSA-xwcw-j975-4rq6).
/// </summary>
public class MaxReplySizeUnitTests(ITestOutputHelper log)
{
    private const long DefaultLimit = 2L * 1024 * 1024 * 1024;

    [Fact]
    public void NestingWithinTheLimitIsMaterialized()
    {
        var reader = Nested(RedisResult.MaxNestingDepth);
        Assert.True(RedisResult.TryCreate(ref reader, out var result));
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
        Assert.False(RedisResult.TryCreate(ref reader, out _));
    }

    private static RESPite.Messages.RespReader Nested(int depth)
    {
        var payload = new StringBuilder();
        for (int i = 0; i < depth; i++) payload.Append("*1\r\n");
        payload.Append(":1\r\n");
        return new RESPite.Messages.RespReader(Encoding.ASCII.GetBytes(payload.ToString()));
    }

    [Fact]
    public void DefaultIs2GiB()
    {
        Assert.Equal(DefaultLimit, new ConfigurationOptions().MaxReplySize);
        Assert.Equal(DefaultLimit, Configuration.DefaultOptionsProvider.GetProvider(new System.Net.DnsEndPoint("localhost", 6379)).MaxReplySize);
    }

    [Fact]
    public void ParsesAndRoundTrips()
    {
        var options = ConfigurationOptions.Parse("localhost,maxReplySize=1048576");
        Assert.Equal(1048576, options.MaxReplySize);
        Assert.Contains("maxReplySize=1048576", options.ToString());

        var clone = options.Clone();
        Assert.Equal(1048576, clone.MaxReplySize);
        Assert.Contains("maxReplySize=1048576", clone.ToString());

        // beyond int range
        Assert.Equal(8L * 1024 * 1024 * 1024, ConfigurationOptions.Parse("localhost,maxReplySize=8589934592").MaxReplySize);

        // 0 and negative are accepted, and mean no limit
        Assert.Equal(0, ConfigurationOptions.Parse("localhost,maxReplySize=0").MaxReplySize);
        Assert.Equal(-1, ConfigurationOptions.Parse("localhost,maxReplySize=-1").MaxReplySize);

        // keys are case-insensitive, like the others
        Assert.Equal(42, ConfigurationOptions.Parse("localhost,MAXREPLYSIZE=42").MaxReplySize);
    }

    [Fact]
    public void NotEmittedUnlessSet()
    {
        var options = ConfigurationOptions.Parse("localhost");
        Assert.DoesNotContain("maxReplySize", options.ToString(), StringComparison.OrdinalIgnoreCase);

        options.MaxReplySize = DefaultLimit; // explicitly set, even to the default value
        Assert.Contains("maxReplySize=" + DefaultLimit, options.ToString());
    }

    [Fact]
    public void RejectsNonIntegerValue()
        => Assert.Throws<ArgumentOutOfRangeException>(() => ConfigurationOptions.Parse("localhost,maxReplySize=512MB"));

    [Fact]
    public void DefaultsProviderCanOverride()
    {
        var options = new ConfigurationOptions { Defaults = new SmallReplies() };
        Assert.Equal(1234, options.MaxReplySize);
        options.MaxReplySize = 99; // an explicit value still wins
        Assert.Equal(99, options.MaxReplySize);
    }

    private sealed class SmallReplies : Configuration.DefaultOptionsProvider
    {
        public override long MaxReplySize => 1234;
    }

    // the handshake's own replies (INFO and friends) come in well under this; the value does not
    private const int Limit = 64 * 1024;
    private const int Big = 200_000;
    private const int Small = 1_000;

    private async Task<(InProcessTestServer Server, ConnectionMultiplexer Client)> ConnectAsync(long? maxReplySize)
    {
        var server = new InProcessTestServer(log);
        var config = server.GetClientConfig(withPubSub: false);
        if (maxReplySize is { } limit) config.MaxReplySize = limit;
        var client = await ConnectionMultiplexer.ConnectAsync(config);
        return (server, client);
    }

    [Fact]
    public async Task ReplyOverTheLimitFailsTheConnection()
    {
        var (server, client) = await ConnectAsync(Limit);
        using (server)
        await using (client)
        {
            var db = client.GetDatabase();
            RedisKey key = "big";
            // the REQUEST is not limited, only replies
            Assert.True(await db.StringSetAsync(key, new string('x', Big)));

            var ex = await Assert.ThrowsAnyAsync<Exception>(() => db.StringGetAsync(key));
            log.WriteLine(ex.ToString());
            var connection = FindConnectionException(ex);
            Assert.NotNull(connection);
            Assert.Equal(ConnectionFailureType.ProtocolFailure, connection.FailureType);
            Assert.Contains("MaxReplySize", connection.Message);
            Assert.Contains(Limit.ToString(), connection.Message);
        }
    }

    [Fact]
    public async Task AggregateOverTheLimitFailsTheConnection()
    {
        // every element is under the limit; the reply as a whole is not, and nothing in it declares that up front
        var (server, client) = await ConnectAsync(Limit);
        using (server)
        await using (client)
        {
            var db = client.GetDatabase();
            var keys = new RedisKey[] { "a", "b", "c", "d" };
            foreach (var key in keys)
            {
                Assert.True(await db.StringSetAsync(key, new string('z', Limit / 3)));
            }
            Assert.Equal(Limit / 3, ((string?)await db.StringGetAsync(keys[0]))!.Length); // one alone is fine

            var ex = await Assert.ThrowsAnyAsync<Exception>(() => db.StringGetAsync(keys));
            log.WriteLine(ex.ToString());
            var connection = FindConnectionException(ex);
            Assert.NotNull(connection);
            Assert.Contains("MaxReplySize", connection.Message);
            Assert.Contains("bytes received", connection.Message);
        }
    }

    [Fact]
    public async Task ReplyUnderTheLimitWorks()
    {
        var (server, client) = await ConnectAsync(Limit);
        using (server)
        await using (client)
        {
            var db = client.GetDatabase();
            RedisKey key = "small";
            Assert.True(await db.StringSetAsync(key, new string('y', Small)));
            Assert.Equal(Small, ((string?)await db.StringGetAsync(key))!.Length);
        }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task ZeroOrNegativeMeansNoLimit(long maxReplySize)
    {
        var (server, client) = await ConnectAsync(maxReplySize);
        using (server)
        await using (client)
        {
            var db = client.GetDatabase();
            RedisKey key = "big";
            Assert.True(await db.StringSetAsync(key, new string('x', Big)));
            Assert.Equal(Big, ((string?)await db.StringGetAsync(key))!.Length);
        }
    }

    [Fact]
    public async Task DefaultLimitAllowsOrdinaryLargeReplies()
    {
        var (server, client) = await ConnectAsync(null);
        using (server)
        await using (client)
        {
            var db = client.GetDatabase();
            RedisKey key = "big";
            Assert.True(await db.StringSetAsync(key, new string('x', Big)));
            Assert.Equal(Big, ((string?)await db.StringGetAsync(key))!.Length);
        }
    }

    [Theory]
    [InlineData("$5\r\nhello\r\n", 11)]
    [InlineData("$5\r\nhel", 11)] // payload not arrived yet: the header is enough
    [InlineData("$2000000000\r\n", 2000000015)]
    [InlineData("!3\r\nERR\r\n", 9)]
    [InlineData("=7\r\ntxt:abc\r\n", 13)]
    [InlineData("$9223372036854775807\r\n", long.MaxValue)] // saturates rather than wrapping negative
    [InlineData("$9223372036854775783\r\n", long.MaxValue)]
    [InlineData("$9223372036854775782\r\n", 9223372036854775782L + 1 + 19 + 2 + 2)] // the largest that still fits
    public void DeclaredScalarFrameLength(string frame, long expected)
    {
        Assert.True(RespConnection.TryGetDeclaredScalarFrameLength(Encoding.ASCII.GetBytes(frame), out var length));
        Assert.Equal(expected, length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("$")] // header not arrived
    [InlineData("$12")] // header not terminated
    [InlineData("$-1\r\n")] // null
    [InlineData("*2\r\n$1\r\na\r\n")] // aggregates are judged by bytes received, not declared lengths
    [InlineData("+OK\r\n")]
    [InlineData("$abc\r\n")] // malformed: the scanner's business
    public void NoDeclaredScalarFrameLength(string frame)
        => Assert.False(RespConnection.TryGetDeclaredScalarFrameLength(Encoding.ASCII.GetBytes(frame), out _));

    private static RedisConnectionException? FindConnectionException(Exception? ex)
    {
        while (ex is not null)
        {
            if (ex is RedisConnectionException rce && rce.FailureType == ConnectionFailureType.ProtocolFailure) return rce;
            if (ex is AggregateException agg && agg.InnerExceptions.Count == 1)
            {
                ex = agg.InnerExceptions[0];
                continue;
            }
            ex = ex.InnerException;
        }
        return null;
    }
}
