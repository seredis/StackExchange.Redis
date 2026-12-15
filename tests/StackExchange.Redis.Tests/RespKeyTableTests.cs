using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// The key table that cache invalidations go through, and in particular a flush racing a fill.
/// </summary>
/// <remarks>
/// A fill looks a key up without a lock, then makes the node live. If a flush removes the node between
/// the two, the fill must not revive it: no later invalidation can find a removed node, so the entry
/// would be served until it expired.
/// </remarks>
public class RespKeyTableTests
{
    private static readonly byte[] Key = Encoding.UTF8.GetBytes("key");

    [Fact]
    public void RemovedNodeIsNotRevived()
    {
        var table = new RespKeyTable();
        var before = table.GetOrAdd(Key, out var first);
        Assert.NotEqual(RespKeyTable.Invalid, first);

        // the lock-free lookup a fill makes, then a flush, then the fill carries on with what it found
        var found = table.Find(Key);
        Assert.Same(before, found);
        table.InvalidateAll();

        Assert.Equal(RespKeyTable.Invalid, found!.EnsureLive());
        Assert.Equal(RespKeyTable.Invalid, found.Generation);
    }

    [Fact]
    public void FillAfterFlushGetsTheLiveNode()
    {
        var table = new RespKeyTable();
        var before = table.GetOrAdd(Key, out _);
        table.InvalidateAll();

        var after = table.GetOrAdd(Key, out var generation);
        Assert.NotSame(before, after);
        Assert.Equal(generation, after.Generation);

        // and a later invalidation reaches it
        Assert.True(table.Invalidate(Key));
        Assert.NotEqual(generation, after.Generation);
    }

    [Fact]
    public void InvalidatedButNotRemovedNodeStillRevives()
    {
        var table = new RespKeyTable();
        var node = table.GetOrAdd(Key, out var first);
        Assert.True(table.Invalidate(Key));

        var again = table.GetOrAdd(Key, out var second);
        Assert.Same(node, again);
        Assert.NotEqual(RespKeyTable.Invalid, second);
        Assert.NotEqual(first, second);
    }

    /// <summary>
    /// Fills and flushes at once. Afterwards every key the table holds is invalidated; any generation a
    /// fill recorded that still validates belongs to a node no invalidation could reach.
    /// </summary>
    [Fact]
    public async Task NoFillSurvivesInvalidationAfterFlushRace()
    {
        const int Workers = 4, Iterations = 100_000, KeyCount = 8;
        var keys = new byte[KeyCount][];
        for (var i = 0; i < keys.Length; i++) keys[i] = Encoding.UTF8.GetBytes("key" + i);

        var table = new RespKeyTable();
        var stop = 0;
        var flusher = Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0) table.InvalidateAll();
        });

        var fills = new Task<List<(RespKeyTable.Node Node, long Generation)>>[Workers];
        for (var w = 0; w < Workers; w++)
        {
            fills[w] = Task.Run(() =>
            {
                var recorded = new List<(RespKeyTable.Node, long)>(Iterations);
                for (var i = 0; i < Iterations; i++)
                {
                    var node = table.GetOrAdd(keys[i % keys.Length], out var generation);
                    recorded.Add((node, generation));
                }

                return recorded;
            });
        }

        var results = await Task.WhenAll(fills);
        Volatile.Write(ref stop, 1);
        await flusher;

        foreach (var key in keys) table.Invalidate(key);

        var survivors = 0;
        foreach (var recorded in results)
        {
            foreach (var (node, generation) in recorded)
            {
                Assert.NotEqual(RespKeyTable.Invalid, generation);
                if (node.Generation == generation) survivors++;
            }
        }

        Assert.Equal(0, survivors);
    }
}
