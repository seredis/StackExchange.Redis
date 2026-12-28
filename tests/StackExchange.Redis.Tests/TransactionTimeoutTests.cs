using System;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// An EXEC that times out throws the library's own <see cref="RedisTimeoutException"/>, as a single command does,
/// rather than a bare <see cref="TimeoutException"/> that callers catching the library's type miss (#3585).
/// </summary>
public class TransactionTimeoutTests(ITestOutputHelper log)
{
    [Fact]
    public async Task AnExecThatTimesOutThrowsRedisTimeoutException()
    {
        using var server = new InProcessTestServer(log);
        await using var conn = await ConnectAsync(server);
        var db = conn.GetDatabase();

        server.SetLatency(TimeSpan.FromSeconds(5), RedisCommand.EXEC);
        var tran = db.CreateTransaction();
        _ = tran.StringSetAsync("tran-timeout", "value");
        var ex = await Assert.ThrowsAsync<RedisTimeoutException>(() => tran.ExecuteAsync());
        log.WriteLine(ex.Message);
        Assert.Contains("command=EXEC", ex.Message);
        Assert.Contains("timeout: 200ms", ex.Message);
        server.SetLatency(TimeSpan.Zero);
    }

    private static async Task<ConnectionMultiplexer> ConnectAsync(InProcessTestServer server)
    {
        var config = server.GetClientConfig();
        config.AsyncTimeout = config.SyncTimeout = 200;
        config.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
        return await ConnectionMultiplexer.ConnectAsync(config);
    }
}
