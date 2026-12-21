using System.Linq;
using System.Threading.Tasks;
using StackExchange.Redis.KeyspaceIsolation;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// Keys a server names in a reply come back without the context's key prefix: a prefixed database is meant to be
/// invisible to its caller. A change from v3, whose <c>WithKeyPrefix</c> returned them prefixed.
/// </summary>
[RunPerProtocol]
public class KeyPrefixReplyTests(ITestOutputHelper output, SharedConnectionFixture fixture) : TestBase(output, fixture)
{
    [Fact]
    public async Task ListMultiPopNamesTheUnprefixedKey()
    {
        await using var conn = Create(require: RedisFeatures.v7_0_0_rc1);
        var raw = conn.GetDatabase();
        var db = raw.WithKeyPrefix(Me() + ":");
        await db.KeyDeleteAsync(["a", "b"]);
        await db.ListRightPushAsync("b", ["x", "y"]);

        var result = db.ListLeftPop(["a", "b"], 2);
        Assert.Equal("b", (string?)result.Key);
        Assert.Equal(["x", "y"], result.Values.Select(v => (string?)v));

        result = await db.ListRightPopAsync(["a", "b"], 1);
        Assert.True(result.IsNull);
    }

    [Fact]
    public async Task SortedSetMultiPopNamesTheUnprefixedKey()
    {
        await using var conn = Create(require: RedisFeatures.v7_0_0_rc1);
        var db = conn.GetDatabase().WithKeyPrefix(Me() + ":");
        await db.KeyDeleteAsync("z");
        await db.SortedSetAddAsync("z", "m", 1);

        var result = await db.SortedSetPopAsync(["missing", "z"], 1);
        Assert.Equal("z", (string?)result.Key);
        Assert.Equal("m", (string?)Assert.Single(result.Entries).Element);
    }

    [Fact]
    public async Task MultiStreamReadNamesTheUnprefixedStreams()
    {
        await using var conn = Create(require: RedisFeatures.v5_0_0);
        var db = conn.GetDatabase().WithKeyPrefix(Me() + ":");
        await db.KeyDeleteAsync(["s1", "s2"]);
        await db.StreamAddAsync("s1", "f", "1");
        await db.StreamAddAsync("s2", "f", "2");

        var streams = await db.StreamReadAsync([new StreamPosition("s1", StreamPosition.Beginning), new StreamPosition("s2", StreamPosition.Beginning)]);
        Assert.Equal(["s1", "s2"], streams.Select(s => (string?)s.Key).OrderBy(k => k));
    }

    [Fact]
    public async Task TheZeroCopyMultiReadKeepsTheWireNameAndStripsTheKey()
    {
        await using var conn = Create(require: RedisFeatures.v5_0_0);
        var raw = conn.GetDatabaseContext();
        RedisKey prefix = Me() + ":";
        var db = raw.AppendKeyPrefix(prefix);
        await db.Keys.DeleteAsync("s1");
        await db.Streams.AddAsync("s1", "f", "1");

        using (var reply = await db.Streams.ReadAsync([new StreamPosition("s1", StreamPosition.Beginning)]))
        {
            foreach (var stream in reply.Streams)
            {
                Assert.Equal(prefix.Append("s1").ToString(), (string?)stream.Name); // the wire form, uncopied
                Assert.Equal("s1", (string?)stream.Key);
                Assert.Equal("s1", (string?)stream.ToRedisStream().Key);
            }

            Assert.Equal("s1", (string?)Assert.Single(reply.ToArray()).Key);
        }

        // unprefixed: Key and Name agree
        using var plain = await raw.Streams.ReadAsync([new StreamPosition(prefix.Append("s1"), StreamPosition.Beginning)]);
        foreach (var stream in plain.Streams) Assert.Equal((string?)stream.Name, (string?)stream.Key);
    }

    [Fact]
    public async Task AnUnprefixedDatabaseIsUnchanged()
    {
        await using var conn = Create(require: RedisFeatures.v7_0_0_rc1);
        var db = conn.GetDatabase();
        RedisKey key = Me();
        await db.KeyDeleteAsync(key);
        await db.ListRightPushAsync(key, "x");
        Assert.Equal(key, db.ListLeftPop([key], 1).Key);
    }
}
