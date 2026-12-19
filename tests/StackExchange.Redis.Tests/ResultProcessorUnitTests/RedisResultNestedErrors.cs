using RESPite.Messages;
using StackExchange.Redis.Protocol;
using Xunit;

namespace StackExchange.Redis.Tests.ResultProcessorUnitTests;

/// <summary>
/// An error inside an aggregate is a value of the result, not a failed reply: it reads as an error-typed
/// <see cref="RedisResult"/> element, as it did in 2.x, and only a top-level error reply throws.
/// </summary>
public class RedisResultNestedErrors(ITestOutputHelper log) : ResultProcessorUnitTest(log)
{
    [Theory]
    [InlineData("*2\r\n:1\r\n-ERR boom\r\n")]
    [InlineData("*2\r\n:1\r\n!8\r\nERR boom\r\n")] // RESP3 bulk error
    public void ErrorElementIsAValue(string resp)
    {
        var result = Execute(resp, RedisResultHandler.Instance);
        AssertOneThenError(result);

        var reader = new RespReader(System.Text.Encoding.UTF8.GetBytes(resp));
        reader.MoveNext();
        AssertOneThenError(reader.ReadRedisResult());
    }

    [Fact]
    public void NestedErrorElementIsAValue()
    {
        var result = Execute("*2\r\n*2\r\n-ERR inner\r\n:2\r\n-ERR outer\r\n", RedisResultHandler.Instance);
        var outer = (RedisResult[])result!;
        var inner = (RedisResult[])outer[0]!;
        Assert.Equal(ResultType.Error, inner[0].Resp2Type);
        Assert.Equal("ERR inner", inner[0].ToString());
        Assert.Equal(2, (long)inner[1]);
        Assert.Equal(ResultType.Error, outer[1].Resp2Type);
        Assert.Equal("ERR outer", outer[1].ToString());
    }

    [Fact]
    public void ErrorValueInAMapIsAValue()
    {
        var result = Execute("%1\r\n+k\r\n-ERR boom\r\n", RedisResultHandler.Instance);
        var map = result.ToDictionary();
        Assert.Equal(ResultType.Error, map["k"].Resp2Type);
        Assert.Equal("ERR boom", map["k"].ToString());
    }

    private static void AssertOneThenError(RedisResult result)
    {
        var elements = (RedisResult[])result!;
        Assert.Equal(2, elements.Length);
        Assert.Equal(1, (long)elements[0]);
        Assert.Equal(ResultType.Error, elements[1].Resp2Type);
        Assert.Equal("ERR boom", elements[1].ToString());
    }
}
