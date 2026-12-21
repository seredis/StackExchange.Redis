using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

public class MigrateTests(ITestOutputHelper output) : TestBase(output)
{
    [Fact]
    public async Task Basic()
    {
        Skip.UnlessLongRunning();
        var fromConfig = new ConfigurationOptions { EndPoints = { { TestConfig.Current.SecureServer, TestConfig.Current.SecurePort } }, Password = TestConfig.Current.SecurePassword, AllowAdmin = true };
        var toConfig = new ConfigurationOptions { EndPoints = { { TestConfig.Current.PrimaryServer, TestConfig.Current.PrimaryPort } }, AllowAdmin = true };

        await using var fromConn = ConnectionMultiplexer.Connect(fromConfig, Writer);
        await using var toConn = ConnectionMultiplexer.Connect(toConfig, Writer);

        if (await IsWindows(fromConn) || await IsWindows(toConn))
            Assert.Skip("'migrate' is unreliable on redis-64");

        RedisKey key = Me();
        var fromDb = fromConn.GetDatabase();
        var toDb = toConn.GetDatabase();
        fromDb.KeyDelete(key, CommandFlags.FireAndForget);
        toDb.KeyDelete(key, CommandFlags.FireAndForget);
        fromDb.StringSet(key, "foo", flags: CommandFlags.FireAndForget);
        var dest = toConn.GetEndPoints(true).Single();
        Log("Migrating key...");
        fromDb.KeyMigrate(key, dest, migrateOptions: MigrateOptions.Replace);
        Log("Migration command complete");

        // this is *meant* to be synchronous at the redis level, but
        // we keep seeing it fail on the CI server where the key has *left* the origin, but
        // has *not* yet arrived at the destination; adding a pause while we investigate with
        // the redis folks
        await UntilConditionAsync(TimeSpan.FromSeconds(15), () => !fromDb.KeyExists(key) && toDb.KeyExists(key));

        Assert.False(fromDb.KeyExists(key), "Exists at source");
        Assert.True(toDb.KeyExists(key), "Exists at destination");
        string? s = toDb.StringGet(key);
        Assert.Equal("foo", s);
    }

    [Fact]
    public async Task ManyKeysWithAuth()
    {
        // the primary moves keys to the password-protected server (#2463, #2775); both are in the test topology
        var toConfig = new ConfigurationOptions { EndPoints = { { TestConfig.Current.SecureServer, TestConfig.Current.SecurePort } }, Password = TestConfig.Current.SecurePassword };
        await using var fromConn = Create();
        await using var toConn = await ConnectionMultiplexer.ConnectAsync(toConfig, Writer);

        var from = fromConn.GetDatabaseContext();
        var to = toConn.GetDatabaseContext();
        RedisKey present = Me() + ":present", missing = Me() + ":missing", copied = Me() + ":copied";
        RedisKey[] all = [present, missing, copied];
        await from.Keys.DeleteAsync(all);
        await to.Keys.DeleteAsync(all);
        await from.Strings.SetAsync(present, "a");
        await from.Strings.SetAsync(copied, "b");

        var host = TestConfig.Current.SecureServer;
        var port = TestConfig.Current.SecurePort;
        var timeout = TimeSpan.FromSeconds(5);

        // a partial set still reads as true: at least one key moved, and the reply carries no count
        Assert.True(await from.Keys.MigrateAsync([present, missing], host, port, timeout: timeout, password: TestConfig.Current.SecurePassword));
        Assert.False(await from.Keys.ExistsAsync(present));
        Assert.Equal("a", await to.Strings.GetAsync(present));

        // COPY leaves the source alone
        Assert.True(await from.Keys.MigrateAsync(copied, host, port, timeout: timeout, options: MigrateOptions.Copy, password: TestConfig.Current.SecurePassword));
        Assert.Equal("b", await from.Strings.GetAsync(copied));
        Assert.Equal("b", await to.Strings.GetAsync(copied));

        // nothing to move is NOKEY: false, not an error
        Assert.False(await from.Keys.MigrateAsync([missing], host, port, timeout: timeout, password: TestConfig.Current.SecurePassword));
        Assert.False(await from.Keys.MigrateAsync(missing, host, port, timeout: timeout, password: TestConfig.Current.SecurePassword));

        // and a destination key without REPLACE is the destination's error, reported here
        var ex = await Assert.ThrowsAsync<RedisServerException>(async () => await from.Keys.MigrateAsync(copied, host, port, timeout: timeout, password: TestConfig.Current.SecurePassword));
        Assert.Contains("BUSYKEY", ex.Message);

        await from.Keys.DeleteAsync(all);
        await to.Keys.DeleteAsync(all);
    }

    private static async Task<bool> IsWindows(ConnectionMultiplexer conn)
    {
        var server = conn.GetServer(conn.GetEndPoints().First());
        var section = (await server.InfoAsync("server")).Single();
        var os = section.FirstOrDefault(
            x => string.Equals("os", x.Key, StringComparison.OrdinalIgnoreCase));
        // note: WSL returns things like "os:Linux 4.4.0-17134-Microsoft x86_64"
        return string.Equals("windows", os.Value, StringComparison.OrdinalIgnoreCase);
    }
}
