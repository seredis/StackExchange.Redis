using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <see cref="SparseConcurrentMap{TKey, TValue}"/>: its count is what the hot path reads instead of
/// <c>ConcurrentDictionary.IsEmpty</c>, so the count must never disagree with the entries.
/// </summary>
public class SparseConcurrentMapUnitTests
{
    [Fact]
    public void StartsEmpty()
    {
        var map = new SparseConcurrentMap<string, int>();
        Assert.True(map.IsEmpty);
        Assert.Equal(0, map.Count);
        Assert.False(map.ContainsKey("a"));
        Assert.False(map.TryGetValue("a", out _));
        Assert.Empty(map);
    }

    [Fact]
    public void ReplacingAValueDoesNotCountTwice()
    {
        var map = new SparseConcurrentMap<string, int>();
        map.Set("a", 1);
        map.Set("a", 2);
        Assert.Equal(1, map.Count);
        Assert.True(map.TryGetValue("a", out var value));
        Assert.Equal(2, value);

        Assert.True(map.TryRemove("a", out var removed));
        Assert.Equal(2, removed);
        Assert.True(map.IsEmpty);
        Assert.False(map.TryRemove("a", out _));
        Assert.Equal(0, map.Count);
    }

    [Fact]
    public void RemovingByValueKeepsAReplacementThatRacedIn()
    {
        var map = new SparseConcurrentMap<string, int>();
        map.Set("a", 1);
        map.Set("a", 2); // the refresh that raced in

        Assert.False(map.TryRemove("a", 1)); // the expiry saw the old value
        Assert.Equal(1, map.Count);
        Assert.True(map.TryRemove("a", 2));
        Assert.True(map.IsEmpty);
    }

    [Fact]
    public async Task TheCountAgreesWithTheEntriesUnderContention()
    {
        var map = new SparseConcurrentMap<int, int>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var i = 0; i < 10_000; i++)
            {
                var key = i % 16; // a few keys, so the workers collide on the same ones
                if ((i + worker) % 3 == 0) map.TryRemove(key, out _);
                else map.Set(key, i);
            }
        })));

        Assert.Equal(Enumerable.Count(map), map.Count);
        Assert.Equal(map.Count == 0, map.IsEmpty);
    }
}
