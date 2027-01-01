using System;
using System.Diagnostics;
using System.Numerics;

namespace RESPite.Benchmark;

/// <summary>
/// A log-linear latency histogram in nanoseconds: exact below 128 ns, then 64 buckets per power of two (under 1.6%
/// relative error), up to about 18 minutes. One per client, so recording never contends; merged at the end.
/// </summary>
internal sealed class LatencyHistogram
{
    private const int Linear = 128, SubBuckets = 64, SubBits = 6, MaxBits = 40;
    private const int BucketCount = Linear + ((MaxBits - SubBits) * SubBuckets);

    private static readonly double NanosPerTick = 1_000_000_000.0 / Stopwatch.Frequency;

    private readonly long[] _counts = new long[BucketCount];

    public long Count { get; private set; }

    public long MinNanos { get; private set; } = long.MaxValue;

    public long MaxNanos { get; private set; }

    public double SumNanos { get; private set; }

    public void RecordTicks(long ticks) => RecordNanos((long)(ticks * NanosPerTick));

    public void RecordNanos(long nanos)
    {
        if (nanos < 0) nanos = 0;
        _counts[IndexOf(nanos)]++;
        Count++;
        SumNanos += nanos;
        if (nanos < MinNanos) MinNanos = nanos;
        if (nanos > MaxNanos) MaxNanos = nanos;
    }

    public void Add(LatencyHistogram other)
    {
        for (int i = 0; i < _counts.Length; i++) _counts[i] += other._counts[i];
        Count += other.Count;
        SumNanos += other.SumNanos;
        if (other.Count != 0)
        {
            MinNanos = Math.Min(MinNanos, other.MinNanos);
            MaxNanos = Math.Max(MaxNanos, other.MaxNanos);
        }
    }

    public void Reset()
    {
        Array.Clear(_counts, 0, _counts.Length);
        Count = 0;
        SumNanos = 0;
        MinNanos = long.MaxValue;
        MaxNanos = 0;
    }

    /// <summary>The value at <paramref name="percentile"/> (0-100): the midpoint of the bucket that holds it.</summary>
    public long PercentileNanos(double percentile)
    {
        if (Count == 0) return 0;
        if (percentile >= 100) return MaxNanos;
        long target = Math.Max(1, (long)Math.Ceiling(Count * percentile / 100.0));
        long seen = 0;
        for (int i = 0; i < _counts.Length; i++)
        {
            seen += _counts[i];
            if (seen >= target)
            {
                // never report outside what was actually seen
                return Math.Min(MaxNanos, Math.Max(MinNanos, Midpoint(i)));
            }
        }

        return MaxNanos;
    }

    internal static int IndexOf(long nanos)
    {
        if (nanos < Linear) return (int)nanos;
        int msb = 63 - BitOperations.LeadingZeroCount((ulong)nanos);
        if (msb >= MaxBits) return BucketCount - 1;
        int shift = msb - SubBits; // nanos >> shift is in [64, 128)
        return Linear + ((shift - 1) * SubBuckets) + (int)((nanos >> shift) - SubBuckets);
    }

    internal static long Midpoint(int index)
    {
        if (index < Linear) return index;
        int shift = ((index - Linear) / SubBuckets) + 1;
        long lower = ((long)((index - Linear) % SubBuckets) + SubBuckets) << shift;
        return lower + ((1L << shift) >> 1);
    }
}
