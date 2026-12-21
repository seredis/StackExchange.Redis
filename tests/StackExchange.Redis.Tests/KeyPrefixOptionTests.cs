using System.Threading.Tasks;
using StackExchange.Redis.KeyspaceIsolation;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary><c>keyPrefix=</c>: every database starts prefixed, as if <c>WithKeyPrefix</c> had been called on it.</summary>
public class KeyPrefixOptionTests(ITestOutputHelper output) : TestBase(output)
{
    [Fact]
    public void ParsesAndRoundTrips()
    {
        var options = ConfigurationOptions.Parse("localhost,keyPrefix=app:");
        Assert.Equal("app:", (string?)options.KeyPrefix);
        Assert.Contains("keyPrefix=app:", options.ToString());
        Assert.Equal("app:", (string?)options.Clone().KeyPrefix);

        Assert.True(ConfigurationOptions.Parse("localhost").KeyPrefix.IsNull);
        Assert.DoesNotContain("keyPrefix", ConfigurationOptions.Parse("localhost").ToString());
    }

    [Fact]
    public async Task DatabasesArePrefixedAndServersAreNot()
    {
        var prefix = Me() + ":";
        var options = ConfigurationOptions.Parse(GetConfiguration());
        options.KeyPrefix = prefix;
        await using var prefixed = await ConnectionMultiplexer.ConnectAsync(options, Writer);
        await using var plain = Create();

        var db = prefixed.GetDatabase();
        await db.KeyDeleteAsync("k");
        await plain.GetDatabase().KeyDeleteAsync(prefix + "k");

        await db.StringSetAsync("k", "v");
        Assert.Equal("v", await plain.GetDatabase().StringGetAsync(prefix + "k"));
        Assert.Equal("v", await db.StringGetAsync("k"));

        // the context surface too, and WithKeyPrefix appends to the configured prefix
        Assert.Equal("v", await prefixed.GetDatabaseContext().Strings.GetAsync("k"));
        await db.WithKeyPrefix("inner:").StringSetAsync("k", "w");
        Assert.Equal("w", await plain.GetDatabase().StringGetAsync(prefix + "inner:k"));

        await plain.GetDatabase().KeyDeleteAsync([prefix + "k", prefix + "inner:k"]);
    }
}
