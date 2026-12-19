using System;
using System.Globalization;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// Doubles go to the server as the shortest text that parses back exactly (0.7, not 0.69999999999999996), in
/// G17's notation; these check that the server reads every such form back as the same number.
/// </summary>
public class DoubleWireTests(ITestOutputHelper output, SharedConnectionFixture fixture) : TestBase(output, fixture)
{
    public static readonly TheoryData<double> Values = new()
    {
        0, 1, -1, 0.7, 0.1 + 0.2, 0.14, 119999.99, Math.PI, -Math.E,
        1e15, 1.5e16, 9007199254740993, 1e17, 1.5e17, 1e22, 1e300, double.MaxValue, double.MinValue,
        0.0001, 0.00001, 1e-7, 1.2345e-200, 2.2250738585072014E-308, double.Epsilon, -double.Epsilon,
    };

    [Theory]
    [MemberData(nameof(Values))]
    public async Task TheServerReadsTheSameNumberBack(double value)
    {
        await using var conn = Create();
        var db = conn.GetDatabase();
        var key = Me() + value.ToString("R", CultureInfo.InvariantCulture);
        db.KeyDelete(key, CommandFlags.FireAndForget);

        // as text: what was sent is what is stored (a whole number in range goes as an integer, as it always has)
        Assert.True(await db.StringSetAsync(key, value));
        var stored = await db.StringGetAsync(key);
        Assert.Equal((string?)(RedisValue)value, (string?)stored);
        Assert.Equal(value, (double)stored);

        // as a number the server parses: a sorted-set score
        db.KeyDelete(key, CommandFlags.FireAndForget);
        await db.SortedSetAddAsync(key, "m", value);
        Assert.Equal(value, await db.SortedSetScoreAsync(key, "m"));
        Assert.Equal(1, await db.SortedSetLengthAsync(key, value, value)); // and as a range bound
    }

    [Fact]
    public async Task IncrementByFloatTakesTheShortForm()
    {
        await using var conn = Create();
        var db = conn.GetDatabase();
        var key = Me();
        db.KeyDelete(key, CommandFlags.FireAndForget);

        Assert.Equal(0.7, await db.StringIncrementAsync(key, 0.7));
        Assert.Equal("0.7", (string?)await db.StringGetAsync(key));
        Assert.Equal(1e-7 + 0.7, await db.StringIncrementAsync(key, 1e-7), 15);
        Assert.Equal(1e15 + 0.7 + 1e-7, await db.StringIncrementAsync(key, 1e15), 15);
    }

    // "R" alone would write 1E+15, which INCR (an integer parser) rejects; G17's notation keeps it plain
    [Fact]
    public async Task AWholeNumberStoredFromADoubleCanBeIncremented()
    {
        await using var conn = Create();
        var db = conn.GetDatabase();
        var key = Me();
        db.KeyDelete(key, CommandFlags.FireAndForget);

        foreach (var value in new[] { 1e15, 1.5e16, 7.0, -42.0 })
        {
            Assert.True(await db.StringSetAsync(key, value));
            Assert.Equal((long)value + 1, await db.StringIncrementAsync(key));
        }
    }
}
