using System;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <see cref="ConfigurationOptions.MaxReplySize"/> bounds how much a single reply can make the client buffer.
/// </summary>
[RunPerProtocol]
public class MaxReplySizeUnitTests(ITestOutputHelper output)
{
    private const int Limit = 1024;

    [Theory]
    [InlineData(null, 2L * 1024 * 1024 * 1024, "dummy")]
    [InlineData(0L, 0L, "dummy,maxReplySize=0")]
    [InlineData(-1L, -1L, "dummy,maxReplySize=-1")]
    [InlineData(1024L, 1024L, "dummy,maxReplySize=1024")]
    [InlineData(8L * 1024 * 1024 * 1024, 8L * 1024 * 1024 * 1024, "dummy,maxReplySize=8589934592")]
    public void ConfigRoundTrips(long? assigned, long expected, string cs)
    {
        var options = ConfigurationOptions.Parse("dummy");
        if (assigned.HasValue) options.MaxReplySize = assigned.Value;

        Assert.Equal(expected, options.MaxReplySize);
        Assert.Equal(cs, options.ToString());

        var clone = options.Clone();
        Assert.Equal(expected, clone.MaxReplySize);
        Assert.Equal(cs, clone.ToString());

        var parsed = ConfigurationOptions.Parse(cs);
        Assert.Equal(expected, parsed.MaxReplySize);
        Assert.Equal(cs, parsed.ToString());
    }

    // some cultures format a negative number with U+2212 rather than '-'; the config string must parse back regardless
    [Fact]
    public void NegativeRoundTripsUnderAnyCulture()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("sv-SE");
            var options = new ConfigurationOptions { MaxReplySize = -1 };
            options.EndPoints.Add("dummy");
            var cs = options.ToString();
            Assert.Contains("maxReplySize=-1", cs);
            Assert.Equal(-1, ConfigurationOptions.Parse(cs).MaxReplySize);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void ConfigKeyIsCaseInsensitive()
        => Assert.Equal(2048, ConfigurationOptions.Parse("dummy,MAXREPLYSIZE=2048").MaxReplySize);

    [Fact]
    public void ConfigRejectsNonInteger()
        => Assert.Throws<ArgumentOutOfRangeException>(() => ConfigurationOptions.Parse("dummy,maxReplySize=512MB"));

    [Fact]
    public void DefaultsProviderSuppliesTheDefault()
    {
        var options = new ConfigurationOptions { Defaults = new BigReplies() };
        Assert.Equal(BigReplies.Size, options.MaxReplySize);
        Assert.Equal(BigReplies.Size, options.Clone().MaxReplySize);
        options.MaxReplySize = 10;
        Assert.Equal(10, options.MaxReplySize);
    }

    private sealed class BigReplies : Configuration.DefaultOptionsProvider
    {
        public const long Size = 2L * 1024 * 1024 * 1024;
        public override long MaxReplySize => Size;
    }

    // connect with the default limit (the handshake's own replies, INFO etc, are larger than our test limit), then lower
    // it on the live options, which the read loop consults per buffer
    private async Task<(InProcessTestServer Server, ConnectionMultiplexer Conn)> ConnectAsync(long limit)
    {
        var server = new InProcessTestServer(output);
        var conn = await server.ConnectAsync(withPubSub: false);
        conn.RawConfig.MaxReplySize = limit;
        return (server, conn);
    }

    [Fact]
    public async Task BulkStringOverTheLimitFailsTheConnection()
    {
        var (server, conn) = await ConnectAsync(Limit);
        using (server)
        await using (conn)
        {
            // the event is raised asynchronously, possibly after the failed command has completed
            var failure = new TaskCompletionSource<ConnectionFailureType>(TaskCreationOptions.RunContinuationsAsynchronously);
            conn.ConnectionFailed += (_, e) => failure.TrySetResult(e.FailureType);

            var db = conn.GetDatabase();
            RedisKey key = Guid.NewGuid().ToString("n");
            await db.StringSetAsync(key, new string('x', Limit + 1)); // the request is not limited, only the reply

            var ex = await Assert.ThrowsAsync<RedisConnectionException>(() => db.StringGetAsync(key));
            Assert.Equal(ConnectionFailureType.ProtocolFailure, ex.FailureType);
            Assert.Contains("MaxReplySize", ex.Message);
            Assert.Equal(ConnectionFailureType.ProtocolFailure, await failure.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task AggregateOverTheLimitFailsTheConnection()
    {
        var (server, conn) = await ConnectAsync(Limit);
        using (server)
        await using (conn)
        {
            var db = conn.GetDatabase();
            // every element is well under the limit; the MGET reply as a whole is not
            var keys = new RedisKey[64];
            var prefix = Guid.NewGuid().ToString("n");
            for (int i = 0; i < keys.Length; i++)
            {
                keys[i] = prefix + i;
                await db.StringSetAsync(keys[i], new string('y', 32));
            }

            var ex = await Assert.ThrowsAsync<RedisConnectionException>(() => db.StringGetAsync(keys));
            Assert.Equal(ConnectionFailureType.ProtocolFailure, ex.FailureType);
        }
    }

    [Fact]
    public async Task ReplyUnderTheLimitIsFine()
    {
        var (server, conn) = await ConnectAsync(Limit);
        using (server)
        await using (conn)
        {
            var db = conn.GetDatabase();
            RedisKey key = Guid.NewGuid().ToString("n");
            var value = new string('z', Limit / 2);
            await db.StringSetAsync(key, value);
            Assert.Equal(value, (string?)await db.StringGetAsync(key));
            Assert.True(conn.IsConnected);
        }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    public async Task ZeroOrNegativeMeansNoLimit(long limit)
    {
        var (server, conn) = await ConnectAsync(limit);
        using (server)
        await using (conn)
        {
            var db = conn.GetDatabase();
            RedisKey key = Guid.NewGuid().ToString("n");
            var value = new string('w', 1024 * 1024);
            await db.StringSetAsync(key, value);
            Assert.Equal(value, (string?)await db.StringGetAsync(key));
        }
    }
}
