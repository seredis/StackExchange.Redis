using System;
using System.Buffers;
using System.Text;
using Pipelines.Sockets.Unofficial.Arenas;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// An aggregate's declared count is not taken on trust: nothing is allocated from it until the buffer holds enough bytes to
/// contain that many elements (each at least <see cref="PhysicalConnection.MinElementBytes"/>).
/// </summary>
public class AggregateEvidenceTests
{
    private static RawResult Parse(string payload, out long consumed)
    {
        var buffer = new ReadOnlySequence<byte>(Encoding.ASCII.GetBytes(payload));
        var arena = new Arena<RawResult>(); // not disposed: the result points into it
        var reader = new BufferReader(buffer);
        var result = PhysicalConnection.TryParseResult(true, arena, buffer, ref reader, false, null);
        consumed = reader.TotalConsumed;
        return result;
    }

    [Theory]
    [InlineData("*2147483647\r\n")] // int.MaxValue elements claimed by a 13-byte header
    [InlineData("*2147483647\r\n_\r\n_\r\n")]
    [InlineData("%1000000000\r\n")] // a map counts pairs
    [InlineData("~100000000\r\n")]
    [InlineData(">100000000\r\n")]
    [InlineData("*3\r\n_\r\n_\r\n")] // 6 bytes cannot hold 3 elements
    [InlineData("%2\r\n_\r\n_\r\n_\r\n")] // 9 bytes cannot hold 2 pairs
    public void ClaimWithoutTheBytesIsIncomplete(string payload)
    {
#if NET
        long before = GC.GetAllocatedBytesForCurrentThread();
#endif
        Assert.False(Parse(payload, out _).HasValue);
#if NET
        // the claim alone must not drive allocation; without the check, the first case allocates for minutes
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1024 * 1024);
#endif
    }

    [Theory]
    [InlineData("*3000000000\r\n")]
    [InlineData("%1073741824\r\n")] // 2^31 elements once counted as pairs
    [InlineData("$2147483648\r\n")] // a bulk string longer than any buffer; parsed here with no MaxReplySize
    [InlineData("$9223372036854775807\r\n")]
    public void CountBeyondWhatCanBeHeldIsAProtocolFailure(string payload)
    {
        var ex = Assert.Throws<RedisConnectionException>(() => Parse(payload, out _));
        Assert.Equal(ConnectionFailureType.ProtocolFailure, ex.FailureType);
    }

    // A chain of nested claims, each claiming every element the bytes after it could hold: judged level by level, every
    // claim passes, and the chain allocates (depth x bytes / 3) elements from a reply of `bytes`. The budget is per reply.
    [Theory]
    [InlineData(300, 300_000)]
    [InlineData(50, 1_000_000)]
    public void NestedClaimsShareOneBudget(int depth, int padding)
    {
        var tail = new StringBuilder();
        for (int i = 0; i < padding / 3; i++) tail.Append("+\r\n");
        var payload = tail.ToString();
        for (int i = 0; i < depth; i++)
        {
            payload = "*" + (payload.Length / 3) + "\r\n" + payload; // exactly what the bytes after this header could hold
        }
#if NET
        long before = GC.GetAllocatedBytesForCurrentThread();
#endif
        Assert.False(Parse(payload, out _).HasValue);
#if NET
        // linear in the bytes, not in depth x bytes: without the shared budget the first case allocates gigabytes
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 32L * payload.Length);
#endif
    }

    [Fact]
    public void NestingWithinTheLimitParses()
    {
        var payload = new StringBuilder();
        for (int i = 0; i < PhysicalConnection.MaxNestingDepth; i++) payload.Append("*1\r\n");
        payload.Append(":1\r\n");
        var result = Parse(payload.ToString(), out var consumed);
        Assert.True(result.HasValue);
        Assert.Equal(payload.Length, consumed);
    }

    // parsing recurses per level, so unbounded nesting turns a few kilobytes into a StackOverflowException, which
    // cannot be caught and takes down the process
    [Theory]
    [InlineData(PhysicalConnection.MaxNestingDepth + 1)]
    [InlineData(100_000)]
    public void NestingBeyondTheLimitIsAProtocolFailure(int depth)
    {
        var payload = new StringBuilder();
        for (int i = 0; i < depth; i++) payload.Append("*1\r\n");
        payload.Append(":1\r\n");
        var ex = Assert.Throws<RedisConnectionException>(() => Parse(payload.ToString(), out _));
        Assert.Equal(ConnectionFailureType.ProtocolFailure, ex.FailureType);
    }

    [Fact]
    public void AnAttributeIsAMapOfPairs()
    {
        // the attribute is skipped, and the reply is what follows it; read as a 1-element array, "+v" would be the reply
        var result = Parse("|1\r\n+k\r\n+v\r\n:5\r\n", out var consumed);
        Assert.True(result.HasValue);
        Assert.Equal(ResultType.Integer, result.Resp3Type);
        Assert.True(result.TryGetInt64(out var value));
        Assert.Equal(5, value);
        Assert.Equal(16, consumed);
    }

    // the early check on a bulk string's declared length measures the whole reply, framing included, as the buffered
    // check does: exactly at the limit is accepted by both, one byte over by both
    [Theory]
    [InlineData(11, true)] // "$5\r\nhello\r\n" is 11 bytes
    [InlineData(10, false)]
    public void BulkStringAtTheLimit(long limit, bool accepted)
    {
        const string Payload = "$5\r\nhello\r\n";
        var buffer = new ReadOnlySequence<byte>(Encoding.ASCII.GetBytes(Payload));
        var reader = new BufferReader(buffer);
        if (accepted)
        {
            Assert.True(PhysicalConnection.TryParseResult(true, new Arena<RawResult>(), buffer, ref reader, false, null, maxReplySize: limit).HasValue);
        }
        else
        {
            var thrown = false;
            try
            {
                PhysicalConnection.TryParseResult(true, new Arena<RawResult>(), buffer, ref reader, false, null, maxReplySize: limit);
            }
            catch (RedisConnectionException ex) when (ex.FailureType == ConnectionFailureType.ProtocolFailure)
            {
                thrown = true;
            }
            Assert.True(thrown);
        }
    }

    [Theory]
    [InlineData("*2\r\n_\r\n_\r\n", 2)] // exactly MinElementBytes per element
    [InlineData("*2\r\n+\r\n+\r\n", 2)]
    [InlineData("%1\r\n_\r\n_\r\n", 2)]
    [InlineData("*2\r\n*0\r\n$1\r\nx\r\n", 2)]
    public void ExactlyEnoughBytesParses(string payload, int count)
    {
        var result = Parse(payload, out var consumed);
        Assert.True(result.HasValue);
        Assert.Equal(count, result.ItemsCount);
        Assert.Equal(payload.Length, consumed);
    }
}
