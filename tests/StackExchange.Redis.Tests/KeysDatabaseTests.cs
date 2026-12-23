using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using StackExchange.Redis.Tests.RoundTripUnitTests;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary><c>db.Keys.CountAsync/FlushAsync/ScanAsync</c> with no server: frames, prefixes, shards and refusals.</summary>
public class KeysDatabaseUnitTests(ITestOutputHelper log)
{
    private static readonly EndPoint A = new IPEndPoint(IPAddress.Loopback, 7000), B = new IPEndPoint(IPAddress.Loopback, 7001),
        C = new IPEndPoint(IPAddress.Loopback, 7002), A1 = new IPEndPoint(IPAddress.Loopback, 7003), A2 = new IPEndPoint(IPAddress.Loopback, 7004),
        B1 = new IPEndPoint(IPAddress.Loopback, 7005);

    /// <summary>Records which slot each shard was resolved for, with which flags.</summary>
    private sealed class ShardingExecutor(params string[] replies) : FakeExecutor(replies)
    {
        public List<(int Slot, RedisCommand Command, CommandFlags Flags)> Resolved { get; } = [];

        internal override RespExecutorBase? ResolveForSlot(int slot, RedisCommand command, CommandFlags flags)
        {
            Resolved.Add((slot, command, flags));
            return this;
        }
    }

    private static RespDatabaseContext Cluster(FakeExecutor executor, RespTopology topology, string? prefix = null)
    {
        var context = new RespContext(serverType: ServerType.Cluster).WithExecutor(executor).WithTopology(topology);
        return new(prefix is null ? context : context.AppendKeyPrefix(prefix));
    }

    /// <summary>
    /// Three shards. A serves two ranges and has two replicas, so it must be asked once; B has one replica; C none.
    /// </summary>
    private static RespTopology ThreeShards()
    {
        var topology = new RespTopology(RespClusterState.Yes);
        topology.SetSlotRange(0, 4999, A, [A1, A2]);
        topology.SetSlotRange(5000, 9999, B, [B1]);
        topology.SetSlotRange(10000, 12999, A, [A1, A2]);
        topology.SetSlotRange(13000, 16383, C);
        return topology;
    }

    [Fact]
    public void ShardSlots_OnePerPrimary_InSlotOrder()
    {
        Assert.Equal([0, 5000, 13000], ThreeShards().ShardSlots());
    }

    [Fact]
    public void ShardSlots_NullWithAGapOrNoMap()
    {
        Assert.Null(new RespTopology(RespClusterState.Yes).ShardSlots());

        var gap = new RespTopology(RespClusterState.Yes);
        gap.SetSlotRange(0, 8000, A);
        gap.SetSlotRange(8002, 16383, B);
        Assert.Null(gap.ShardSlots());
    }

    [Fact]
    public void ShardSlots_NodesServingNoSlotsAreNotShards()
    {
        // a node with no slots (being added, or drained for maintenance) is known to the client but holds no keys
        var topology = new RespTopology(RespClusterState.Yes);
        topology.SetSlotRange(0, 16383, A, [A1]);
        topology.OnRole(B, RespEndpointRole.Primary);
        topology.OnRole(B1, RespEndpointRole.Replica);
        Assert.Equal([0], topology.ShardSlots());
    }

    [Theory]
    [InlineData("p:", null, "p:*")]
    [InlineData("p:", "*", "p:*")]
    [InlineData("p:", "a?b", "p:a?b")]
    [InlineData("t[1]:", "*", @"t\[1\]:*")]
    [InlineData("a*b?:", "x*", @"a\*b\?:x*")]
    [InlineData(@"a\", "*", @"a\\*")]
    [InlineData(@"\[]*?", "", @"\\\[\]\*\?*")]
    public void PrefixPattern_EscapesThePrefixOnly(string prefix, string? pattern, string expected)
        => Assert.Equal(expected, Encoding.UTF8.GetString(RespShards.PrefixPattern(Encoding.UTF8.GetBytes(prefix), pattern)));

    [Theory]
    [InlineData("{user:1}:*", "user:1")]
    [InlineData("x{user:1}y*", "user:1")]
    [InlineData(@"\{a}*", "a")] // escaped brace is still a literal brace
    [InlineData("exact:key", "exact:key")] // no wildcard: one key
    [InlineData(@"exact\*key", "exact*key")]
    [InlineData(@"trailing\", @"trailing\")]
    [InlineData("{}x", "{}x")] // empty tag, but no wildcard: still one key
    [InlineData("{a}{b}*", "a")] // the FIRST tag decides
    public void SlotOfPattern_Pinned(string pattern, string key)
        => Assert.Equal(ServerSelectionStrategy.GetHashSlot(key), RespShards.SlotOfPattern(Encoding.UTF8.GetBytes(pattern)));

    [Theory]
    [InlineData("*")]
    [InlineData("user:*")]
    [InlineData("{user*}")] // the tag is not closed before the wildcard
    [InlineData("{}*")] // empty tag hashes the whole key
    [InlineData("{a?}")]
    [InlineData("[{]a}*")]
    public void SlotOfPattern_Unpinned(string pattern)
        => Assert.Equal(-1, RespShards.SlotOfPattern(Encoding.UTF8.GetBytes(pattern)));

    [Fact]
    public async Task Standalone_OneCommandEach()
    {
        var executor = new RoundTripExecutor(":42\r\n", "+OK\r\n", "+OK\r\n", "+OK\r\n", "*2\r\n$1\r\n0\r\n*2\r\n$1\r\na\r\n$1\r\nb\r\n");
        var ctx = RoundTrip.Context(executor);

        Assert.Equal(42, await ctx.Keys.CountAsync());
        await ctx.Keys.FlushAsync();
        await ctx.Keys.FlushAsync(lazy: true);
        await ctx.Keys.FlushAsync(lazy: false);
        Assert.Equal(["a", "b"], (await ctx.Keys.ScanAsync("x*", pageSize: 10).ToArrayAsync()).Select(k => (string?)k));

        RoundTrip.AssertSent(
            executor,
            log,
            "*1\r\n$6\r\nDBSIZE\r\n",
            "*1\r\n$7\r\nFLUSHDB\r\n",
            "*2\r\n$7\r\nFLUSHDB\r\n$5\r\nASYNC\r\n",
            "*2\r\n$7\r\nFLUSHDB\r\n$4\r\nSYNC\r\n",
            "*6\r\n$4\r\nSCAN\r\n$1\r\n0\r\n$5\r\nMATCH\r\n$2\r\nx*\r\n$5\r\nCOUNT\r\n$2\r\n10\r\n");
    }

    [Fact]
    public async Task Standalone_ScanDrivesTheCursorAndStripsThePrefix()
    {
        var executor = new FakeExecutor(
            "*2\r\n$2\r\n17\r\n*1\r\n$5\r\nt[1]a\r\n",
            "*2\r\n$1\r\n0\r\n*1\r\n$5\r\nt[1]b\r\n");
        var ctx = new RespDatabaseContext(new RespContext().WithExecutor(executor).AppendKeyPrefix("t[1]"));

        Assert.Equal(["a", "b"], (await ctx.Keys.ScanAsync().ToArrayAsync()).Select(k => (string?)k));
        Assert.Equal(
            new[]
            {
                @"*4|$4|SCAN|$1|0|$5|MATCH|$7|t\[1\]*|",
                @"*4|$4|SCAN|$2|17|$5|MATCH|$7|t\[1\]*|",
            },
            executor.Sent);
    }

    [Fact]
    public async Task ScanRefusesAKeyOutsideThePrefix()
    {
        var executor = new FakeExecutor("*2\r\n$1\r\n0\r\n*1\r\n$5\r\nother\r\n");
        var ctx = new RespDatabaseContext(new RespContext().WithExecutor(executor).AppendKeyPrefix("p:"));
        await Assert.ThrowsAsync<RedisException>(async () => await ctx.Keys.ScanAsync().ToArrayAsync());
    }

    [Fact]
    public async Task CountAndFlushRefuseAKeyPrefix()
    {
        var executor = new FakeExecutor();
        var ctx = new RespDatabaseContext(new RespContext().WithExecutor(executor).AppendKeyPrefix("p:"));

        await Assert.ThrowsAsync<NotSupportedException>(async () => await ctx.Keys.CountAsync());
        await Assert.ThrowsAsync<NotSupportedException>(async () => await ctx.Keys.FlushAsync());
        Assert.False(executor.HasSent);
    }

    [Fact]
    public async Task TheCommandMapApplies()
    {
        var map = CommandMap.Create(new Dictionary<string, string?> { ["DBSIZE"] = "SIZE", ["FLUSHDB"] = null });
        var executor = new RoundTripExecutor(":1\r\n");
        var ctx = RoundTrip.Context(executor, map);

        Assert.Equal(1, await ctx.Keys.CountAsync());
        await Assert.ThrowsAnyAsync<RedisCommandException>(async () => await ctx.Keys.FlushAsync());
        RoundTrip.AssertSent(executor, log, "*1\r\n$4\r\nSIZE\r\n");
    }

    [Fact]
    public async Task Cluster_CountAsksEachShardOnceAndAdds()
    {
        var executor = new ShardingExecutor(":3\r\n", ":5\r\n", ":7\r\n");
        var ctx = Cluster(executor, ThreeShards());

        Assert.Equal(15, await ctx.Keys.CountAsync(CommandFlags.PreferReplica));
        Assert.Equal([0, 5000, 13000], executor.Resolved.Select(r => r.Slot));
        Assert.All(executor.Resolved, r => Assert.Equal(CommandFlags.PreferReplica, r.Flags));
        Assert.Equal(3, executor.Sent.Count);
        Assert.All(executor.Sent, s => Assert.Equal("*1|$6|DBSIZE|", s));
    }

    [Fact]
    public async Task Cluster_FlushGoesToEachShard()
    {
        var executor = new ShardingExecutor("+OK\r\n", "+OK\r\n", "+OK\r\n");
        var ctx = Cluster(executor, ThreeShards());

        await ctx.Keys.FlushAsync(lazy: true);
        Assert.Equal([0, 5000, 13000], executor.Resolved.Select(r => r.Slot));
        Assert.All(executor.Sent, s => Assert.Equal("*2|$7|FLUSHDB|$5|ASYNC|", s));
        Assert.Equal(3, executor.Sent.Count);
    }

    [Fact]
    public async Task Cluster_AnyShardFailingFailsTheCall()
    {
        var executor = new ShardingExecutor(":3\r\n", "-ERR nope\r\n", ":7\r\n");
        var ctx = Cluster(executor, ThreeShards());
        var ex = await Assert.ThrowsAnyAsync<Exception>(async () => await ctx.Keys.CountAsync());
        Assert.Contains("nope", ex.Message);
    }

    [Fact]
    public async Task Cluster_ScanConcatenatesTheShards()
    {
        var executor = new ShardingExecutor(
            "*2\r\n$1\r\n9\r\n*1\r\n$1\r\na\r\n",
            "*2\r\n$1\r\n0\r\n*1\r\n$1\r\nb\r\n",
            "*2\r\n$1\r\n0\r\n*0\r\n",
            "*2\r\n$1\r\n0\r\n*1\r\n$1\r\nc\r\n");
        var ctx = Cluster(executor, ThreeShards());

        Assert.Equal(["a", "b", "c"], (await ctx.Keys.ScanAsync().ToArrayAsync()).Select(k => (string?)k));
        Assert.Equal([0, 5000, 13000], executor.Resolved.Select(r => r.Slot));
        Assert.Equal(
            new[] { "*2|$4|SCAN|$1|0|", "*2|$4|SCAN|$1|9|", "*2|$4|SCAN|$1|0|", "*2|$4|SCAN|$1|0|" },
            executor.Sent);
    }

    [Fact]
    public async Task Cluster_AHashTagPrefixScansOneShard()
    {
        var executor = new ShardingExecutor("*2\r\n$1\r\n0\r\n*1\r\n$10\r\n{tenant}:a\r\n");
        var ctx = Cluster(executor, ThreeShards(), prefix: "{tenant}:");

        Assert.Equal(["a"], (await ctx.Keys.ScanAsync().ToArrayAsync()).Select(k => (string?)k));
        Assert.Equal([ServerSelectionStrategy.GetHashSlot("tenant")], executor.Resolved.Select(r => r.Slot));
    }

    [Fact]
    public async Task Cluster_AHashTagPatternScansOneShard()
    {
        var executor = new ShardingExecutor("*2\r\n$1\r\n0\r\n*0\r\n");
        var ctx = Cluster(executor, ThreeShards());

        Assert.Empty(await ctx.Keys.ScanAsync("{user:1}:*").ToArrayAsync());
        Assert.Equal([ServerSelectionStrategy.GetHashSlot("user:1")], executor.Resolved.Select(r => r.Slot));
    }

    [Fact]
    public async Task Cluster_AGapIsRefusedWithNothingSent()
    {
        var topology = new RespTopology(RespClusterState.Yes);
        topology.SetSlotRange(0, 8000, A);
        topology.SetSlotRange(8002, 16383, B);
        var executor = new ShardingExecutor();
        var ctx = Cluster(executor, topology);

        await Assert.ThrowsAsync<RedisConnectionException>(async () => await ctx.Keys.CountAsync());
        await Assert.ThrowsAsync<RedisConnectionException>(async () => await ctx.Keys.FlushAsync());
        Assert.Throws<RedisConnectionException>(() => ctx.Keys.ScanAsync());
        Assert.False(executor.HasSent);
    }

    [Fact]
    public async Task Cluster_NoSlotMapYetIsRefused()
    {
        var executor = new ShardingExecutor();
        var ctx = Cluster(executor, new RespTopology(RespClusterState.Yes));
        await Assert.ThrowsAsync<RedisConnectionException>(async () => await ctx.Keys.CountAsync());
        Assert.False(executor.HasSent);
    }

    [Fact]
    public async Task Cluster_DemandReplicaFlushIsRefused()
    {
        var executor = new ShardingExecutor();
        var ctx = Cluster(executor, ThreeShards());
        await Assert.ThrowsAsync<RedisCommandException>(async () => await ctx.Keys.FlushAsync(flags: CommandFlags.DemandReplica));
        Assert.False(executor.HasSent);
    }
}

/// <summary>
/// Against the in-process server, presenting as a one-node cluster: batches and transactions refuse. (Its command map
/// has no <c>SCAN</c>, so the scan is covered against the real cluster instead.)
/// </summary>
public class KeysDatabaseServerTests(ITestOutputHelper log)
{
    [Fact]
    public async Task WorksAndIsRefusedInBatchesAndTransactions()
    {
        using var server = new InProcessTestServer(log) { ServerType = ServerType.Cluster };
        var config = server.GetClientConfig(defaultOnly: true);
        config.AllowAdmin = true;
        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
        var db = conn.GetDatabase();
        await db.StringSetAsync("abc", "1");
        await db.StringSetAsync("def", "2");

        Assert.Equal(2, await db.Keys.CountAsync());

        var batch = db.CreateBatch();
        Assert.Throws<NotSupportedException>(() => batch.Keys.ScanAsync());
        await Assert.ThrowsAsync<NotSupportedException>(async () => await batch.Keys.CountAsync());
        var tran = db.CreateTransaction();
        await Assert.ThrowsAsync<NotSupportedException>(async () => await tran.Keys.FlushAsync());

        await db.Keys.FlushAsync();
        Assert.Equal(0, await db.Keys.CountAsync());
    }
}

#if !NET10_0_OR_GREATER
/// <summary>What .NET 10's <c>System.Linq.AsyncEnumerable</c> offers, for the older test targets.</summary>
internal static class AsyncEnumerableTestExtensions
{
    public static async ValueTask<T[]> ToArrayAsync<T>(this IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (var item in source) list.Add(item);
        return list.ToArray();
    }
}
#endif
