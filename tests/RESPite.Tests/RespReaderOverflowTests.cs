using System;
using System.Text;
using RESPite.Messages;
using Xunit;

namespace RESPite.Tests;

/// <summary>
/// Length prefixes near int.MaxValue with no payload yet must report "need more data".
/// </summary>
public class RespReaderOverflowTests
{
    [Theory]
    // bulk string / bulk error / verbatim string length prefixes
    [InlineData("$2147483647\r\n")]          // int.MaxValue
    [InlineData("$2147483634\r\n")]          // just over the overflow boundary
    [InlineData("$2147483633\r\n")]          // just under the overflow boundary
    [InlineData("$1073741824\r\n")]          // 2^30
    [InlineData("!2147483647\r\n")]          // bulk error
    [InlineData("=2147483647\r\n")]          // verbatim string
    // streaming scalar continuation chunk length
    [InlineData("$?\r\n;2147483647\r\n")]
    public void HugeLengthPrefixNeedsMoreData(string header)
    {
        var bytes = Encoding.ASCII.GetBytes(header);

        RespScanState state = default;
        bool complete = state.TryRead(bytes, out _);

        Assert.False(complete, "a header without its declared payload must report need-more-data");
    }
}

/// <summary>
/// Aggregate counts are bounded the same way: a map or attribute counts pairs, and the scanner sums outstanding
/// elements across headers; neither may wrap.
/// </summary>
public class RespAggregateCountOverflowTests
{
    [Theory]
    [InlineData("%2147483647\r\n")]                  // pairs: doubled, wraps negative
    [InlineData("|1073741824\r\n")]                  // attribute pairs: 2^31 elements
    [InlineData("*2147483647\r\n*2147483647\r\n")]   // outstanding elements past int across two headers
    [InlineData("*3\r\n%2147483647\r\n")]           // wrapped child count would complete the parent early
    public void CountBeyondIntIsAProtocolFailure(string payload)
    {
        var bytes = Encoding.ASCII.GetBytes(payload + ":9\r\n:9\r\n");
        RespScanState state = default;
        Assert.Throws<InvalidOperationException>(() => state.TryRead(bytes, out _));
    }

    [Theory]
    [InlineData("%1073741823\r\n")] // the most pairs int can count as elements
    [InlineData("*2147483647\r\n")]
    public void LargestCountsNeedMoreData(string payload)
    {
        RespScanState state = default;
        Assert.False(state.TryRead(Encoding.ASCII.GetBytes(payload), out _));
    }

    [Theory]
    [InlineData("%1\r\n:1\r\n:2\r\n")]
    [InlineData("*2\r\n%1\r\n:1\r\n:2\r\n:3\r\n")]
    [InlineData("|1\r\n:1\r\n:2\r\n:3\r\n")]
    public void OrdinaryCountsStillComplete(string payload)
    {
        var bytes = Encoding.ASCII.GetBytes(payload);
        RespScanState state = default;
        Assert.True(state.TryRead(bytes, out _));
        Assert.Equal(bytes.Length, state.TotalBytes);
    }
}
