using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RESPite.Operations;
using RESPite.Transports;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// Transactions on the new core: <c>MULTI</c>, the queued commands, <c>EXEC</c> - one contiguous run,
/// with the results distributed from <c>EXEC</c>'s array. Design notes 3c and 7r.
/// </summary>
public class RespTransactionTests
{
    private sealed class FakeTransport : DuplexTransport
    {
        private readonly object _sync = new();
        private byte[] _out = new byte[1024];
        private int _length;
        private TransportReceiver? _receiver;

        internal int Flushes;

        internal string Written
        {
            get { lock (_sync) return Encoding.UTF8.GetString(_out, 0, _length).Replace("\r\n", "|"); }
        }

        public override Memory<byte> GetMemory(int sizeHint = 0)
        {
            lock (_sync)
            {
                if (_length + Math.Max(sizeHint, 1) > _out.Length) Array.Resize(ref _out, _length + sizeHint + 1024);
                return _out.AsMemory(_length);
            }
        }

        public override void Advance(int count)
        {
            lock (_sync) _length += count;
        }

        public override bool Flush()
        {
            Interlocked.Increment(ref Flushes);
            return true;
        }

        public override void Start(TransportReceiver receiver) => _receiver = receiver;

        internal void Reply(string text) => _receiver!.OnReceived(Encoding.UTF8.GetBytes(text));

        public override ValueTask DisposeAsync() => default;
    }

    private static async Task<(RespEndpointExecutor Endpoint, FakeTransport Transport)> ConnectedAsync()
    {
        var transport = new FakeTransport();
        var executor = new RespEndpointExecutor(
            _ => Task.FromResult<RespConnection>(new RespClientConnection(transport, static (in RespRedirect _, RespPayloadOperation _) => false)),
            endpoint: new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 6379));

        var context = new RespDatabaseContext(new RespContext().WithExecutor(executor));
        var warming = context.Strings.GetAsync("warm");
        await WaitFor(() => transport.Written.Length > 0);
        transport.Reply("$4\r\nwarm\r\n");
        await warming;
        return (executor, transport);
    }

    [Fact]
    public async Task TheWholeTransactionIsOneContiguousRun()
    {
        // MULTI is per-connection state: anything interleaved between it and EXEC would JOIN the
        // transaction rather than run beside it, which is a stronger requirement than a batch's
        var (endpoint, transport) = await ConnectedAsync();
        var before = transport.Written;
        var flushes = transport.Flushes;

        var tran = new RespTransactionExecutor(endpoint);
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));

        var first = context.Strings.GetAsync("a");
        var second = context.Strings.IncrementAsync("b");
        Assert.Equal(2, tran.Count);

        var executing = tran.ExecuteAsync();
        var added = transport.Written.Substring(before.Length);
        Assert.Equal("*1|$5|MULTI|*2|$3|GET|$1|a|*2|$4|INCR|$1|b|*1|$4|EXEC|", added);
        Assert.Equal(1, transport.Flushes - flushes);

        // +OK for MULTI, a receipt per command, then the array
        transport.Reply("+OK\r\n+QUEUED\r\n+QUEUED\r\n*2\r\n$1\r\nA\r\n:7\r\n");

        Assert.True(await executing);
        Assert.Equal("A", (string?)await first);
        Assert.Equal(7, await second);
    }

    [Fact]
    public async Task ACommandEndedBeforeTheWriteStopsTheWholeTransaction()
    {
        // EXEC's reply is handed out BY POSITION. A queued command that ended early and was consumed - as the
        // operation backstop does to one left waiting - used to be skipped by the write, so the server ran A and
        // C while the handout gave A's reply to A, C's reply to the skipped B (discarded), and C nothing: shifted
        // results, and with more commands a wrong reply with no error at all. The transaction is now written whole
        // or not at all.
        var (endpoint, transport) = await ConnectedAsync();
        var before = transport.Written;

        var tran = new RespTransactionExecutor(endpoint);
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));

        var first = context.Strings.GetAsync("a");
        var second = context.Strings.GetAsync("b");
        var third = context.Strings.GetAsync("c");

        var (operation, token) = tran.QueuedForTest(1);
        Assert.True(operation.TrySetException(token, new TimeoutException("simulated backstop"), definite: false));
        await Assert.ThrowsAsync<TimeoutException>(async () => await second); // consumed: that life is over

        Assert.False(await tran.ExecuteAsync());
        Assert.Equal(before, transport.Written); // no MULTI, no EXEC, nothing

        var a = await Assert.ThrowsAsync<RedisException>(async () => await first);
        Assert.Contains("not sent", a.Message);
        var c = await Assert.ThrowsAsync<RedisException>(async () => await third);
        Assert.Contains("not sent", c.Message);

        // and the connection is fine: the next command goes out and gets its own reply
        var direct = new RespDatabaseContext(new RespContext().WithExecutor(endpoint));
        var after = direct.Strings.GetAsync("d");
        Assert.Equal(before + "*2|$3|GET|$1|d|", transport.Written);
        transport.Reply("$1\r\nD\r\n");
        Assert.Equal("D", (string?)await after);
    }

    [Fact]
    public async Task ACancelledCommandStopsTheWholeTransaction()
    {
        // All or nothing: a transaction with a cancelled command is not sent. Each command whose OWN token was
        // cancelled - the same token or a different one - is cancelled; the bystanders are faulted, citing why.
        var (endpoint, transport) = await ConnectedAsync();
        var before = transport.Written;

        var tran = new RespTransactionExecutor(endpoint);
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));
        using var one = new CancellationTokenSource();
        using var two = new CancellationTokenSource();

        var a = context.Strings.GetAsync("a");
        var b = context.Strings.GetAsync("b", cancellationToken: one.Token);
        var c = context.Strings.GetAsync("c", cancellationToken: two.Token);
        var d = context.Strings.GetAsync("d");

        one.Cancel();
        two.Cancel();

        Assert.False(await tran.ExecuteAsync()); // a command's cancellation, not the caller's: "did not commit"
        Assert.Equal(before, transport.Written); // nothing sent

        Assert.Equal(one.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await b)).CancellationToken);
        Assert.Equal(two.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await c)).CancellationToken);
        foreach (var bystander in new[] { a, d })
        {
            var ex = await Assert.ThrowsAsync<RedisException>(async () => await bystander);
            Assert.Contains("not sent", ex.Message);
            Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
        }
    }

    [Fact]
    public async Task TheExecuteTokenStopsTheWholeTransaction()
    {
        // the execute call's own token: the caller's cancellation, so ExecuteAsync throws; a command sharing that
        // token is cancelled with it, and one without a token is a bystander
        var (endpoint, transport) = await ConnectedAsync();
        var before = transport.Written;

        var tran = new RespTransactionExecutor(endpoint);
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));
        using var cts = new CancellationTokenSource();

        var shared = context.Strings.GetAsync("a", cancellationToken: cts.Token);
        var bystander = context.Strings.GetAsync("b");
        cts.Cancel();

        var thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tran.ExecuteAsync(cancellationToken: cts.Token));
        Assert.Equal(cts.Token, thrown.CancellationToken);
        Assert.Equal(before, transport.Written);

        Assert.Equal(cts.Token, (await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await shared)).CancellationToken);
        var ex = await Assert.ThrowsAsync<RedisException>(async () => await bystander);
        Assert.Equal(cts.Token, Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException).CancellationToken);
    }

    [Fact]
    public async Task TheExecuteTokenIsHonouredAfterTheConditionsAreChecked()
    {
        // the WATCH round trip is a pause; a cancellation during it releases the watches and sends nothing else
        var (endpoint, transport) = await ConnectedAsync();
        var before = transport.Written;

        var tran = new RespTransactionExecutor(endpoint);
        tran.AddCondition(Condition.KeyExists("guard"));
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));
        using var cts = new CancellationTokenSource();

        var pending = context.Strings.GetAsync("a");
        var executing = tran.ExecuteAsync(cancellationToken: cts.Token);
        await WaitFor(() => transport.Written.Length > before.Length);
        var watched = transport.Written;

        cts.Cancel();
        transport.Reply("+OK\r\n:1\r\n"); // watched, and the condition holds

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executing);
        Assert.Equal("*1|$7|UNWATCH|", transport.Written.Substring(watched.Length)); // no MULTI
        var ex = await Assert.ThrowsAsync<RedisException>(async () => await pending);
        Assert.IsAssignableFrom<OperationCanceledException>(ex.InnerException);
    }

    [Fact]
    public async Task CancellingAfterTheWriteOnlyStopsWaiting()
    {
        // once EXEC is written the server runs it: the caller can stop waiting, but the commands still get results
        var (endpoint, transport) = await ConnectedAsync();
        var before = transport.Written;

        var tran = new RespTransactionExecutor(endpoint);
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));
        using var cts = new CancellationTokenSource();

        var first = context.Strings.GetAsync("a");
        var executing = tran.ExecuteAsync(cancellationToken: cts.Token);
        Assert.Equal("*1|$5|MULTI|*2|$3|GET|$1|a|*1|$4|EXEC|", transport.Written.Substring(before.Length));

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executing);

        transport.Reply("+OK\r\n+QUEUED\r\n*1\r\n$1\r\nA\r\n");
        Assert.Equal("A", (string?)await first);
    }

    private static CommandMap RenamedTransactionCommands() => CommandMap.Create(new System.Collections.Generic.Dictionary<string, string?>
    {
        ["MULTI"] = "XMULTI",
        ["EXEC"] = "XEXEC",
        ["UNWATCH"] = "XUNWATCH",
    });

    [Fact]
    public async Task ARenamedMultiAndExecAreSentUnderTheirNewNames()
    {
        // MULTI and EXEC are written as pre-built frames rather than through the renderer, and once ignored the map
        // entirely: a server that had renamed them was sent the originals, which it refuses
        var (endpoint, transport) = await ConnectedAsync();
        var before = transport.Written;

        var tran = new RespTransactionExecutor(endpoint, new RespContext(RenamedTransactionCommands()));
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));

        var first = context.Strings.GetAsync("a");
        var executing = tran.ExecuteAsync();
        Assert.Equal("*1|$6|XMULTI|*2|$3|GET|$1|a|*1|$5|XEXEC|", transport.Written.Substring(before.Length));

        transport.Reply("+OK\r\n+QUEUED\r\n*1\r\n$1\r\nA\r\n");
        Assert.True(await executing);
        Assert.Equal("A", (string?)await first);
    }

    [Fact]
    public async Task ARenamedUnwatchIsSentUnderItsNewName()
    {
        var (endpoint, transport) = await ConnectedAsync();
        var before = transport.Written;

        var tran = new RespTransactionExecutor(endpoint, new RespContext(RenamedTransactionCommands()));
        tran.AddCondition(Condition.KeyExists("guard"));
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));

        var pending = context.Strings.GetAsync("a");
        var executing = tran.ExecuteAsync();

        var first = transport.Written.Substring(before.Length);
        transport.Reply("+OK\r\n:0\r\n"); // watched, and the key does NOT exist

        Assert.False(await executing);
        Assert.Equal("*1|$8|XUNWATCH|", transport.Written.Substring(before.Length + first.Length));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
    }

    [Fact]
    public async Task AQueuedReceiptIsNotMistakenForAResult()
    {
        // the difference from a batch, and the reason the hand-off hook earns its keep: a queued command
        // gets TWO replies, and completing it with the first would hand the caller "QUEUED"
        var (endpoint, transport) = await ConnectedAsync();
        var tran = new RespTransactionExecutor(endpoint);
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));

        var pending = context.Strings.GetAsync("a");
        var executing = tran.ExecuteAsync();

        transport.Reply("+OK\r\n+QUEUED\r\n");
        Assert.False(pending.IsCompleted); // the receipt did NOT complete it

        transport.Reply("*1\r\n$5\r\nvalue\r\n");
        Assert.True(await executing);
        Assert.Equal("value", (string?)await pending);
    }

    [Fact]
    public async Task AnAbortedTransactionReportsThatNothingRan()
    {
        // A null EXEC reply means a watched key changed: the commands did not run, which is a distinct
        // outcome from failing, and every queued command has to be told.
        //
        // TOLD BY CANCELLATION, not by a fault, and this test used to assert the opposite. The shipped
        // surface cancels - RedisTransaction calls inner.Cancel() on exactly this reply, and
        // RespMessageBase.TrySetCanceledInline exists for the case and says so - while TransactionWatchDrift
        // and the retry end-to-end tests assert OperationCanceledException against a real server. A fault
        // says the command FAILED; what happened is that it did not run.
        var (endpoint, transport) = await ConnectedAsync();
        var tran = new RespTransactionExecutor(endpoint);
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));

        var first = context.Strings.GetAsync("a");
        var second = context.Strings.GetAsync("b");
        var executing = tran.ExecuteAsync();

        transport.Reply("+OK\r\n+QUEUED\r\n+QUEUED\r\n*-1\r\n");

        Assert.False(await executing);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await second);
    }

    [Fact]
    public async Task AnAggregateResultIsDistributedWhole()
    {
        // the case that would break a hand-rolled slice: a queued LRANGE returns an aggregate of its own,
        // nested inside EXEC's array, so the elements have to be SCANNED rather than assumed to be scalars
        var (endpoint, transport) = await ConnectedAsync();
        var tran = new RespTransactionExecutor(endpoint);
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));

        var list = context.Lists.RangeAsync("k", 0, -1);
        var count = context.Strings.IncrementAsync("n");
        var executing = tran.ExecuteAsync();

        transport.Reply("+OK\r\n+QUEUED\r\n+QUEUED\r\n*2\r\n*3\r\n$1\r\nx\r\n$1\r\ny\r\n$1\r\nz\r\n:42\r\n");

        Assert.True(await executing);
        using var values = await list;
        Assert.Equal(3, values.Length);
        Assert.Equal("x", (string?)values.Span[0]);
        Assert.Equal("z", (string?)values.Span[2]);
        Assert.Equal(42, await count);
    }

    [Fact]
    public async Task TooFewResultsFailsTheCommandsThatHaveNone()
    {
        var (endpoint, transport) = await ConnectedAsync();
        var tran = new RespTransactionExecutor(endpoint);
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));

        var first = context.Strings.GetAsync("a");
        var second = context.Strings.GetAsync("b");
        var executing = tran.ExecuteAsync();

        transport.Reply("+OK\r\n+QUEUED\r\n+QUEUED\r\n*1\r\n$1\r\nA\r\n");

        await executing;
        Assert.Equal("A", (string?)await first);
        var ex = await Assert.ThrowsAsync<RedisServerException>(async () => await second);
        Assert.Contains("fewer results", ex.Message);
    }

    [Fact]
    public async Task AnAbandonedTransactionFailsEveryQueuedCommand()
    {
        var (endpoint, _) = await ConnectedAsync();
        var tran = new RespTransactionExecutor(endpoint);
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));

        var pending = context.Strings.GetAsync("a");
        tran.Abandon(new InvalidOperationException("discarded"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await pending);
    }

    [Fact]
    public async Task AnEmptyTransactionSucceedsWithoutSendingAnything()
    {
        var (endpoint, transport) = await ConnectedAsync();
        var before = transport.Written.Length;
        var tran = new RespTransactionExecutor(endpoint);

        Assert.True(await tran.ExecuteAsync());
        Assert.Equal(before, transport.Written.Length);
    }

    [Fact]
    public async Task AConditionWatchesItsKeyAndIsCheckedBeforeMultiIsSent()
    {
        // the whole of design notes 3c: with a condition this is TWO contiguous runs, because whether to
        // send the MULTI at all is not known until the check has been answered
        var (endpoint, transport) = await ConnectedAsync();
        var before = transport.Written;

        var tran = new RespTransactionExecutor(endpoint, new RespContext());
        tran.AddCondition(Condition.KeyExists("guard"));
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));

        var pending = context.Strings.GetAsync("a");
        var executing = tran.ExecuteAsync();

        // run one: the watch and its check, and NOTHING else - no MULTI yet
        var first = transport.Written.Substring(before.Length);
        Assert.Equal("*2|$5|WATCH|$5|guard|*2|$6|EXISTS|$5|guard|", first);

        transport.Reply("+OK\r\n:1\r\n"); // watched, and the key exists

        // wait for the run to be COMPLETE, not merely started: EXEC is the last thing in it, and waiting
        // for "some bytes arrived" instead read a half-written run under load and asserted against it
        await WaitFor(() => transport.Written.Contains("EXEC"));

        // run two, only now that the condition is known to hold
        var second = transport.Written.Substring(before.Length + first.Length);
        Assert.Equal("*1|$5|MULTI|*2|$3|GET|$1|a|*1|$4|EXEC|", second);

        transport.Reply("+OK\r\n+QUEUED\r\n*1\r\n$1\r\nA\r\n");
        Assert.True(await executing);
        Assert.Equal("A", (string?)(await pending).ToString());
    }

    [Fact]
    public async Task AFailedConditionSendsNoMultiAtAllAndReleasesTheWatch()
    {
        // not "sent and rolled back" - never sent. The queued commands did not run, which is a distinct
        // outcome from failing, so they complete as cancelled rather than faulted
        var (endpoint, transport) = await ConnectedAsync();
        var before = transport.Written;

        var tran = new RespTransactionExecutor(endpoint, new RespContext());
        tran.AddCondition(Condition.KeyExists("guard"));
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));

        var pending = context.Strings.GetAsync("a");
        var executing = tran.ExecuteAsync();

        var first = transport.Written.Substring(before.Length);
        transport.Reply("+OK\r\n:0\r\n"); // watched, and the key does NOT exist

        Assert.False(await executing);

        var second = transport.Written.Substring(before.Length + first.Length);
        Assert.Equal("*1|$7|UNWATCH|", second); // no MULTI, and the watch does not leak onto the connection
        Assert.DoesNotContain("MULTI", second);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending);
    }

    [Fact]
    public async Task EveryConditionIsWatchedBeforeItsOwnCheck()
    {
        // interleaved, not batched: a check that ran before its own watch reads a value the watch is not
        // yet guarding, which reopens the exact window the condition exists to close
        var (endpoint, transport) = await ConnectedAsync();
        var before = transport.Written;

        var tran = new RespTransactionExecutor(endpoint, new RespContext());
        tran.AddCondition(Condition.KeyExists("one"));
        tran.AddCondition(Condition.KeyNotExists("two"));
        var context = new RespDatabaseContext(new RespContext().WithExecutor(tran));

        _ = context.Strings.GetAsync("a");
        var executing = tran.ExecuteAsync();

        // the writes are not synchronous with the call, so wait for the last of them before reading the
        // buffer; asserting immediately measured how far the write had got rather than what order it used
        const string Watches = "*2|$5|WATCH|$3|one|*2|$6|EXISTS|$3|one|*2|$5|WATCH|$3|two|*2|$6|EXISTS|$3|two|";
        await WaitFor(() => transport.Written.Length >= before.Length + Watches.Length);
        Assert.Equal(Watches, transport.Written.Substring(before.Length));

        transport.Reply("+OK\r\n:1\r\n+OK\r\n:0\r\n"); // one exists, two does not: both hold

        // EXEC, not MULTI: the three replies below answer MULTI, the queued GET, and EXEC, so feeding them
        // while EXEC was still unwritten delivered a reply with no operation pending
        await WaitFor(() => transport.Written.Contains("EXEC"));
        transport.Reply("+OK\r\n+QUEUED\r\n*1\r\n$1\r\nA\r\n");
        Assert.True(await executing);
    }

    [Fact]
    public async Task AConditionWithNothingQueuedStillReleasesItsWatch()
    {
        // The watch is released by the EXEC, not by an UNWATCH, and that difference is not cosmetic.
        //
        // This used to short-circuit: conditions held, nothing queued, so UNWATCH and report success. That
        // skips the one thing a conditional transaction is for - the conditions holding is not the answer,
        // the server adjudicating the WATCH at EXEC is. A key that drifted after the checks passed was
        // never noticed, ExecuteAsync returned true and WasWatchConflict stayed false.
        // TransactionWatchDriftTests.WatchDrift_ConditionOnlyTransaction_Aborts asserts the EXEC reaches
        // the server for exactly this reason, and the shipped surface sends one whenever it has not
        // electively aborted. MULTI/EXEC with nothing between them is a legitimate, cheap transaction.
        var (endpoint, transport) = await ConnectedAsync();
        var before = transport.Written;

        var tran = new RespTransactionExecutor(endpoint, new RespContext());
        tran.AddCondition(Condition.KeyExists("guard"));

        var executing = tran.ExecuteAsync();
        var first = transport.Written.Substring(before.Length);
        transport.Reply("+OK\r\n:1\r\n"); // WATCH, then the condition holds

        // the MULTI/EXEC is written only once the condition's reply has been read, so wait for it to
        // appear rather than answering a run that has not been sent yet
        await WaitFor(() => transport.Written.Contains("EXEC"));
        transport.Reply("+OK\r\n*0\r\n"); // MULTI, then an EXEC that committed nothing

        Assert.True(await executing);
        Assert.Equal("*1|$5|MULTI|*1|$4|EXEC|", transport.Written.Substring(before.Length + first.Length));
    }

    private static async Task WaitFor(Func<bool> condition, int millis = 5000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > millis) Assert.Fail("condition not met within the time allowed");
            await Task.Delay(5);
        }
    }
}
