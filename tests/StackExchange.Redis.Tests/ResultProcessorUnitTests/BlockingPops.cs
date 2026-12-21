using Xunit;

namespace StackExchange.Redis.Tests.ResultProcessorUnitTests;

/// <summary>
/// <c>BLPOP</c>/<c>BRPOP</c> reply <c>[key, element]</c>, and <c>BZPOPMIN</c>/<c>BZPOPMAX</c> <c>[key, member, score]</c>;
/// both reply with a null when the wait times out.
/// </summary>
public class BlockingPops(ITestOutputHelper log) : ResultProcessorUnitTest(log)
{
    [Theory]
    [InlineData("*2\r\n$1\r\nk\r\n$5\r\nhello\r\n", "k", "hello")]
    [InlineData("*2\r\n+k\r\n:42\r\n", "k", "42")]
    public void ListPop_Valid(string resp, string key, string value)
    {
        var result = Execute(resp, Lists.BlockingPopHandler.Instance);
        Assert.Equal(key, (string?)result.Key);
        Assert.Equal(value, (string?)Assert.Single(result.Values));
    }

    [Theory]
    [InlineData("*-1\r\n")] // RESP2 timeout
    [InlineData("_\r\n")] // RESP3 timeout
    public void ListPop_TimedOut(string resp) => Assert.True(Execute(resp, Lists.BlockingPopHandler.Instance).IsNull);

    [Theory]
    [InlineData(":1\r\n")]
    [InlineData("*1\r\n$1\r\nk\r\n")]
    [InlineData("*3\r\n$1\r\nk\r\n$1\r\na\r\n$1\r\nb\r\n")]
    [InlineData("*2\r\n$1\r\nk\r\n*1\r\n$1\r\na\r\n")] // an LMPOP shape is not a BLPOP one
    public void ListPop_Invalid(string resp) => ExecuteUnexpected(resp, Lists.BlockingPopHandler.Instance);

    [Theory]
    [InlineData("*3\r\n$1\r\nk\r\n$1\r\nm\r\n$3\r\n2.5\r\n")] // RESP2: the score is a bulk string
    [InlineData("*3\r\n$1\r\nk\r\n$1\r\nm\r\n,2.5\r\n")] // RESP3: a double
    public void SortedSetPop_Valid(string resp)
    {
        var result = Execute(resp, SortedSets.BlockingPopHandler.Instance);
        Assert.Equal("k", (string?)result.Key);
        var entry = Assert.Single(result.Entries);
        Assert.Equal("m", (string?)entry.Element);
        Assert.Equal(2.5, entry.Score);
    }

    [Theory]
    [InlineData("*-1\r\n")]
    [InlineData("_\r\n")]
    public void SortedSetPop_TimedOut(string resp) => Assert.True(Execute(resp, SortedSets.BlockingPopHandler.Instance).IsNull);

    [Theory]
    [InlineData(":1\r\n")]
    [InlineData("*2\r\n$1\r\nk\r\n$1\r\nm\r\n")]
    [InlineData("*3\r\n$1\r\nk\r\n$1\r\nm\r\n$3\r\nabc\r\n")] // not a score
    public void SortedSetPop_Invalid(string resp) => ExecuteUnexpected(resp, SortedSets.BlockingPopHandler.Instance);

    [Theory]
    [InlineData("*2\r\n:1\r\n:2\r\n", 1, 2)]
    [InlineData("*2\r\n:0\r\n:0\r\n", 0, 0)]
    public void WaitAof_Valid(string resp, long local, long replicas)
    {
        var result = Execute(resp, WaitAofHandler.Instance);
        Assert.Equal(local, result.Local);
        Assert.Equal(replicas, result.Replicas);
    }

    [Theory]
    [InlineData("*1\r\n:1\r\n")]
    [InlineData("*3\r\n:1\r\n:2\r\n:3\r\n")]
    [InlineData(":1\r\n")]
    [InlineData("*-1\r\n")]
    [InlineData("*2\r\n$1\r\nx\r\n:2\r\n")]
    public void WaitAof_Invalid(string resp) => ExecuteUnexpected(resp, WaitAofHandler.Instance);
}
