using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// #3369: a shard failed over and straight back, against the real cluster. The connection to the replica is opened in
/// <c>READONLY</c> mode; the replica is promoted, then demoted again before the client hears about it, and a script sent
/// there would run on the replica and fail inside with <c>READONLY</c> - with no <c>-MOVED</c> to correct the slot map
/// until the periodic check. Non-parallel: it moves a primary that every other cluster test uses.
/// </summary>
[Collection(NonParallelCollection.Name)]
public class ClusterReadOnlyModeTests(ITestOutputHelper output) : TestBase(output)
{
    protected override string GetConfiguration() => TestConfig.Current.ClusterServersAndPorts + ",connectTimeout=10000";

    private const string Script = "return redis.call('set', KEYS[1], ARGV[1])";

    [Fact]
    public async Task ScriptWritesSurviveAFailoverAndStraightBack()
    {
        await using var conn = Create(allowAdmin: true, syncTimeout: 10000);
        var db = conn.GetDatabase();
        RedisKey key = Me() + "{3369}";
        var (primary, replica) = await OwnersAsync(conn, key);
        Log($"slot owner {primary}, replica {replica}");

        try
        {
            // a replica read opens the replica connection, in READONLY mode
            await db.StringSetAsync(key, "seed");
            await db.StringGetAsync(key, CommandFlags.DemandReplica);

            // promote the replica, and let the client learn it by writing through it
            await FailoverAsync(conn, replica);
            await UntilAsync(async () =>
            {
                try
                {
                    await db.ScriptEvaluateAsync(Script, [key], ["promoted"]);
                    return !conn.GetServer(replica).IsReplica;
                }
                catch (RedisException)
                {
                    return false;
                }
            });

            // ...and straight back, before any periodic check
            await FailoverAsync(conn, primary);

            for (int i = 0; i < 20; i++)
            {
                // without READWRITE on promotion, these run on the demoted node and fail inside the script
                await db.ScriptEvaluateAsync(Script, [key], [i]);
            }

            Assert.Equal("19", (string?)await db.StringGetAsync(key));
        }
        finally
        {
            if ((await conn.GetServer(primary).RoleAsync()).Value != "master") await FailoverAsync(conn, primary);
        }
    }

    private static async Task<(EndPoint Primary, EndPoint Replica)> OwnersAsync(IConnectionMultiplexer conn, RedisKey key)
    {
        var slot = conn.GetHashSlot(key);
        var nodes = (await conn.GetServer(conn.GetEndPoints()[0]).ClusterNodesAsync())!;
        var primary = nodes.GetBySlot(slot)!;
        var replica = primary.Children.FirstOrDefault();
        Assert.SkipWhen(replica is null, $"slot {slot} has no replica");
        return (primary.EndPoint!, replica!.EndPoint!);
    }

    // CLUSTER FAILOVER on the node to promote, then wait until the server says it has happened
    private async Task FailoverAsync(IConnectionMultiplexer conn, EndPoint promote)
    {
        var server = conn.GetServer(promote);
        await server.ExecuteAsync("CLUSTER", "FAILOVER");
        await UntilAsync(async () => (await server.RoleAsync()).Value == "master");
        Log($"{promote} is primary");
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting for the cluster");
            await Task.Delay(100);
        }
    }
}
