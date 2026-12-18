using System.Linq;
using System.Threading.Tasks;
using StackExchange.Redis.Availability;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// A transaction sent to a node that no longer owns its slot: each queued command is refused with MOVED (inside
/// MULTI we never follow redirects), so the server answers EXEC with EXECABORT and nothing runs. See #1520.
/// </summary>
public class TransactionMovedRetryTests(ITestOutputHelper output, SharedConnectionFixture fixture) : TestBase(output, fixture)
{
    protected override string GetConfiguration() => GetClusterConfiguration();

    [Fact]
    public async Task ExecAbortCarriesTheMoved()
    {
        await using var conn = Create();
        var muxer = (ConnectionMultiplexer)conn;
        RedisKey key = Me();
        var db = conn.GetDatabase();
        await db.StringSetAsync(key, "abc");

        PointSlotAtWrongPrimary(muxer, key);

        var tran = db.CreateTransaction();
        var set = tran.StringSetAsync(key, "def");
        var ex = await Assert.ThrowsAsync<RedisServerException>(() => tran.ExecuteAsync());
        Log(ex.ToString());
        Assert.Equal(RedisErrorKind.ExecAbort, ex.Kind);
        var moved = Assert.IsType<RedisServerException>(ex.InnerException);
        Assert.Equal(RedisErrorKind.Moved, moved.Kind);
        await Assert.ThrowsAnyAsync<RedisException>(() => set);

        var fault = new FaultContext(ex);
        Assert.True(fault.NotApplied);
        Assert.True(fault.IsMovedTransaction);

        // nothing ran; and the MOVED corrected the slot map, so the next attempt goes to the right node
        Assert.Equal("abc", (string?)await db.StringGetAsync(key));
        tran = db.CreateTransaction();
        set = tran.StringSetAsync(key, "ghi");
        Assert.True(await tran.ExecuteAsync());
        Assert.True(await set);
        Assert.Equal("ghi", (string?)await db.StringGetAsync(key));
    }

    [Fact]
    public async Task RetryTransactionFollowsTheMove()
    {
        await using var conn = Create();
        var muxer = (ConnectionMultiplexer)conn;
        RedisKey key = Me();
        var db = conn.GetDatabase();
        await db.StringSetAsync(key, "abc");

        PointSlotAtWrongPrimary(muxer, key);

        var tran = db.WithRetry().CreateTransaction();
        var len = tran.StringLengthAsync(key);
        var set = tran.StringSetAsync(key, "def");
        Assert.True(await tran.ExecuteAsync());
        Assert.Equal(3, await len);
        Assert.True(await set);
        Assert.Equal("def", (string?)await db.StringGetAsync(key));
    }

    [Fact]
    public void OtherExecAbortIsNotRetried()
    {
        // an EXECABORT with no MOVED behind it (a malformed command, say) would fail again
        var ex = new RedisServerException(RedisErrorKind.ExecAbort, CommandFlags.CommandRetryWriteLastWins, "EXECABORT Transaction discarded because of previous errors.");
        var fault = new FaultContext(ex);
        Assert.True(fault.NotApplied);
        Assert.False(fault.IsMovedTransaction);
        Assert.Equal(RetryResult.None, RetryPolicy.Default.CanRetry(fault));
    }

    // make the client believe the key's slot belongs to a primary that does not own it, as it would just after
    // a reshard it has not yet seen
    private void PointSlotAtWrongPrimary(ConnectionMultiplexer muxer, RedisKey key)
    {
        int slot = muxer.HashSlot(key);
        var owner = muxer.ServerSelectionStrategy.Select(slot, RedisCommand.SET, CommandFlags.DemandMaster, allowDisconnected: false);
        Assert.NotNull(owner);
        var wrong = muxer.GetServerSnapshot().ToArray().FirstOrDefault(s => !s.IsReplica && s.IsConnected && !Equals(s.EndPoint, owner.EndPoint));
        Assert.SkipWhen(wrong is null, "Needs a cluster with at least two primaries");
        muxer.ServerSelectionStrategy.UpdateClusterRange(slot, slot, wrong!);
        muxer.ConnectionsIfCreated!.MoveSlotForTest(slot, wrong!.EndPoint); // v4 routes by its own map first
        Log($"slot {slot}: owner {Format.ToString(owner.EndPoint)}, pointed at {Format.ToString(wrong!.EndPoint)}");
    }
}
