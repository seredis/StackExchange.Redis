using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis.KeyspaceIsolation;
using StackExchange.Redis.Protocol;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <c>MGET</c> with keys in different cluster slots: one request per slot, the values back in the caller's order
/// (#1650). Unit tests over a fake executor that says it can route each part, so the frames are exact.
/// </summary>
public class CrossSlotMGetUnitTests(ITestOutputHelper log)
{
    /// <summary>An executor that routes by slot, as the multiplexer's router does in a cluster.</summary>
    private sealed class SplittingExecutor(params string[] replies) : FakeExecutor(replies)
    {
        internal override bool SplitsCrossSlot => true;
    }

    private static RespDatabaseContext Context(FakeExecutor executor) => new(new RespContext(serverType: ServerType.Cluster).WithExecutor(executor));

    // "a" and "{a}x" share a slot; "b" and "c" each have their own
    private static readonly RedisKey[] Keys = ["a", "b", "{a}x", "c"];

    // the parts go in slot order: b (3300), c (7365), then a and {a}x (15495)
    private static readonly string[] Replies =
    [
        "*1\r\n$2\r\nvb\r\n", // b
        "*1\r\n$2\r\nvc\r\n", // c
        "*2\r\n$2\r\nva\r\n$-1\r\n", // a, {a}x
    ];

    private static readonly string[] Frames =
    [
        "*2|$4|MGET|$1|b|",
        "*2|$4|MGET|$1|c|",
        "*3|$4|MGET|$1|a|$4|{a}x|",
    ];

    [Fact]
    public async Task OneSlotIsOneRequest()
    {
        var executor = new SplittingExecutor("*2\r\n$1\r\n1\r\n$1\r\n2\r\n");
        using var values = await Context(executor).Strings.GetAsync(["{t}a", "{t}b"]);

        Assert.Equal(["1", "2"], values.Span.ToArray().Select(v => (string?)v));
        Assert.Equal("*3|$4|MGET|$4|{t}a|$4|{t}b|", Assert.Single(executor.Sent));
    }

    [Fact]
    public async Task SlotsAreSplitAndTheOrderIsRestored()
    {
        var executor = new SplittingExecutor(Replies);
        using var values = await Context(executor).Strings.GetAsync(Keys);

        Assert.Equal(["va", "vb", null, "vc"], values.Span.ToArray().Select(v => (string?)v));
        Assert.Equal(Frames, executor.Sent);
        Assert.Equal(3, executor.Slots.Distinct().Count());
    }

    [Fact]
    public async Task TheArrayFormSplitsToo()
    {
        var executor = new SplittingExecutor(Replies);
        var values = await Context(executor).Strings.GetArray(Keys);

        Assert.Equal(["va", "vb", null, "vc"], values.Select(v => (string?)v));
        Assert.Equal(Frames, executor.Sent);
    }

    [Fact]
    public void TheShippedSurfaceSplitsToo()
    {
        var executor = new SplittingExecutor(Replies);
        IDatabase db = new RedisDatabase(Context(executor), null!, null);

        Assert.Equal(["va", "vb", null, "vc"], db.StringGet(Keys).Select(v => (string?)v));
        Assert.Equal(Frames, executor.Sent);
    }

    [Fact]
    public void ABlockingContextStillCompletesBeforeReturning()
    {
        var executor = new SplittingExecutor(Replies);
        var pending = Context(executor).Blocking().Strings.GetAsync(Keys);

        Assert.True(pending.IsCompleted);
        using var values = pending.GetAwaiter().GetResult();
        Assert.Equal(4, values.Length);
    }

    [Fact]
    public async Task AnExecutorThatCannotRouteSendsItWhole()
    {
        // a batch, a transaction, a pinned server: the request goes as it is, and whoever routes it refuses it
        var executor = new FakeExecutor("*4\r\n$1\r\n1\r\n$1\r\n2\r\n$1\r\n3\r\n$1\r\n4\r\n");
        using var values = await Context(executor).Strings.GetAsync(Keys);

        Assert.Equal(4, values.Length);
        Assert.Equal("*5|$4|MGET|$1|a|$1|b|$4|{a}x|$1|c|", Assert.Single(executor.Sent));
        Assert.Equal(ServerSelectionStrategy.MultipleSlots, Assert.Single(executor.Slots));
    }

    [Fact]
    public async Task TheKeyPrefixIsPartOfTheSlot()
    {
        // a prefix holding a hash tag puts every key in one slot: the slot is that of the key as sent
        var executor = new SplittingExecutor("*2\r\n$1\r\n1\r\n$1\r\n2\r\n");
        using (var values = await Context(executor).AppendKeyPrefix("{t}:").Strings.GetAsync(["a", "b"]))
        {
            Assert.Equal(2, values.Length);
        }

        Assert.Equal("*3|$4|MGET|$5|{t}:a|$5|{t}:b|", Assert.Single(executor.Sent));

        // and a plain prefix is written on every part
        executor = new SplittingExecutor("*1\r\n$1\r\n1\r\n", "*1\r\n$1\r\n2\r\n");
        using (var values = await Context(executor).AppendKeyPrefix("p:").Strings.GetAsync(["a", "b"]))
        {
            Assert.Equal(2, values.Length);
        }

        Assert.Equal(["*2|$4|MGET|$3|p:a|", "*2|$4|MGET|$3|p:b|"], executor.Sent);
    }

    [Fact]
    public async Task APartThatFailsFailsTheWhole()
    {
        var executor = new SplittingExecutor(Replies[0], "-ERR boom\r\n", Replies[2]);
        var ex = await Assert.ThrowsAnyAsync<Exception>(async () => (await Context(executor).Strings.GetAsync(Keys)).Dispose());
        log.WriteLine(ex.ToString());

        Assert.Contains("boom", ex.Message);
        Assert.Equal(3, executor.Sent.Count); // every part was sent, and every part was awaited
    }

    /// <summary>
    /// Routes by slot, and answers the parts in a staged order: the first at once, the second only if never cancelled,
    /// the rest when <see cref="Late"/> is released - as a request already written still gets its reply.
    /// </summary>
    private sealed class StagedExecutor(params string[] replies) : FakeExecutor(replies)
    {
        private int _sends;

        internal override bool SplitsCrossSlot => true;

        public override bool CanCancel => true;

        public TaskCompletionSource<bool> Late { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<RespPayload> Payloads { get; } = [];

        public override async ValueTask<RespPayload> SendAsync(RespRequest request, CancellationToken cancellationToken = default)
        {
            var part = Interlocked.Increment(ref _sends) - 1;
            var payload = Send(request); // records the frame now, while the request is still valid
            lock (Payloads) Payloads.Add(payload);
            switch (part)
            {
                case 0:
                    return payload;
                case 1:
                    try
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        payload.Dispose(); // never delivered
                        throw;
                    }

                    return payload;
                default:
                    await Late.Task.ConfigureAwait(false);
                    return payload;
            }
        }
    }

    // a cancelled token fails one part, but the parts already written still answer; the whole call (and the finally that
    // returns the plan's pooled arrays) must wait for them, release what they return, and only then report the
    // cancellation
    [Fact]
    public async Task CancellingWaitsForEveryPartAndReleasesThem()
    {
        var executor = new StagedExecutor(Replies);
        using var cts = new CancellationTokenSource();
        var whole = Context(executor).Strings.GetAsync(Keys, cancellationToken: cts.Token).AsTask();
        Assert.Equal(Frames, executor.Sent);
        Assert.False(whole.IsCompleted);

        cts.Cancel();
        await Task.Delay(100);
        Assert.False(whole.IsCompleted); // still waiting for the part that was already written

        executor.Late.SetResult(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => whole);
        Assert.Equal(3, executor.Payloads.Count);
        Assert.All(executor.Payloads, payload => Assert.Equal(0, payload.RefCount)); // every reply released
    }

    [Fact]
    public async Task CancellingTheArrayFormWaitsForEveryPartToo()
    {
        var executor = new StagedExecutor(Replies);
        using var cts = new CancellationTokenSource();
        var whole = Context(executor).Strings.GetArray(Keys, cancellationToken: cts.Token).AsTask();

        cts.Cancel();
        await Task.Delay(100);
        Assert.False(whole.IsCompleted);

        executor.Late.SetResult(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => whole);
    }

    [Fact]
    public async Task APartWithTheWrongCountFailsTheWhole()
    {
        var executor = new SplittingExecutor(Replies[0], "*2\r\n$1\r\nx\r\n$1\r\ny\r\n", Replies[2]);
        await Assert.ThrowsAsync<RESPite.RespException>(async () => (await Context(executor).Strings.GetAsync(Keys)).Dispose());
        await Assert.ThrowsAsync<RESPite.RespException>(async () => await new SplittingExecutor(Replies[0], "*0\r\n", Replies[2]).Let(e => Context(e).Strings.GetArray(Keys)));
    }

    [Fact]
    public void OnlyTheRouterSplits()
    {
        Assert.False(new FakeExecutor().SplitsCrossSlot);
        Assert.True(new SplittingExecutor().SplitsCrossSlot);
    }
}

internal static class LetExtensions
{
    internal static T Let<TIn, T>(this TIn value, Func<TIn, T> func) => func(value);
}

/// <summary>
/// The same, end to end, against the in-process server in cluster mode, which refuses cross-slot commands as Redis does.
/// </summary>
public class CrossSlotMGetServerTests(ITestOutputHelper log)
{
    private static readonly RedisKey[] Keys = ["abc", "def", "{abc}x", "ghi"]; // abc and def are known to be in different slots

    private async Task<(InProcessTestServer Server, ConnectionMultiplexer Conn, IDatabase Db)> ConnectAsync()
    {
        var server = new InProcessTestServer(log) { ServerType = ServerType.Cluster };
        var conn = await ConnectionMultiplexer.ConnectAsync(server.GetClientConfig(defaultOnly: true));
        var db = conn.GetDatabase();
        await db.StringSetAsync("abc", "1");
        await db.StringSetAsync("def", "2");
        await db.StringSetAsync("ghi", "4");
        return (server, conn, db);
    }

    [Fact]
    public async Task CrossSlotReadsSucceed()
    {
        var (server, conn, db) = await ConnectAsync();
        using (server)
        await using (conn)
        {
            Assert.NotEqual(conn.HashSlot("abc"), conn.HashSlot("def"));
            string?[] expected = ["1", "2", null, "4"];

            Assert.Equal(expected, (await db.StringGetAsync(Keys)).Select(v => (string?)v));
            Assert.Equal(expected, db.StringGet(Keys).Select(v => (string?)v));
            using var lease = await db.Strings.GetAsync(Keys);
            Assert.Equal(expected, lease.Span.ToArray().Select(v => (string?)v));
        }
    }

    [Fact]
    public async Task TransactionsStillRefuseCrossSlot()
    {
        var (server, conn, db) = await ConnectAsync();
        using (server)
        await using (conn)
        {
            // one atomic MULTI/EXEC cannot be split; the queued command is told so at once, rather than timing out
            var tran = db.CreateTransaction();
            var pending = tran.StringGetAsync(Keys);
            await Assert.ThrowsAsync<RedisCommandException>(() => tran.ExecuteAsync());
            var ex = await Assert.ThrowsAsync<RedisCommandException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains("slot", ex.Message);
        }
    }

    [Fact]
    public async Task BatchesStillRefuseCrossSlot()
    {
        var (server, conn, db) = await ConnectAsync();
        using (server)
        await using (conn)
        {
            // the batch's parts would complete only when it executes, so it is not split; the cross-slot command is
            // refused at once, rather than timing out, and the rest of the batch still runs
            var batch = db.CreateBatch();
            var pending = batch.StringGetAsync(Keys);
            var other = batch.StringGetAsync("abc");
            batch.Execute();
            var ex = await Assert.ThrowsAsync<RedisCommandException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Contains("slot", ex.Message);
            Assert.Equal("1", await other.WaitAsync(TimeSpan.FromSeconds(10)));
        }
    }
}

/// <summary>The same against the real cluster (7000-7005), with the keys spread over every primary.</summary>
[RunPerProtocol]
public class CrossSlotMGetClusterTests(ITestOutputHelper output, SharedConnectionFixture fixture) : TestBase(output, fixture)
{
    protected override string GetConfiguration() => GetClusterConfiguration();

    [Fact]
    public async Task ReadsAcrossEveryPrimary()
    {
        await using var conn = Create();
        var db = conn.GetDatabase();
        var me = Me();

        var keys = Enumerable.Range(0, 64).Select(i => (RedisKey)$"{me}:{i}").ToArray();
        var nodes = keys.Select(k => conn.GetServer(k)?.EndPoint?.ToString()).Distinct().Count();
        Log($"{keys.Length} keys, {keys.Select(k => conn.HashSlot(k)).Distinct().Count()} slots, {nodes} nodes");
        Assert.True(nodes > 1, "the keys should span more than one node");

        for (int i = 0; i < keys.Length; i++)
        {
            if (i % 3 == 0) await db.KeyDeleteAsync(keys[i]);
            else await db.StringSetAsync(keys[i], i.ToString());
        }

        string?[] expected = keys.Select((_, i) => i % 3 == 0 ? null : i.ToString()).ToArray();
        Assert.Equal(expected, (await db.StringGetAsync(keys)).Select(v => (string?)v));
        Assert.Equal(expected, db.StringGet(keys).Select(v => (string?)v));
        using (var lease = await db.Strings.GetAsync(keys))
        {
            Assert.Equal(expected, lease.Span.ToArray().Select(v => (string?)v));
        }

        // through a key prefix, the slot is that of the prefixed key
        var prefixed = db.WithKeyPrefix(me + ":");
        Assert.Equal(expected, (await prefixed.StringGetAsync(keys.Select((_, i) => (RedisKey)i.ToString()).ToArray())).Select(v => (string?)v));
    }
}
