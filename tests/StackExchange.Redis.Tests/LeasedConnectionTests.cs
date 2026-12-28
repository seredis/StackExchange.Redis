using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis.Protocol;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>Leased connections (SER104) and the <c>Blocking*</c> commands built on them, against a real server.</summary>
[RunPerProtocol]
public class LeasedConnectionTests(ITestOutputHelper output, SharedConnectionFixture fixture) : TestBase(output, fixture)
{
    private ConnectionMultiplexer CreateLeasing(int maxLeased = 5, int asyncTimeout = 5000)
        => (ConnectionMultiplexer)Create(
            configuration: TestConfig.Current.PrimaryServerAndPort + ",maxLeased=" + maxLeased,
            asyncTimeout: asyncTimeout,
            shared: false);

    private static RespConnectionManager.LeasePool Pool(ConnectionMultiplexer muxer)
        => muxer.Connections.LeasePoolIfCreated(muxer.GetEndPoints().Single()) ?? throw new InvalidOperationException("No lease pool");

    [Fact]
    public async Task TheExtendingDocsExampleWorks()
    {
        await using var conn = Create(require: RedisFeatures.v6_2_0);
        var db = conn.GetDatabaseContext().AppendKeyPrefix(Me() + ":");
        RedisKey src = "{q}src", dst = "{q}dst";
        await db.Keys.DeleteAsync([src, dst]);
        var group = new LeaseDocGroup((RespContext)db);

        Assert.True((await group.BlockingTakeAsync(src, dst, TimeSpan.FromMilliseconds(200))).IsNull); // 0.2, not 0 (for ever)

        var pending = group.BlockingTakeAsync(src, dst, TimeSpan.FromSeconds(10));
        await db.Lists.RightPushAsync(src, "x");
        Assert.Equal("x", (string?)await pending);
        Assert.Equal("x", (string?)await db.Lists.LeftPopAsync(dst)); // the prefix applied to both keys
    }

    [Fact]
    public async Task BlockingLeftPopWaitsForAPushWithoutJammingTheSharedConnection()
    {
        await using var muxer = CreateLeasing();
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await db.Keys.DeleteAsync(key);

        var pop = db.Lists.BlockingLeftPopAsync([key], TimeSpan.FromSeconds(10)).AsTask();
        await Task.Delay(200);
        Assert.False(pop.IsCompleted);

        // the shared connection is not the one blocked
        var watch = Stopwatch.StartNew();
        await db.Strings.SetAsync(Me() + ":other", "x");
        Assert.True(watch.ElapsedMilliseconds < 1000, $"shared connection took {watch.ElapsedMilliseconds}ms");

        await db.Lists.RightPushAsync(key, "hello");
        var result = await pop;
        Assert.Equal(key, result.Key);
        Assert.Equal("hello", Assert.Single(result.Values));

        var pool = Pool(muxer);
        Assert.Equal(0, pool.InUse);
        Assert.Equal(1, pool.Idle);
    }

    [Fact]
    public async Task BlockingPopTimesOutAsNull()
    {
        await using var muxer = CreateLeasing();
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await db.Keys.DeleteAsync(key);

        var result = await db.Lists.BlockingRightPopAsync([key], TimeSpan.FromMilliseconds(100));
        Assert.True(result.IsNull);

        // and the connection is clean, so it is reused
        await db.Lists.RightPushAsync(key, "a");
        result = await db.Lists.BlockingRightPopAsync([key], TimeSpan.FromSeconds(1));
        Assert.Equal("a", Assert.Single(result.Values));
        Assert.Equal(1, Pool(muxer).Idle);
    }

    [Fact]
    public async Task CommandsOnALeaseAreNotTimedOutByTheClient()
    {
        // AsyncTimeout is far shorter than the block: only acquisition is bounded by it, never the command
        await using var muxer = CreateLeasing(asyncTimeout: 300);
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await db.Keys.DeleteAsync(key);

        var watch = Stopwatch.StartNew();
        var result = await db.Lists.BlockingLeftPopAsync([key], TimeSpan.FromSeconds(2));
        Assert.True(result.IsNull);
        Assert.True(watch.ElapsedMilliseconds >= 1500, $"returned after {watch.ElapsedMilliseconds}ms");

        // and the same through a lease the caller holds, behind a block on the same socket
        await using var lease = await db.LeaseConnectionAsync(key);
        var blocked = lease.Database.Lists.BlockingLeftPopAsync([key], TimeSpan.FromSeconds(1)).AsTask();
        var queued = lease.Database.Strings.GetAsync(key).AsTask(); // waits behind the BLPOP, past AsyncTimeout
        Assert.True((await blocked).IsNull);
        Assert.True((await queued).IsNull);
    }

    [Fact]
    public async Task CancellingABlockedCommandUnblocksAndPoolsTheConnection()
    {
        await using var muxer = CreateLeasing();
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await db.Keys.DeleteAsync(key);

        // warm the pool, so the cancellation below lands on a command in flight rather than on a dial
        await db.Lists.BlockingLeftPopAsync([key], TimeSpan.FromMilliseconds(10));
        var pool = Pool(muxer);
        Assert.Equal(1, pool.Idle);

        using var cts = new CancellationTokenSource();
        var pop = db.Lists.BlockingLeftPopAsync([key], Timeout.InfiniteTimeSpan, cancellationToken: cts.Token).AsTask();
        var held = Environment.TickCount + 5000;
        while (pool.InUse == 0 && Environment.TickCount < held) await Task.Delay(10);
        Assert.Equal(1, pool.InUse);
        await Task.Delay(200); // written and blocking on the server
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pop);

        var deadline = Environment.TickCount + 5000;
        while (pool.InUse != 0 && Environment.TickCount < deadline) await Task.Delay(10);
        Assert.Equal(0, pool.InUse);
        Assert.Equal(1, pool.Idle); // CLIENT UNBLOCK released it: pooled, not closed

        // and nothing was popped by the cancelled call
        await db.Lists.RightPushAsync(key, "kept");
        Assert.Equal("kept", (string?)await db.Lists.LeftPopAsync(key));
    }

    [Fact]
    public async Task TheCapIsPerServerAndNamedWhenExhausted()
    {
        await using var muxer = CreateLeasing(maxLeased: 1);
        var db = muxer.GetDatabaseContext();

        await using (var held = await db.LeaseConnectionAsync(Me()))
        {
            var ex = await Assert.ThrowsAsync<RedisTimeoutException>(async () => await db.LeaseConnectionAsync(Me(), timeout: TimeSpan.FromMilliseconds(100)));
            Log(ex.Message);
            Assert.Contains("MaxLeasedConnections", ex.Message);
            Assert.Contains("maxLeased=1", ex.Message);
            Assert.Contains("1 of 1", ex.Message);
        }

        // released: available again
        await using var next = await db.LeaseConnectionAsync(Me(), timeout: TimeSpan.FromMilliseconds(500));
        Assert.Equal(1, Pool(muxer).InUse);
    }

    [Fact]
    public async Task ZeroTurnsLeasingOff()
    {
        await using var muxer = CreateLeasing(maxLeased: 0);
        var db = muxer.GetDatabaseContext();
        var ex = await Assert.ThrowsAsync<RedisTimeoutException>(async () => await db.Lists.BlockingLeftPopAsync([Me()], TimeSpan.FromSeconds(1)));
        Assert.Contains("is 0", ex.Message);
    }

    [Fact]
    public async Task ALeaseSendsOnItsOwnConnection()
    {
        await using var muxer = CreateLeasing();
        var db = muxer.GetDatabaseContext();
        var sharedId = (long)await db.Raw.SendAsync<long>($"{RedisCommand.CLIENT}{(RedisValue)"ID"}");

        await using var lease = await db.LeaseConnectionAsync(Me());
        var leasedId = await lease.Database.Raw.SendAsync<long>($"{RedisCommand.CLIENT}{(RedisValue)"ID"}");
        var again = await lease.Server.Raw.SendAsync<long>($"{RedisCommand.CLIENT}{(RedisValue)"ID"}");
        Assert.NotEqual(sharedId, leasedId);
        Assert.Equal(leasedId, again);

        // WAIT counts this connection's writes; the standalone primary has a replica, so expect at most one
        await lease.Database.Strings.SetAsync(Me(), "x");
        var acked = await lease.WaitAsync(1, TimeSpan.FromSeconds(2));
        Assert.InRange(acked, 0, 1);
    }

    [Fact]
    public async Task ALeaseKeepsItsDatabaseAndSelectsOthers()
    {
        await using var muxer = CreateLeasing();
        var db = muxer.GetDatabaseContext().WithDatabase(3);
        RedisKey key = Me();
        await db.Strings.SetAsync(key, "three");

        await using var lease = await db.LeaseConnectionAsync(key);
        Assert.Equal("three", (string?)await lease.Database.Strings.GetAsync(key));
        Assert.Null((string?)await lease.GetDatabaseContext(4).Strings.GetAsync(key));
        Assert.Equal("three", (string?)await lease.Database.Strings.GetAsync(key));
    }

    /// <summary>
    /// A pooled connection keeps whatever database its last lease left it on; the next lease must not assume the
    /// default. The database is tracked on the connection, and each command compares against it.
    /// </summary>
    [Fact]
    public async Task AReusedConnectionIsNotAssumedToBeOnTheDefaultDatabase()
    {
        await using var muxer = CreateLeasing(maxLeased: 1); // one slot: the second lease must reuse the connection
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await db.Strings.SetAsync(key, "default");
        await db.WithDatabase(4).Strings.SetAsync(key, "four");

        long firstId;
        await using (var first = await db.LeaseConnectionAsync(key))
        {
            firstId = await first.Database.Raw.SendAsync<long>($"{RedisCommand.CLIENT}{(RedisValue)"ID"}");
            Assert.Equal("four", (string?)await first.GetDatabaseContext(4).Strings.GetAsync(key)); // leaves it on 4
        }

        await using var second = await db.LeaseConnectionAsync(key);
        Assert.Equal(firstId, await second.Server.Raw.SendAsync<long>($"{RedisCommand.CLIENT}{(RedisValue)"ID"}")); // reused
        Assert.Equal("default", (string?)await second.Database.Strings.GetAsync(key)); // SELECTed back
        Assert.Equal("four", (string?)await second.GetDatabaseContext(4).Strings.GetAsync(key));

        // and a lease taken FOR database 4 on a connection left elsewhere
        await second.DisposeAsync();
        await using var third = await db.WithDatabase(4).LeaseConnectionAsync(key);
        Assert.Equal("four", (string?)await third.Database.Strings.GetAsync(key));
    }

    /// <summary>
    /// Re-authentication reaches a lease that is blocked: the server will not run a command from a blocked client, so the
    /// AUTH runs as soon as the pop returns, before anything the caller sends next. Observed by changing USER, which
    /// <c>ACL WHOAMI</c> reports.
    /// </summary>
    [Fact]
    public async Task ABlockedLeaseIsReauthenticatedWhenItsBlockEnds()
    {
        await using var muxer = CreateLeasing();
        var db = muxer.GetDatabaseContext();
        if (muxer.GetServer(muxer.GetEndPoints().Single()).Version < RedisFeatures.v6_0_0) Assert.Skip("ACL needs 6.0");
        var user = "lease-reauth-" + Guid.NewGuid().ToString("N").Substring(0, 8);
        const string password = "lease-reauth-pw";
        var admin = db.Raw;
        await admin.SendAsync<RedisValue>($"{LeaseDocCommands.Acl}{(RedisValue)"SETUSER"}{(RedisValue)user}{(RedisValue)"on"}{(RedisValue)(">" + password)}{(RedisValue)"~*"}{(RedisValue)"&*"}{(RedisValue)"+@all"}");
        try
        {
            RedisKey key = Me();
            await db.Keys.DeleteAsync(key);
            await using var lease = await db.LeaseConnectionAsync(key);
            var popping = lease.Database.Lists.BlockingLeftPopAsync([key], TimeSpan.FromSeconds(10));
            await Task.Delay(200); // in the block

            muxer.RawConfig.User = user;
            muxer.RawConfig.Password = password;
            await muxer.ReauthenticateAsync(); // returns without waiting for the blocked lease

            await db.Lists.RightPushAsync(key, "x");
            Assert.Equal("x", (string?)(await popping).Values.Single());
            Assert.Equal(user, (string?)await lease.Server.Raw.SendAsync<RedisValue>($"{LeaseDocCommands.Acl}{(RedisValue)"WHOAMI"}"));
        }
        finally
        {
            await admin.SendAsync<RedisValue>($"{LeaseDocCommands.Acl}{(RedisValue)"DELUSER"}{(RedisValue)user}");
        }
    }

    // a lease used for ordinary traffic, not blocking: everything except redirects and the client-side cache should work

    [Fact]
    public async Task OnALeaseFireAndForgetIsSentAndTheConnectionStaysReusable()
    {
        await using var muxer = CreateLeasing(maxLeased: 1);
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await db.Keys.DeleteAsync(key);

        long id;
        await using (var lease = await db.LeaseConnectionAsync(key))
        {
            id = await lease.Server.Raw.SendAsync<long>($"{RedisCommand.CLIENT}{(RedisValue)"ID"}");
            for (var i = 0; i < 100; i++) await lease.Database.Strings.IncrementAsync(key, flags: CommandFlags.FireAndForget);
            Assert.Equal(100, (long)await lease.Database.Strings.GetAsync(key)); // in order behind the 100
        }

        // F+F replies drained: the connection went back to the pool and is reused cleanly
        await using var again = await db.LeaseConnectionAsync(key);
        Assert.Equal(id, await again.Server.Raw.SendAsync<long>($"{RedisCommand.CLIENT}{(RedisValue)"ID"}"));
        Assert.Equal(100, (long)await again.Database.Strings.GetAsync(key));
    }

    [Fact]
    public async Task OnALeaseFireAndForgetJustBeforeDisposeIsNotLost()
    {
        await using var muxer = CreateLeasing(maxLeased: 1);
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await db.Keys.DeleteAsync(key);

        await using (var lease = await db.LeaseConnectionAsync(key))
        {
            for (var i = 0; i < 1000; i++) await lease.Database.Strings.IncrementAsync(key, flags: CommandFlags.FireAndForget);
        } // disposed with replies still outstanding: drained, not dropped

        Assert.Equal(1000, (long)await db.Strings.GetAsync(key));
        Assert.Equal(1, Pool(muxer).Idle);
    }

    [Fact]
    public async Task OnALeaseBatchesWork()
    {
        await using var muxer = CreateLeasing();
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await db.Keys.DeleteAsync(key);

        await using var lease = await db.LeaseConnectionAsync(key);
        var batch = lease.Database.BeginBatch();
        var a = batch.Strings.IncrementAsync(key);
        var b = batch.Strings.IncrementAsync(key);
        await batch.ExecuteAsync();
        Assert.Equal(1, await a);
        Assert.Equal(2, await b);
        Assert.Equal(2, (long)await lease.Database.Strings.GetAsync(key));
    }

    [Fact]
    public async Task OnALeaseTransactionsWorkIncludingConditions()
    {
        await using var muxer = CreateLeasing();
        var db = muxer.GetDatabaseContext().AppendKeyPrefix(Me() + ":");
        RedisKey key = "k";
        await db.Keys.DeleteAsync(key);

        await using var lease = await db.LeaseConnectionAsync(key);

        var tran = lease.Database.BeginTransaction();
        tran.AddCondition(Condition.KeyNotExists(key));
        var set = tran.Strings.SetAsync(key, "1");
        Assert.True(await tran.ExecuteAsync());
        Assert.True(await set);

        var conflicted = lease.Database.BeginTransaction();
        conflicted.AddCondition(Condition.KeyNotExists(key)); // now false
        _ = conflicted.Strings.SetAsync(key, "2");
        Assert.False(await conflicted.ExecuteAsync());
        Assert.Equal("1", (string?)await lease.Database.Strings.GetAsync(key));
        Assert.Equal("1", (string?)await db.Strings.GetAsync(key)); // the prefix applied inside the transaction too
    }

    /// <summary>Bad arguments are refused before anything is rendered or leased: no buffer stranded, no slot taken.</summary>
    [Fact]
    public async Task ABlockingCallWithBadArgumentsTakesNoLease()
    {
        await using var muxer = CreateLeasing();
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await (await db.LeaseConnectionAsync(key)).DisposeAsync(); // the pool exists, with one idle connection

        var ff = CommandFlags.FireAndForget;
        Assert.Throws<ArgumentException>(() => { _ = db.Lists.BlockingLeftPopAsync([key], TimeSpan.FromSeconds(1), ff); });
        Assert.Throws<ArgumentException>(() => { _ = db.Lists.BlockingLeftPopAsync([key], 2, TimeSpan.FromSeconds(1), ff); });
        Assert.Throws<ArgumentException>(() => { _ = db.Lists.BlockingMoveAsync(key, key, ListSide.Left, ListSide.Right, TimeSpan.FromSeconds(1), ff); });
        Assert.Throws<ArgumentException>(() => { _ = db.SortedSets.BlockingPopAsync([key], TimeSpan.FromSeconds(1), flags: ff); });
        Assert.Throws<ArgumentException>(() => { _ = db.Streams.BlockingReadAsync(key, "0-0", TimeSpan.FromSeconds(1), flags: ff); });

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = db.Lists.BlockingLeftPopAsync([key], TimeSpan.FromSeconds(-2)); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = db.Streams.BlockingReadAsync(key, "0-0", TimeSpan.FromSeconds(-2)); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = db.Lists.BlockingMoveAsync(key, key, (ListSide)42, ListSide.Right, TimeSpan.FromSeconds(1)); });
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = db.Lists.BlockingLeftPopAsync([], TimeSpan.FromSeconds(1)); });

        var pool = Pool(muxer);
        Assert.Equal(0, pool.InUse);
        Assert.Equal(1, pool.Idle);
    }

    [Fact]
    public async Task ALeaseFromALeaseIsTheSameConnectionAndOwnsNothing()
    {
        await using var muxer = CreateLeasing(maxLeased: 1);
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await db.Keys.DeleteAsync(key);

        await using var lease = await db.LeaseConnectionAsync(key);

        // a blocking command on the lease's own context: no second slot (the cap is 1), and the lease survives it
        await db.Lists.RightPushAsync(key, "a");
        var popped = await lease.Database.Lists.BlockingLeftPopAsync([key], TimeSpan.FromSeconds(1));
        Assert.Equal("a", Assert.Single(popped.Values));
        Assert.Equal(1, Pool(muxer).InUse);
        await lease.Database.Strings.SetAsync(key.Append(":after"), "still usable");
    }

    [Fact]
    public async Task AnUndisposedLeaseIsReclaimedByTheHeartbeat()
    {
        await using var muxer = CreateLeasing(maxLeased: 1);
        await LeaseAndDropAsync(muxer, Me());
        var pool = Pool(muxer);
        Assert.Equal(1, pool.InUse);

        // over time, not in a tight loop: under load, a send that is still completing can hold the lease for a moment
        for (var i = 0; i < 100 && pool.Leaked == 0; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            muxer.Connections.OnHeartbeat();
            if (pool.Leaked == 0) await Task.Delay(50);
        }

        Assert.Equal(1, pool.Leaked);
        Assert.Equal(0, pool.InUse);
        Assert.Equal(0, pool.Idle); // closed, not pooled: what it was left doing is unknown

        [MethodImpl(MethodImplOptions.NoInlining)]
        static async Task LeaseAndDropAsync(ConnectionMultiplexer muxer, string key)
        {
            var lease = await muxer.GetDatabaseContext().LeaseConnectionAsync(key);
            await lease.Database.Strings.SetAsync(key, "x");
        }
    }

    [Fact]
    public async Task APrefixedContextLeasesWithItsPrefix()
    {
        await using var muxer = CreateLeasing();
        var raw = muxer.GetDatabaseContext();
        RedisKey prefix = Me() + ":p:";
        var db = raw.AppendKeyPrefix(prefix);
        await raw.Keys.DeleteAsync(prefix.Append("q"));

        await db.Lists.RightPushAsync("q", "via-prefix");
        var popped = await db.Lists.BlockingLeftPopAsync(["q"], TimeSpan.FromSeconds(1));
        Assert.Equal("via-prefix", Assert.Single(popped.Values));

        // the key the server names comes back as the caller named it: the prefix is the context's business, not theirs
        Assert.Equal("q", (string?)popped.Key);
        await db.Lists.RightPushAsync("q", "again");
        Assert.Equal("q", (string?)(await db.Lists.LeftPopAsync(["q"], 1)).Key);
        await db.SortedSets.AddAsync("z", [new SortedSetEntry("m", 1)]);
        Assert.Equal("z", (string?)(await db.SortedSets.BlockingPopAsync(["z"], TimeSpan.FromSeconds(1))).Key);

        await using var lease = await db.LeaseConnectionAsync("q");
        await lease.Database.Strings.SetAsync("q", "leased");
        Assert.Equal("leased", (string?)await raw.Strings.GetAsync(prefix.Append("q")));
    }

    [Fact]
    public async Task OneWorkerTakesFromSeveralSourcesAndKnowsWhichAnswered()
    {
        // BLPOP a b c: one waiting call, one socket, several queues; the reply names the key that answered,
        // as the caller named it (the prefix removed). Hash-tagged so the keys share a slot on a cluster too.
        await using var muxer = CreateLeasing();
        var raw = muxer.GetDatabaseContext();
        RedisKey prefix = Me() + ":";
        var db = raw.AppendKeyPrefix(prefix);
        RedisKey[] lists = ["{w}:high", "{w}:normal", "{w}:low"], sets = ["{w}:z1", "{w}:z2"], streams = ["{w}:s1", "{w}:s2"];
        foreach (var key in (RedisKey[])[.. lists, .. sets, .. streams]) await db.Keys.DeleteAsync(key);

        // only one source has anything: that is the one named
        await db.Lists.RightPushAsync(lists[1], "n1");
        var popped = await db.Lists.BlockingLeftPopAsync(lists, TimeSpan.FromSeconds(1));
        Assert.Equal(lists[1], popped.Key);
        Assert.Equal("n1", Assert.Single(popped.Values));

        // several have something: the first in the order given wins, one item at a time
        await db.Lists.RightPushAsync(lists[2], "l1");
        await db.Lists.RightPushAsync(lists[0], "h1");
        popped = await db.Lists.BlockingRightPopAsync(lists, TimeSpan.FromSeconds(1));
        Assert.Equal(lists[0], popped.Key);
        Assert.Equal("h1", Assert.Single(popped.Values));
        popped = await db.Lists.BlockingLeftPopAsync(lists, TimeSpan.FromSeconds(1));
        Assert.Equal(lists[2], popped.Key);

        // a waiting call is answered by whichever source is pushed to first
        var waiting = db.Lists.BlockingLeftPopAsync(lists, TimeSpan.FromSeconds(10)).AsTask();
        await Task.Delay(100);
        await db.Lists.RightPushAsync(lists[2], "late");
        popped = await waiting;
        Assert.Equal(lists[2], popped.Key);
        Assert.Equal("late", Assert.Single(popped.Values));

        await db.SortedSets.AddAsync(sets[1], [new SortedSetEntry("m", 1)]);
        var member = await db.SortedSets.BlockingPopAsync(sets, TimeSpan.FromSeconds(1));
        Assert.Equal(sets[1], member.Key);
        Assert.Equal("m", (string?)Assert.Single(member.Entries).Element);

        // streams report every source that had entries, each by name
        await db.Streams.AddAsync(streams[1], "f", "v");
        using var read = await db.Streams.BlockingReadAsync([new StreamPosition(streams[0], "0-0"), new StreamPosition(streams[1], "0-0")], TimeSpan.FromSeconds(1));
        var stream = Assert.Single(read.ToArray());
        Assert.Equal(streams[1], stream.Key);
        Assert.Single(stream.Entries);
    }

    [Fact]
    public async Task OnAClusterTheLeaseIsTakenOnTheKeysPrimary()
    {
        Skip.IfNoCluster();
        await using var muxer = (ConnectionMultiplexer)Create(configuration: GetClusterConfiguration(), shared: false);
        var db = muxer.GetDatabaseContext();

        // keys in several slots, so that more than one primary is involved
        for (var i = 0; i < 4; i++)
        {
            RedisKey key = Me() + ":" + i;
            await db.Keys.DeleteAsync(key);
            await db.Lists.RightPushAsync(key, "v" + i);

            var popped = await db.Lists.BlockingLeftPopAsync([key], TimeSpan.FromSeconds(1)); // a MOVED here would throw
            Assert.Equal("v" + i, (string?)Assert.Single(popped.Values));

            await using var lease = await db.LeaseConnectionAsync(key);
            Assert.Equal(muxer.GetServer(key).EndPoint, lease.EndPoint);
        }
    }

    [Fact]
    public async Task OnAClusterKeysInSeveralSlotsAreRefusedBeforeALeaseIsTaken()
    {
        Skip.IfNoCluster();
        await using var muxer = (ConnectionMultiplexer)Create(configuration: GetClusterConfiguration(), shared: false);
        var db = muxer.GetDatabaseContext();
        RedisKey a = Me() + ":a", b = Me() + ":b";
        Assert.NotEqual(muxer.HashSlot(a), muxer.HashSlot(b));

        // the same refusal, and the same message, as any other multi-key command
        var expected = (await Assert.ThrowsAsync<RedisCommandException>(async () => await db.Sets.MoveAsync(a, b, "m"))).Message;
        Assert.Equal(expected, (await Assert.ThrowsAsync<RedisCommandException>(async () => await db.Lists.BlockingLeftPopAsync([a, b], TimeSpan.FromSeconds(1)))).Message);
        Assert.Equal(expected, (await Assert.ThrowsAsync<RedisCommandException>(async () => await db.Lists.BlockingRightPopAsync([a, b], 2, TimeSpan.FromSeconds(1)))).Message);
        Assert.Equal(expected, (await Assert.ThrowsAsync<RedisCommandException>(async () => await db.SortedSets.BlockingPopAsync([a, b], TimeSpan.FromSeconds(1)))).Message);
        Assert.Equal(expected, (await Assert.ThrowsAsync<RedisCommandException>(async () => await db.Streams.BlockingReadAsync([new StreamPosition(a, "0-0"), new StreamPosition(b, "0-0")], TimeSpan.FromSeconds(1)))).Message);

        // ...and a hash tag puts them in one slot, which works
        RedisKey ta = "{" + Me() + "}:a", tb = "{" + Me() + "}:b";
        await db.Keys.DeleteAsync([ta, tb]);
        await db.Lists.RightPushAsync(tb, "v");
        var popped = await db.Lists.BlockingLeftPopAsync([ta, tb], TimeSpan.FromSeconds(1));
        Assert.Equal(tb, popped.Key);
    }

    [Fact]
    public async Task ADisposedLeaseRefusesToSend()
    {
        await using var muxer = CreateLeasing();
        var lease = await muxer.GetDatabaseContext().LeaseConnectionAsync(Me());
        var kept = lease.Database;
        await lease.DisposeAsync();
        await lease.DisposeAsync(); // idempotent

        Assert.Throws<ObjectDisposedException>(() => lease.Database);
        var ex = await Assert.ThrowsAsync<RedisConnectionException>(async () => await kept.Strings.GetAsync(Me()));
        Assert.Contains("lease was disposed", ex.Message);
        Assert.Equal(1, Pool(muxer).Idle); // the connection itself went back to the pool
    }

    [Fact]
    public async Task BlockingCommandsAreRefusedByBatches()
    {
        await using var muxer = CreateLeasing();
        using var batch = muxer.GetDatabaseContext().BeginBatch();
        await Assert.ThrowsAsync<NotSupportedException>(async () => await batch.Context.Lists.BlockingLeftPopAsync([Me()], TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task SynchronousCallersAreServed()
    {
        await using var muxer = CreateLeasing();
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await db.Keys.DeleteAsync(key);
        await db.Lists.RightPushAsync(key, "sync");

        var pending = db.Blocking().Lists.BlockingLeftPopAsync([key], TimeSpan.FromSeconds(1));
        Assert.True(pending.IsCompleted);
        Assert.Equal("sync", Assert.Single(pending.Result.Values));
    }

    [Fact]
    public async Task BlockingSortedSetPops()
    {
        await using var muxer = CreateLeasing();
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await db.Keys.DeleteAsync(key);

        var pop = db.SortedSets.BlockingPopAsync([key], TimeSpan.FromSeconds(10), Order.Descending).AsTask();
        await Task.Delay(100);
        await db.SortedSets.AddAsync(key, [new SortedSetEntry("low", 1), new SortedSetEntry("high", 2)]);
        var result = await pop;
        Assert.Equal(key, result.Key);
        var entry = Assert.Single(result.Entries);
        Assert.Equal("high", entry.Element);
        Assert.Equal(2, entry.Score);

        Assert.True((await db.SortedSets.BlockingPopAsync([key.Append(":none")], TimeSpan.FromMilliseconds(100))).IsNull);
    }

    [Fact]
    public async Task BlockingMultiPops()
    {
        await using var muxer = (ConnectionMultiplexer)Create(require: RedisFeatures.v7_0_0_rc1, shared: false);
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await db.Keys.DeleteAsync(key);
        await db.Lists.RightPushAsync(key, ["a", "b", "c"]);

        var lists = await db.Lists.BlockingRightPopAsync([key], 2, TimeSpan.FromSeconds(1));
        Assert.Equal(["c", "b"], lists.Values.Select(v => (string?)v));

        await db.SortedSets.AddAsync(key.Append(":z"), [new SortedSetEntry("x", 1), new SortedSetEntry("y", 2)]);
        var sets = await db.SortedSets.BlockingPopAsync([key.Append(":z")], 5, TimeSpan.FromSeconds(1));
        Assert.Equal(["x", "y"], sets.Entries.Select(e => (string?)e.Element));
    }

    [Fact]
    public async Task BlockingMoveWaitsForASource()
    {
        await using var muxer = CreateLeasing();
        var db = muxer.GetDatabaseContext();
        RedisKey from = Me() + ":from", to = Me() + ":to";
        await db.Keys.DeleteAsync([from, to]);

        var move = db.Lists.BlockingMoveAsync(from, to, ListSide.Left, ListSide.Right, TimeSpan.FromSeconds(10)).AsTask();
        await Task.Delay(100);
        await db.Lists.RightPushAsync(from, "moved");
        Assert.Equal("moved", (string?)await move);
        Assert.Equal("moved", (string?)await db.Lists.GetByIndexAsync(to, 0));

        Assert.True((await db.Lists.BlockingMoveAsync(from, to, ListSide.Left, ListSide.Right, TimeSpan.FromMilliseconds(100))).IsNull);
    }

    [Fact]
    public async Task BlockingStreamReadSeesNewEntries()
    {
        await using var muxer = CreateLeasing();
        var db = muxer.GetDatabaseContext();
        RedisKey key = Me();
        await db.Keys.DeleteAsync(key);
        var before = await db.Streams.AddAsync(key, "f", "before");

        // read from the last entry's id rather than "$": with "$", an XADD that reached the server before the
        // leased connection had dialled and sent the XREAD would be in the past, and the read would never see it
        var read = db.Streams.BlockingReadAsync(key, before, TimeSpan.FromSeconds(10)).AsTask();
        await Task.Delay(100);
        await db.Streams.AddAsync(key, "f", "after");
        using (var reply = await read)
        {
            var entry = Assert.Single(reply.ToArray());
            Assert.Equal("after", (string?)entry["f"]);
        }

        using var empty = await db.Streams.BlockingReadAsync(key, StreamPosition.NewMessages, TimeSpan.FromMilliseconds(100));
        Assert.Empty(empty.ToArray());
    }
}

/// <summary>The extension-author shape from docs/Extending.md ("Blocking commands"), kept compiling and working here.</summary>
public readonly struct LeaseDocGroup(RespContext context)
{
    public RespContext Context { get; } = context;

    public async ValueTask<RedisValue> BlockingTakeAsync(RedisKey source, RedisKey destination, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        await using var lease = await new RespDatabaseContext(Context).LeaseConnectionAsync(source, cancellationToken: cancellationToken);
        return await ((RespContext)lease.Database).SendAsync<RedisValue>(
            $"{LeaseDocCommands.BlMove}{source}{destination}{LeaseDocCommands.RightLeft}{timeout:sblock}", cancellationToken: cancellationToken);
    }
}

internal static partial class LeaseDocCommands
{
    [Resp("BLMOVE")]
    internal static partial RespCommand BlMove { get; }

    [Resp("ACL")]
    internal static partial RespCommand Acl { get; }

    [Resp("RIGHT", "LEFT")]
    internal static partial RespFragment RightLeft { get; }
}
