using System;
using System.Linq;
using Xunit;

namespace StackExchange.Redis.Tests;

public class MoveToEndUnitTests
{
    private static string Order(RedisKey[] keys) => string.Join(",", keys.Select(k => (string?)k));

    [Theory]
    [InlineData("a", "b,c,a")]
    [InlineData("b", "a,c,b")]
    [InlineData("c", "a,b,c")]
    public void WinnerMovesToTheEnd(string winner, string expected)
    {
        RedisKey[] keys = ["a", "b", "c"];
        Assert.True(keys.MoveToEnd(winner)); // an array is a receiver, via C# 14's span conversions
        Assert.Equal(expected, Order(keys));
    }

    [Fact]
    public void RepeatedWinsServeLeastRecentlyServedFirst()
    {
        RedisKey[] keys = ["a", "b", "c"];
        keys.MoveToEnd("a");
        keys.MoveToEnd("c");
        Assert.Equal("b,a,c", Order(keys));
    }

    [Fact]
    public void ByteAndStringKeysMatch()
    {
        RedisKey[] keys = ["a", "b"];
        Assert.True(keys.MoveToEnd((RedisKey)"a"u8.ToArray()));
        Assert.Equal("b,a", Order(keys));
    }

    [Fact]
    public void MissingOrNullKeyChangesNothing()
    {
        RedisKey[] keys = ["a", "b", "c"];
        Assert.False(keys.MoveToEnd("z"));
        Assert.False(keys.MoveToEnd(ListPopResult.Null.Key)); // a timed-out pop has no key
        Assert.False(keys.MoveToEnd(default));
        Assert.Equal("a,b,c", Order(keys));
    }

    [Fact]
    public void EmptyAndDuplicates()
    {
        Assert.False(Span<RedisKey>.Empty.MoveToEnd("a"));

        RedisKey[] keys = ["a", "b", "a"];
        Assert.True(keys.MoveToEnd("a")); // the first occurrence moves
        Assert.Equal("b,a,a", Order(keys));
    }
}
