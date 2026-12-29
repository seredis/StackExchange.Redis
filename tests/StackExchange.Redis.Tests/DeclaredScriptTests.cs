using System;
using System.Linq;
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
    public async Task TheDeclaredRetryCategoryIsSentUnlessTheCallerChoosesOne()
    {
        await using var conn = Create(require: RedisFeatures.v7_0_0_rc1, shared: false);
        var db = conn.GetDatabase();
        RedisKey key = Me();
        var profiler = conn.AddProfiler();

        await db.OverwriteAsync(key, "a");
        await db.OverwriteAsync(key, "b", CommandFlags.CommandRetryNever);
        await db.ReadAsync(key);
        Assert.Equal("b", await db.StringGetAsync(key));

        var categories = profiler.FinishProfiling()
            .Where(c => c.Command.StartsWith("EVAL", StringComparison.Ordinal))
            .Select(c => (c.Command, Category: c.Flags & CommandFlags.CommandRetryNever))
            .ToArray();
        foreach (var c in categories) Log($"{c.Command}: {c.Category}");

        Assert.Equal(3, categories.Length);
        Assert.Equal(CommandFlags.CommandRetryWriteLastWins, categories[0].Category); // declared
        Assert.Equal(CommandFlags.CommandRetryNever, categories[1].Category); // the caller's wins
        Assert.Equal(CommandFlags.CommandRetryReadOnly, categories[2].Category);
        Assert.StartsWith("EVALSHA_RO", categories[2].Command);
        Assert.DoesNotContain("_RO", categories[0].Command);
    }

    [Theory]
    [InlineData(CommandFlags.None, CommandFlags.CommandRetryWriteAccumulating)]
    [InlineData(CommandFlags.CommandRetryReadOnly, CommandFlags.CommandRetryReadOnly)]
    [InlineData(CommandFlags.CommandRetryWriteChecked, CommandFlags.CommandRetryWriteChecked)]
    [InlineData(CommandFlags.CommandRetryNever, CommandFlags.CommandRetryNever)]
    public void AHandBuiltScriptCarriesItsCategory(CommandFlags declared, CommandFlags expected)
    {
        var script = new RedisScript("return 1", declared);
        Assert.Equal(expected, script.Retry);
        Assert.Equal(expected is CommandFlags.CommandRetryReadOnly, script.IsReadOnly);
    }

    [Theory]
    [InlineData(CommandFlags.CommandRetryAlways)]
    [InlineData(CommandFlags.CommandRetryServerAdmin)]
    [InlineData(CommandFlags.CommandRetryReadOnly | CommandFlags.PreferReplica)]
    [InlineData(CommandFlags.FireAndForget)]
    public void AHandBuiltScriptRefusesAnythingButOneCategory(CommandFlags declared)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new RedisScript("return 1", declared));

    [Fact]
    public async Task MultiplexersSharingAScriptEachLookItsTextUpOnce()
    {
        // the members of a connection group share the static RedisScript; calling them alternately used to have each
        // replace the other's entry on the script, so every call fell back to looking the text up
        await using var a = Create(require: RedisFeatures.v7_0_0_rc1, shared: false);
        await using var b = Create(require: RedisFeatures.v7_0_0_rc1, shared: false);
        RedisKey key = Me();
        var cacheA = ((ConnectionMultiplexer)a).ScriptCache;
        var cacheB = ((ConnectionMultiplexer)b).ScriptCache;
        long beforeA = cacheA.TextLookups, beforeB = cacheB.TextLookups;

        for (int i = 0; i < 10; i++)
        {
            await a.GetDatabase().OverwriteAsync(key, i);
            await b.GetDatabase().OverwriteAsync(key, i);
        }

        Assert.Equal(1, cacheA.TextLookups - beforeA);
        Assert.Equal(1, cacheB.TextLookups - beforeB);
        Assert.Equal("9", await a.GetDatabase().StringGetAsync(key));
    }

    [Fact]
    public async Task AScriptOutlivesTheMultiplexerThatFirstRanIt()
    {
        RedisKey key = Me();
        await using (var first = Create(require: RedisFeatures.v7_0_0_rc1, shared: false))
        {
            await first.GetDatabase().OverwriteAsync(key, "first");
        }

        // the first multiplexer is gone; the next one runs the script normally, and claims it in turn
        await using var next = Create(require: RedisFeatures.v7_0_0_rc1, shared: false);
        var cache = ((ConnectionMultiplexer)next).ScriptCache;
        var before = cache.TextLookups;
        for (int i = 0; i < 5; i++) await next.GetDatabase().OverwriteAsync(key, "next");
        Assert.Equal(1, cache.TextLookups - before);
        Assert.Equal("next", await next.GetDatabase().StringGetAsync(key));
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

    [RedisScript("return redis.call('GET', key)", Retry = CommandFlags.CommandRetryReadOnly)]
    public static partial ValueTask<string?> ReadAsync(this IDatabase db, RedisKey key);

    [RedisScript("redis.call('SET', key, value)", Retry = CommandFlags.CommandRetryWriteLastWins)]
    public static partial ValueTask OverwriteAsync(this IDatabase db, RedisKey key, RedisValue value, CommandFlags flags = CommandFlags.None);

    [RedisScript("return redis.call('SADD', key, unpack(members))")]
    public static partial ValueTask<long> AddAllAsync(this IDatabase db, RedisKey key, ReadOnlySpan<RedisValue> members);

    [RedisScript("return redis.call('INCRBYFLOAT', key, by)")]
    public static partial ValueTask<double> AddFloatAsync(this RedisScripts scripts, RedisKey key, double by);

    [RedisScript("return n", Retry = CommandFlags.CommandRetryReadOnly)]
    public static partial ValueTask<long> EchoAsync(this IDatabase db, long n);

    [RedisScript("return redis.call('STRLEN', key) * factor", Retry = CommandFlags.CommandRetryReadOnly)]
    public static partial ValueTask<long> LengthTimesAsync(this IDatabase db, RedisKey key, int factor);
}
