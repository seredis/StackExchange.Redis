using System.Collections.Generic;
using System.Threading.Tasks;
using StackExchange.Redis.KeyspaceIsolation;
using StackExchange.Redis.Protocol;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <see cref="RespContext.WithServerFor"/>: a context pinned to the server a key routes to, keeping its configuration.
/// </summary>
public partial class WithServerForClusterTests(ITestOutputHelper output, SharedConnectionFixture fixture) : TestBase(output, fixture)
{
    protected override string GetConfiguration() => GetClusterConfiguration();


    [Resp("CLUSTER")]
    private static partial RespCommand ClusterCommand { get; }

    [Resp("MYID")]
    private static partial RespFragment MyIdToken { get; }

    private static async Task<string?> MyIdAsync(RespContext context)
    {
        return await context.SendAsync<string?>($"{ClusterCommand}{MyIdToken}");
    }

    private static async Task<string?> MyIdAsync(IConnectionMultiplexer conn, RedisKey key)
    {
        var endpoint = await conn.GetDatabase().IdentifyEndpointAsync(key);
        Assert.NotNull(endpoint);
        return (string?)await conn.GetServer(endpoint).ExecuteAsync("CLUSTER", "MYID");
    }

    [Fact]
    public async Task APinnedContextSendsToTheKeysNode()
    {
        await using var conn = Create(allowAdmin: true);
        var context = (RespContext)conn.GetDatabase().Context;

        var nodes = new HashSet<string?>();
        for (int i = 0; i < 20; i++)
        {
            RedisKey key = Me() + i;
            var pinned = context.WithServerFor(key);
            var expected = await MyIdAsync(conn, key);
            nodes.Add(expected);

            // asked repeatedly, so that a pinned context that merely happened to route there would show
            for (int j = 0; j < 3; j++)
            {
                Assert.Equal(expected, await MyIdAsync(pinned));
            }
        }
        Assert.True(nodes.Count > 1, "the keys should have spread over more than one node");
    }

    [Fact]
    public async Task AKeylessPinStaysOnOneNode()
    {
        await using var conn = Create(allowAdmin: true);
        var pinned = ((RespContext)conn.GetDatabase().Context).WithServerFor(RedisKey.Null);

        var first = await MyIdAsync(pinned);
        Assert.NotNull(first);
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(first, await MyIdAsync(pinned));
        }
    }

    [Fact]
    public async Task TheKeyPrefixIsPartOfTheRoute()
    {
        await using var conn = Create(allowAdmin: true);
        const string Prefix = "pin-prefix:";
        var prefixed = (RespContext)conn.GetDatabase().WithKeyPrefix(Prefix).Context;

        for (int i = 0; i < 20; i++)
        {
            RedisKey key = Me() + i;
            Assert.Equal(await MyIdAsync(conn, key.Prepend(Prefix)), await MyIdAsync(prefixed.WithServerFor(key)));
        }
    }

    [Fact]
    public async Task APinnedContextKeepsItsConfiguration()
    {
        await using var conn = Create(allowAdmin: true);
        var blocking = ((RespContext)conn.GetDatabase().Context).Blocking();
        var pinned = blocking.WithServerFor(Me());

        Assert.NotSame(blocking, pinned);
        Assert.True(pinned.IsBlocking);

        // and blocking means it: the task comes back complete
        var pending = pinned.SendAsync<string?>($"{ClusterCommand}{MyIdToken}");
        Assert.True(pending.IsCompleted);
        Assert.NotNull(await pending);
    }

    [Fact]
    public async Task ABatchStaysABatch()
    {
        await using var conn = Create();
        var batch = conn.GetDatabase().CreateBatch();
        var context = (RespContext)batch.Context;

        Assert.Same(context, context.WithServerFor(Me()));
    }
}

public partial class WithServerForStandaloneTests(ITestOutputHelper output, SharedConnectionFixture fixture) : TestBase(output, fixture)
{
    protected override string GetConfiguration() => TestConfig.Current.PrimaryServerAndPort + "," + TestConfig.Current.ReplicaServerAndPort;

    [Resp("ROLE")]
    private static partial RespCommand RoleCommand { get; }

    [Fact]
    public async Task APinnedContextKeepsItsDatabase()
    {
        await using var conn = Create();
        const int Db = 3;
        var context = conn.GetDatabaseContext(Db);
        var pinned = context.WithServerFor(RedisKey.Null);
        RedisKey key = Me();

        Assert.Equal(Db, pinned.Database);
        await pinned.Strings.SetAsync(key, "pinned");
        Assert.Equal("pinned", (string?)await conn.GetDatabase(Db).StringGetAsync(key));
        Assert.True(((string?)await conn.GetDatabase(0).StringGetAsync(key)) is null);
    }

    [Fact]
    public async Task TheFlagsCanPinAReplica()
    {
        await using var conn = Create();
        var pinned = ((RespContext)conn.GetDatabase().Context).WithServerFor(RedisKey.Null, CommandFlags.DemandReplica);

        var role = await pinned.SendAsync<RedisResult>($"{RoleCommand}");
        Assert.Equal("slave", (string?)role[0]);
    }
}
