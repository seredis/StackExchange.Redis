using System;
using System.Linq;
using System.Threading.Tasks;
using StackExchange.Redis.KeyspaceIsolation;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <c>db.Keys</c> count, flush and scan against the real cluster (7000-7005). Not parallel: the counts and the flush are
/// about the whole cluster, so nothing else may be writing to it.
/// </summary>
[Collection(NonParallelCollection.Name)]
public class KeysDatabaseClusterTests(ITestOutputHelper output, SharedConnectionFixture fixture) : TestBase(output, fixture)
{
    protected override string GetConfiguration() => GetClusterConfiguration();

    private static IServer[] Primaries(IConnectionMultiplexer conn)
        => conn.GetEndPoints().Select(e => conn.GetServer(e)).Where(s => s.IsConnected && !s.IsReplica).ToArray();

    private async Task<RedisKey[]> SpreadKeys(IConnectionMultiplexer conn, string root)
    {
        var db = conn.GetDatabase();
        var keys = Enumerable.Range(0, 64).Select(i => (RedisKey)$"{root}{i}").ToArray();
        Assert.True(keys.Select(k => conn.GetServer(k)?.EndPoint?.ToString()).Distinct().Count() > 1, "the keys should span more than one primary");
        foreach (var key in keys) await db.StringSetAsync(key, "v");
        return keys;
    }

    [Fact]
    public async Task CountIsTheSumOverThePrimaries()
    {
        NoConcurrentRuntime();
        await using var conn = Create(allowAdmin: true);
        var db = conn.GetDatabase();
        var keys = await SpreadKeys(conn, Me() + ":");
        try
        {
            var primaries = Primaries(conn);
            Assert.True(primaries.Length > 1);
            long expected = 0;
            foreach (var primary in primaries) expected += await primary.Keyspace.CountAsync(0);
            Log($"{primaries.Length} primaries, {expected} keys");

            Assert.Equal(expected, await db.Keys.CountAsync());
            Assert.True(expected >= keys.Length);

            // replicas catch up; one per shard, so the same total rather than double it
            Assert.True(await Poll.UntilAsync(() => db.Keys.CountAsync(CommandFlags.DemandReplica).AsTask().Result == expected));
            Assert.Equal(expected, await db.Keys.CountAsync(CommandFlags.PreferReplica));
        }
        finally
        {
            foreach (var key in keys) await db.KeyDeleteAsync(key);
        }
    }

    [Fact]
    public async Task ScanFindsEveryKeyOnce()
    {
        await using var conn = Create();
        var db = conn.GetDatabase();
        var root = Me() + ":";
        var keys = await SpreadKeys(conn, root);
        try
        {
            var found = await db.Keys.ScanAsync(root + "*", pageSize: 7).ToArrayAsync();
            Assert.Equal(keys.Select(k => (string?)k).OrderBy(k => k), found.Select(k => (string?)k).OrderBy(k => k));

            // from the replicas too, once each
            Assert.True(await Poll.UntilAsync(() => db.Keys.ScanAsync(root + "*", flags: CommandFlags.DemandReplica).ToArrayAsync().AsTask().Result.Length == keys.Length));
        }
        finally
        {
            foreach (var key in keys) await db.KeyDeleteAsync(key);
        }
    }

    [Fact]
    public async Task ScanUnderAPrefixReturnsUnprefixedKeys()
    {
        await using var conn = Create();
        var root = Me() + "[x]*:"; // glob characters in the prefix are matched literally
        var keys = await SpreadKeys(conn, root);
        var lookalike = (RedisKey)(Me() + "x:0"); // what an unescaped [x] would also match
        var db = conn.GetDatabase();
        await db.StringSetAsync(lookalike, "v");
        try
        {
            var found = await db.WithKeyPrefix(root).Keys.ScanAsync().ToArrayAsync();
            Assert.Equal(Enumerable.Range(0, 64).Select(i => (string?)i.ToString()).OrderBy(k => k), found.Select(k => (string?)k).OrderBy(k => k));
        }
        finally
        {
            foreach (var key in keys) await db.KeyDeleteAsync(key);
            await db.KeyDeleteAsync(lookalike);
        }
    }

    [Fact]
    public async Task ScanUnderAHashTagPrefixUsesOneShard()
    {
        await using var conn = Create();
        var db = conn.GetDatabase();
        var root = "{" + Me() + "}:";
        var keys = Enumerable.Range(0, 20).Select(i => (RedisKey)$"{root}{i}").ToArray();
        foreach (var key in keys) await db.StringSetAsync(key, "v");
        try
        {
            var found = await db.WithKeyPrefix(root).Keys.ScanAsync().ToArrayAsync();
            Assert.Equal(20, found.Length);
        }
        finally
        {
            foreach (var key in keys) await db.KeyDeleteAsync(key);
        }
    }

    [Fact]
    public async Task FlushEmptiesEveryShard()
    {
        NoConcurrentRuntime();
        await using var conn = Create(allowAdmin: true);
        var db = conn.GetDatabase();
        await SpreadKeys(conn, Me() + ":");

        await Assert.ThrowsAsync<RedisCommandException>(async () => await db.Keys.FlushAsync(flags: CommandFlags.DemandReplica));

        await db.Keys.FlushAsync();
        Assert.Equal(0, await db.Keys.CountAsync());
        foreach (var primary in Primaries(conn)) Assert.Equal(0, await primary.Keyspace.CountAsync(0));
    }

    [Fact]
    public async Task FlushNeedsAllowAdmin()
    {
        await using var conn = Create(allowAdmin: false, shared: false);
        var ex = await Assert.ThrowsAnyAsync<Exception>(async () => await conn.GetDatabase().Keys.FlushAsync());
        Log(ex.Message);
        Assert.Contains("admin", ex.ToString(), StringComparison.OrdinalIgnoreCase);
    }
}
