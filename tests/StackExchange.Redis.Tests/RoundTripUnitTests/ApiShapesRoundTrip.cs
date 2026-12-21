using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using StackExchange.Redis.Protocol;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// MIGRATE (AUTH, AUTH2, KEYS and its OK/NOKEY reply), ZRANK ... WITHSCORE, and the keyspace SCAN page:
/// what each puts on the wire, and what its reply reads as.
/// </summary>
public class ApiShapesRoundTrip
{
    private static (RespDatabaseContext Context, FakeExecutor Executor) Database(params string[] replies)
    {
        var executor = new FakeExecutor(replies.Length == 0 ? ["+OK\r\n"] : replies);
        return (new RespDatabaseContext(new RespContext().WithExecutor(executor)), executor);
    }

    // ---- MIGRATE ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Migrate_OneKey()
    {
        var (ctx, exec) = Database("+OK\r\n");
        Assert.True(await ctx.Keys.MigrateAsync("k", "h", 6380, 2, TimeSpan.FromSeconds(5)));
        Assert.Equal("*6|$7|MIGRATE|$1|h|$4|6380|$1|k|$1|2|$4|5000|", Assert.Single(exec.Sent));
    }

    [Fact]
    public async Task Migrate_NoKeyIsFalseNotAnError()
    {
        var (ctx, _) = Database("+NOKEY\r\n");
        Assert.False(await ctx.Keys.MigrateAsync("k", "h", 6380));
    }

    [Fact]
    public async Task Migrate_UnexpectedReplyThrows()
    {
        var (ctx, _) = Database(":1\r\n");
        await Assert.ThrowsAnyAsync<Exception>(async () => await ctx.Keys.MigrateAsync("k", "h", 6380));
    }

    [Fact]
    public async Task Migrate_OptionsThenAuth()
    {
        var (ctx, exec) = Database();
        await ctx.Keys.MigrateAsync("k", "h", 1, 0, default, MigrateOptions.Copy | MigrateOptions.Replace, password: "pw");
        Assert.Equal("*10|$7|MIGRATE|$1|h|$1|1|$1|k|$1|0|$1|0|$4|COPY|$7|REPLACE|$4|AUTH|$2|pw|", Assert.Single(exec.Sent));
    }

    [Fact]
    public async Task Migrate_Auth2()
    {
        var (ctx, exec) = Database();
        await ctx.Keys.MigrateAsync("k", "h", 1, user: "u", password: "pw");
        Assert.Equal("*9|$7|MIGRATE|$1|h|$1|1|$1|k|$1|0|$1|0|$5|AUTH2|$1|u|$2|pw|", Assert.Single(exec.Sent));
    }

    [Fact]
    public async Task Migrate_UserWithoutPasswordSendsNothing()
    {
        var (ctx, exec) = Database();
        Assert.Throws<ArgumentException>(() => { _ = ctx.Keys.MigrateAsync("k", "h", 1, user: "u"); });
        Assert.Throws<ArgumentException>(() => { _ = ctx.Keys.MigrateAsync(ReadOnlySpan<RedisKey>.Empty, "h", 1, user: "u"); });
        Assert.Empty(exec.Sent);
    }

    [Fact]
    public async Task Migrate_ManyKeys()
    {
        var (ctx, exec) = Database("+OK\r\n");
        Assert.True(await ctx.Keys.MigrateAsync(["a", "b"], "h", 1, 3, TimeSpan.FromMilliseconds(10), MigrateOptions.Replace, password: "pw"));
        Assert.Equal("*12|$7|MIGRATE|$1|h|$1|1|$0||$1|3|$2|10|$7|REPLACE|$4|AUTH|$2|pw|$4|KEYS|$1|a|$1|b|", Assert.Single(exec.Sent));
    }

    [Fact]
    public async Task Migrate_ManyKeysEmptySendsNothing()
    {
        var (ctx, exec) = Database();
        Assert.False(await ctx.Keys.MigrateAsync(ReadOnlySpan<RedisKey>.Empty, "h", 1));
        Assert.Empty(exec.Sent);
    }

    [Fact]
    public async Task Migrate_PrefixAppliesToKeysButNotThePlaceholder()
    {
        var executor = new FakeExecutor("+OK\r\n");
        var ctx = new RespDatabaseContext(new RespContext().WithExecutor(executor).AppendKeyPrefix("p:"));

        await ctx.Keys.MigrateAsync("k", "h", 1);
        await ctx.Keys.MigrateAsync(["a", "b"], "h", 1);

        Assert.Equal(
            new[]
            {
                "*6|$7|MIGRATE|$1|h|$1|1|$3|p:k|$1|0|$1|0|",
                "*9|$7|MIGRATE|$1|h|$1|1|$0||$1|0|$1|0|$4|KEYS|$3|p:a|$3|p:b|",
            },
            executor.Sent);
    }

    [Theory]
    [InlineData("+OK\r\n", true)]
    [InlineData("+NOKEY\r\n", false)]
    [InlineData("$2\r\nOK\r\n", true)]
    [InlineData("$5\r\nNOKEY\r\n", false)]
    public async Task Migrate_Reply(string resp, bool expected)
    {
        var (ctx, _) = Database(resp);
        Assert.Equal(expected, await ctx.Keys.MigrateAsync("k", "h", 1));
    }

    // ---- ZRANK ... WITHSCORE ---------------------------------------------------------------------------

    [Fact]
    public async Task RankWithScore_Ascending()
    {
        var (ctx, exec) = Database("*2\r\n:3\r\n$3\r\n1.5\r\n");
        var result = await ctx.SortedSets.RankWithScoreAsync("k", "m");
        Assert.Equal(3, result!.Value.Rank);
        Assert.Equal(1.5, result.Value.Score);
        Assert.Equal("*4|$5|ZRANK|$1|k|$1|m|$9|WITHSCORE|", Assert.Single(exec.Sent));
    }

    [Fact]
    public async Task RankWithScore_DescendingResp3()
    {
        var (ctx, exec) = Database("*2\r\n:0\r\n,2.25\r\n");
        var result = await ctx.SortedSets.RankWithScoreAsync("k", "m", Order.Descending);
        Assert.Equal(new SortedSetRank(0, 2.25), result);
        Assert.Equal("*4|$8|ZREVRANK|$1|k|$1|m|$9|WITHSCORE|", Assert.Single(exec.Sent));
    }

    [Theory]
    [InlineData("$-1\r\n")]
    [InlineData("*-1\r\n")]
    [InlineData("_\r\n")]
    public async Task RankWithScore_MissingMemberIsNull(string resp)
    {
        var (ctx, _) = Database(resp);
        Assert.Null(await ctx.SortedSets.RankWithScoreAsync("k", "m"));
    }

    [Theory]
    [InlineData(":1\r\n")]
    [InlineData("*1\r\n:1\r\n")]
    public async Task RankWithScore_UnexpectedReplyThrows(string resp)
    {
        var (ctx, _) = Database(resp);
        await Assert.ThrowsAnyAsync<Exception>(async () => await ctx.SortedSets.RankWithScoreAsync("k", "m"));
    }

    // ---- keyspace SCAN ---------------------------------------------------------------------------------

    private static (RespServerContext Context, FakeExecutor Executor) Server(params string[] replies)
    {
        var executor = new FakeExecutor(replies);
        return (new RespServerContext(new RespContext().WithExecutor(executor)), executor);
    }

    [Fact]
    public async Task Scan_PageAndCursor()
    {
        var (ctx, exec) = Server("*2\r\n$2\r\n17\r\n*2\r\n$1\r\na\r\n$1\r\nb\r\n");
        using var page = await ctx.Keyspace.ScanPageAsync(0, cursor: 5, pattern: "user:*", pageSize: 100, type: "hash");

        Assert.Equal(17, page.Cursor);
        Assert.Equal(new RedisKey[] { "a", "b" }, page.Items.Span.ToArray());
        Assert.Equal("*8|$4|SCAN|$1|5|$5|MATCH|$6|user:*|$5|COUNT|$3|100|$4|TYPE|$4|hash|", Assert.Single(exec.Sent));
    }

    [Fact]
    public async Task Scan_DefaultsSendOnlyTheCursor()
    {
        var (ctx, exec) = Server("*2\r\n$1\r\n0\r\n*0\r\n");
        using var page = await ctx.Keyspace.ScanPageAsync(0);
        Assert.Equal(0, page.Cursor);
        Assert.Equal("*2|$4|SCAN|$1|0|", Assert.Single(exec.Sent));
    }

    [Fact]
    public async Task Scan_SequenceFollowsTheCursorToZero()
    {
        var (ctx, exec) = Server(
            "*2\r\n$1\r\n9\r\n*1\r\n$1\r\na\r\n",
            "*2\r\n$1\r\n0\r\n*1\r\n$1\r\nb\r\n");

        var keys = new List<RedisKey>();
        await foreach (var key in ctx.Keyspace.ScanAsync(0, type: "string"))
        {
            keys.Add(key);
        }

        Assert.Equal(new RedisKey[] { "a", "b" }, keys);
        Assert.Equal(
            new[] { "*4|$4|SCAN|$1|0|$4|TYPE|$6|string|", "*4|$4|SCAN|$1|9|$4|TYPE|$6|string|" },
            exec.Sent);
    }

    [Fact]
    public void Scan_RequiresADatabase()
    {
        var (ctx, exec) = Server("*2\r\n$1\r\n0\r\n*0\r\n");
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = ctx.Keyspace.ScanPageAsync(-1); });
        Assert.Throws<ArgumentOutOfRangeException>(() => ctx.Keyspace.ScanAsync(-1));
        Assert.Empty(exec.Sent);
    }
}
