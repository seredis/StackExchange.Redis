using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <c>[RedisScript]</c> end to end: declared here, implemented by the generator this project references as an
/// analyzer, and run on a real server.
/// </summary>
public class DeclaredScriptTests(ITestOutputHelper output, SharedConnectionFixture fixture) : TestBase(output, fixture)
{
    [Fact]
    public async Task RateLimitDesignExample()
    {
        await using var conn = Create(require: RedisFeatures.v7_0_0_rc1);
        var db = conn.GetDatabase();
        RedisKey key = Me();
        await db.KeyDeleteAsync(key);

        for (int i = 1; i <= 3; i++)
        {
            Assert.True(await db.TryAcquireAsync(key, windowSeconds: 60, limit: 3, TestContext.Current.CancellationToken));
        }

        Assert.False(await db.TryAcquireAsync(key, windowSeconds: 60, limit: 3, TestContext.Current.CancellationToken));
        Assert.InRange(await db.KeyTimeToLiveAsync(key) ?? TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task ValuesListsAndReplies()
    {
        await using var conn = Create(require: RedisFeatures.v7_0_0_rc1);
        var db = conn.GetDatabase();
        RedisKey key = Me();
        await db.KeyDeleteAsync([key, key.Append("-set"), key.Append("-f")]);

        await db.PutAsync(key, "hello", expire: false);
        Assert.Equal("hello", await db.ReadAsync(key));
        Assert.Null(await db.ReadAsync(key.Append("-missing")));

        Assert.Equal(3, await db.AddAllAsync(key.Append("-set"), ["a", "b", "c"]));
        Assert.Equal(1, await db.AddAllAsync(key.Append("-set"), ["c", "d"]));

        Assert.Equal(2.5, await db.Scripts.AddFloatAsync(key.Append("-f"), 2.5));
        Assert.Equal(3.75, await db.Scripts.AddFloatAsync(key.Append("-f"), 1.25));
    }

    [Fact]
    public async Task AReadOnlyScriptRuns()
    {
        await using var conn = Create(require: RedisFeatures.v7_0_0_rc1);
        var db = conn.GetDatabase();
        RedisKey key = Me();
        await db.StringSetAsync(key, "42");

        Assert.Equal(42, await db.LengthTimesAsync(key, 21));
    }

    [Fact]
    public async Task AServerErrorFailsTheTask()
    {
        await using var conn = Create(require: RedisFeatures.v7_0_0_rc1);
        var db = conn.GetDatabase();
        RedisKey key = Me();
        await db.StringSetAsync(key, "not a number");

        var ex = await Assert.ThrowsAsync<RedisServerException>(async () => await db.Scripts.AddFloatAsync(key, 1));
        Assert.Contains("float", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AfterScriptFlushItStillRuns()
    {
        await using var conn = Create(require: RedisFeatures.v7_0_0_rc1, allowAdmin: true);
        var db = conn.GetDatabase();
        RedisKey key = Me();
        await db.KeyDeleteAsync(key);

        await db.PutAsync(key, "one", expire: false);
        foreach (var server in conn.GetServers()) await server.ScriptFlushAsync();
        await db.PutAsync(key, "two", expire: true);
        Assert.Equal("two", await db.ReadAsync(key));

        // the repair dropped the cached entry; the next call renders and loads afresh
        await db.PutAsync(key, "three", expire: false);
        Assert.Equal("three", await db.ReadAsync(key));
    }

    [Fact]
    public async Task WideIntegersArriveExactlyOrNotAtAll()
    {
        await using var conn = Create(require: RedisFeatures.v7_0_0_rc1);
        var db = conn.GetDatabase();

        // a Lua number is a double: 2^53 is the largest integer every smaller one of which it holds exactly
        const long Limit = 9007199254740992L;
        Assert.Equal(Limit, await db.EchoAsync(Limit));
        Assert.Equal(-Limit, await db.EchoAsync(-Limit));

        // one more would be rounded by tonumber; it is refused before anything is sent
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => { _ = db.EchoAsync(Limit + 1); });
        Assert.Equal("n", ex.ParamName);
    }
}

/// <summary>Scripts declared the way a consumer would.</summary>
internal static partial class DeclaredScripts
{
    [RedisScript("""
        local count = redis.call('INCR', key)
        if count == 1 then redis.call('EXPIRE', key, windowSeconds) end
        return count <= limit
        """)]
    public static partial ValueTask<bool> TryAcquireAsync(this IDatabase db, RedisKey key, int windowSeconds, long limit, CancellationToken cancellationToken = default);

    [RedisScript("""
        redis.call('SET', key, value)
        if expire then redis.call('EXPIRE', key, 60) end
        """)]
    public static partial ValueTask PutAsync(this IDatabase db, RedisKey key, string value, bool expire);

    [RedisScript("return redis.call('GET', key)", ReadOnly = true)]
    public static partial ValueTask<string?> ReadAsync(this IDatabase db, RedisKey key);

    [RedisScript("return redis.call('SADD', key, unpack(members))")]
    public static partial ValueTask<long> AddAllAsync(this IDatabase db, RedisKey key, ReadOnlySpan<RedisValue> members);

    [RedisScript("return redis.call('INCRBYFLOAT', key, by)")]
    public static partial ValueTask<double> AddFloatAsync(this RedisScripts scripts, RedisKey key, double by);

    [RedisScript("return n", ReadOnly = true)]
    public static partial ValueTask<long> EchoAsync(this IDatabase db, long n);

    [RedisScript("return redis.call('STRLEN', key) * factor", ReadOnly = true)]
    public static partial ValueTask<long> LengthTimesAsync(this IDatabase db, RedisKey key, int factor);
}
