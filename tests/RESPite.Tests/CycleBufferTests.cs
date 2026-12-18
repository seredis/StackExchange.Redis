using System;
using System.Buffers;
using System.Linq;
using RESPite.Buffers;
using Xunit;

namespace RESPite.Tests;

public class CycleBufferTests()
{
    [Fact]
    public void WriteMultiSegmentSequence_WritesEverySegment()
    {
        // three segments, each with distinct content and differing lengths; a regression guard against
        // writing the first segment repeatedly instead of walking each segment
        var expected = new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8 };
        var seq = CreateSequence(new byte[] { 0, 1, 2 }, new byte[] { 3, 4, 5, 6 }, new byte[] { 7, 8 });
        Assert.False(seq.IsSingleSegment);

        var buffer = CycleBuffer.Create();
        buffer.Write(in seq);

        Assert.Equal(expected.Length, buffer.GetCommittedLength());
        Assert.Equal(expected, buffer.GetAllCommitted().ToArray());
    }

    private static ReadOnlySequence<byte> CreateSequence(params byte[][] chunks)
    {
        Segment? head = null, tail = null;
        long runningIndex = 0;
        foreach (var chunk in chunks)
        {
            var next = new Segment(chunk, runningIndex);
            if (tail is null) head = next;
            else tail.SetNext(next);
            tail = next;
            runningIndex += chunk.Length;
        }
        return new ReadOnlySequence<byte>(head!, 0, tail!, tail!.Memory.Length);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory, long runningIndex)
        {
            Memory = memory;
            RunningIndex = runningIndex;
        }

        public void SetNext(Segment next) => Next = next;
    }

    public enum Timing
    {
        CommitEverythingBeforeDiscard,
        CommitAfterFirstDiscard,
    }

    [Theory]
    [InlineData(Timing.CommitEverythingBeforeDiscard)]
    [InlineData(Timing.CommitAfterFirstDiscard)]
    public void CanDiscardSafely(Timing timing)
    {
        var buffer = CycleBuffer.Create();
        buffer.GetUncommittedSpan(10).Slice(0, 10).Fill(1);
        Assert.Equal(0, buffer.GetCommittedLength());
        buffer.Commit(10);
        Assert.Equal(10, buffer.GetCommittedLength());
        buffer.GetUncommittedSpan(15).Slice(0, 15).Fill(2);

        if (timing is Timing.CommitEverythingBeforeDiscard) buffer.Commit(15);

        Assert.True(buffer.TryGetFirstCommittedSpan(1, out var committed));
        switch (timing)
        {
            case Timing.CommitEverythingBeforeDiscard:
                Assert.Equal(25, committed.Length);
                for (int i = 0; i < 10; i++)
                {
                    if (1 != committed[i])
                    {
                        Assert.Fail($"committed[{i}]={committed[i]}");
                    }
                }
                for (int i = 10; i < 25; i++)
                {
                    if (2 != committed[i])
                    {
                        Assert.Fail($"committed[{i}]={committed[i]}");
                    }
                }
                break;
            case Timing.CommitAfterFirstDiscard:
                Assert.Equal(10, committed.Length);
                for (int i = 0; i < committed.Length; i++)
                {
                    if (1 != committed[i])
                    {
                        Assert.Fail($"committed[{i}]={committed[i]}");
                    }
                }
                break;
        }

        buffer.DiscardCommitted(committed.Length);
        Assert.Equal(0, buffer.GetCommittedLength());

        // now (simulating concurrent) we commit the second span
        if (timing is Timing.CommitAfterFirstDiscard)
        {
            buffer.Commit(15);

            Assert.Equal(15, buffer.GetCommittedLength());

            // and we should be able to read those bytes
            Assert.True(buffer.TryGetFirstCommittedSpan(1, out committed));
            Assert.Equal(15, committed.Length);
            for (int i = 0; i < committed.Length; i++)
            {
                if (2 != committed[i])
                {
                    Assert.Fail($"committed[{i}]={committed[i]}");
                }
            }

            buffer.DiscardCommitted(committed.Length);
        }

        Assert.Equal(0, buffer.GetCommittedLength());
    }

    /// <summary>
    /// A segment recycled while start-trimmed must not carry its trim into the next buffer that is handed it.
    /// </summary>
    /// <remarks>
    /// Recycled segments go to a process-wide spare slot and come back out of <c>Segment.Create</c> as pristine.
    /// <c>Recycle</c> did not reset <c>StartTrimCount</c>, and some paths - <see cref="CycleBuffer.Release"/>, and
    /// <c>AppendOrRecycle</c>'s search-exhausted path - recycle without <c>Untrim</c> first, so the next buffer's
    /// "new" segment wrote at a stale offset and read its committed bytes from the wrong place. Found under #3251's
    /// read/parse stress test as <c>Debug.Assert(leasedStart == 0)</c>; absorbed into v4 with the split.
    /// </remarks>
    [Fact]
    public void ARecycledTrimmedSegmentStartsCleanInTheNextBuffer()
    {
        // the spare slot is process-wide and the suite is parallel, so another buffer can take the segment first;
        // repeat the scenario rather than assert on a race nobody controls
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var first = CycleBuffer.Create();
            first.Write("0123456789"u8);
            first.DiscardCommitted(4);   // start-trimmed: StartTrimCount is now 4
            first.Release();             // recycled WITHOUT Untrim

            var second = CycleBuffer.Create();

            second.Write("hello"u8);

            // read directly, because in Release - where the Debug.Assert is compiled out - nothing visible fails
            // at once: the stale trim only corrupts the chain arithmetic of a later Untrim
            Assert.Equal(0, StartTrimCountOfFirstSegment(second));
            Assert.True(second.TryGetCommitted(out var committed));
            Assert.Equal("hello", System.Text.Encoding.ASCII.GetString(committed.ToArray()));
            second.Release();
        }
    }

    /// <summary>
    /// The observable consequence of a stale start trim: a discard that empties the buffer while a write lease is
    /// outstanding (the outbound copy-out loop draining while the writer holds <c>GetMemory</c>) must still keep the
    /// bytes that were written into the lease.
    /// </summary>
    [Fact]
    public void DiscardDuringWriteKeepsLeasedBytesAfterARecycledTrimmedSegment()
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var first = CycleBuffer.Create();
            first.Write("0123456789"u8);
            first.DiscardCommitted(4);   // start-trimmed
            first.Release();             // recycled WITHOUT Untrim

            var second = CycleBuffer.Create();
            second.Write("abc"u8);

            var lease = second.GetUncommittedMemory();
            "XYZ"u8.CopyTo(lease.Span);
            second.DiscardCommitted(3);  // drains everything committed while the lease is open
            second.Commit(3);

            Assert.True(second.TryGetCommitted(out var committed));
            Assert.Equal("XYZ", System.Text.Encoding.ASCII.GetString(committed.ToArray()));
            second.Release();
        }
    }

    private static int StartTrimCountOfFirstSegment(CycleBuffer buffer)
    {
        const System.Reflection.BindingFlags Any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        var segment = typeof(CycleBuffer).GetField("startSegment", Any)!.GetValue(buffer)!;
        return (int)segment.GetType().GetProperty("StartTrimCount", Any)!.GetValue(segment)!;
    }

    /// <summary>
    /// The way a connection's writer uses this: take the first chunk, send it while more is added, then discard it. If it
    /// is told there is nothing to send while there is, those requests are never sent, and their callers time out.
    /// </summary>
    [Fact]
    public void CommittedDataIsAlwaysOffered()
    {
        for (int seed = 0; seed < 2000; seed++)
        {
            var rand = new Random(seed);
            var buffer = CycleBuffer.Create();
            long committed = 0;
            byte next = 0, expected = 0;
            for (int i = 0; i < 200; i++)
            {
                Write();
                while (buffer.TryGetFirstCommittedMemory(CycleBuffer.GetAnything, out var chunk))
                {
                    Assert.False(chunk.IsEmpty);
                    while (rand.Next(3) == 0) Write(); // while that chunk is being sent
                    foreach (var value in chunk.Span) Assert.Equal(expected++, value);
                    buffer.DiscardCommitted(chunk.Length);
                    committed -= chunk.Length;
                }

                Assert.True(committed == 0, $"seed {seed}: nothing offered, with {committed} bytes committed");
            }

            buffer.Release();

            void Write()
            {
                var length = rand.Next(3) == 0 ? rand.Next(1, 100) : rand.Next(1000, 3000);
                committed += length;
                while (length > 0)
                {
                    var span = buffer.GetUncommittedSpan(length);
                    var take = Math.Min(span.Length, length);
                    for (int i = 0; i < take; i++) span[i] = next++;
                    buffer.Commit(take);
                    length -= take;
                }
            }
        }
    }
}
