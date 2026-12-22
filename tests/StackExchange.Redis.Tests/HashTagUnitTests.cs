using System;
using System.Collections.Generic;
using System.Text;
using Xunit;

namespace StackExchange.Redis.Tests;

public class HashTagUnitTests
{
    [Fact]
    public void TestHashTagCoverage()
    {
        HashSet<string> uniques = [];
        Assert.Equal("", ServerSelectionStrategy.GetHashTag(ServerSelectionStrategy.NoSlot));
        Assert.Equal("", ServerSelectionStrategy.GetHashTag(ServerSelectionStrategy.MultipleSlots));
        Span<byte> buffer = stackalloc byte[3];
        for (int i = 0; i < ServerSelectionStrategy.TotalSlots; i++)
        {
            var tag = ServerSelectionStrategy.GetHashTag(i);
            Assert.False(string.IsNullOrEmpty(tag));
            Assert.True(uniques.Add(tag));

            var len = Encoding.ASCII.GetBytes(tag, buffer);
            var slot = ServerSelectionStrategy.GetClusterSlot(buffer.Slice(0, len));
            Assert.Equal(i, slot);
        }
        Assert.Equal(ServerSelectionStrategy.TotalSlots, uniques.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(8191)]
    [InlineData(16383)]
    public void TestCreateKeyForSlotTargetsSlot(int slot)
    {
        var key = ServerSelectionStrategy.CreateKeyForSlot(slot, "probe-id");

        Assert.Equal(slot, ServerSelectionStrategy.GetHashSlot(key));
    }

    // the cross-slot split hashes each key behind the context's prefix without composing a RedisKey (which allocates a
    // new prefix array when the key has a prefix of its own); it must agree with the composed key on every shape
    [Theory]
    [InlineData("app:")]
    [InlineData("{tenant}:")] // a tag in the prefix wins over one in the key
    [InlineData("{")] // a tag split across prefix and key
    [InlineData("{}")] // an empty tag in the prefix: the whole key is hashed
    public void PrefixedSlotMatchesTheComposedKey(string prefixText)
    {
        var prefix = Encoding.UTF8.GetBytes(prefixText);
        var longValue = new string('x', 300) + "{late}";
        RedisKey[] keys =
        [
            "plain",
            "{tag}rest",
            "x}y",
            "tag}after",
            Encoding.UTF8.GetBytes("bytes{b}"),
            ((RedisKey)"own").Prepend("inner:"), // the triple: context prefix, key prefix, value
            ((RedisKey)"{o}wn").Prepend("in{ner:"),
            ((RedisKey)"v").Prepend(Encoding.UTF8.GetBytes(new string('p', 300))), // past the stack buffer
            longValue,
            "",
        ];
        foreach (var key in keys)
        {
            var expected = ServerSelectionStrategy.GetHashSlot(RedisKey.WithPrefix(prefix, key));
            Assert.Equal(expected, ServerSelectionStrategy.GetHashSlot(prefix, in key));
        }
    }

#if NET
    [Fact]
    public void PrefixedSlotOfAPrefixedKeyDoesNotAllocate()
    {
        var prefix = Encoding.UTF8.GetBytes("app:");
        var key = ((RedisKey)"own").Prepend("inner:");
        _ = ServerSelectionStrategy.GetHashSlot(prefix, in key); // warm

        var before = GC.GetAllocatedBytesForCurrentThread();
        int slot = 0;
        for (int i = 0; i < 100; i++) slot ^= ServerSelectionStrategy.GetHashSlot(prefix, in key);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        GC.KeepAlive(slot);
    }
#endif
}
