using System;
using System.Buffers;
using System.Collections.Generic;
using BenchmarkDotNet.Attributes;

namespace StackExchange.Redis.Benchmarks;

/// <summary>
/// Grouping the keys of a cross-slot <c>MGET</c> by slot: given each key's slot, produce the keys' positions in
/// slot order and the number of groups. Hashing is excluded - every variant needs exactly one hash per key.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>Dictionary</c> is what #3544 shipped first: slot to group, a list per group, an array per group.</item>
/// <item><c>PackedInt64</c> packs <c>slot &lt;&lt; 32 | index</c> into one <c>long</c> and sorts that.</item>
/// <item><c>PackedUInt32</c> packs <c>slot &lt;&lt; 18 | index</c>: a slot is 14 bits, so 18 are left for the index (262,144 keys).</item>
/// <item><c>DualInt32</c> and <c>DualUInt16</c> sort the slots as keys with the indices as items.</item>
/// <item><c>DualSpan</c> (.NET 5+) is the dual sort over the two halves of one <c>2N</c> array.</item>
/// </list>
/// Packed sorts are stable by construction (the index breaks ties); dual sorts are not, which is harmless here
/// because the positions carry the mapping.
/// </remarks>
[Config(typeof(CustomConfig))]
public class SlotGroupingBenchmarks
{
    [Params(8, 64, 256, 1024)]
    public int Keys { get; set; }

    /// <summary>How many distinct slots the keys fall in: a few, or (in effect) one per key.</summary>
    [Params(4, 16384)]
    public int Slots { get; set; }

    private int[] _slots = [];

    [GlobalSetup]
    public void Setup()
    {
        var rand = new Random(12345);
        var pool = new int[Math.Min(Slots, 16384)];
        for (int i = 0; i < pool.Length; i++) pool[i] = rand.Next(16384);
        _slots = new int[Keys];
        for (int i = 0; i < _slots.Length; i++) _slots[i] = pool[rand.Next(pool.Length)];
    }

    [Benchmark(Baseline = true)]
    public int Dictionary()
    {
        var slots = _slots;
        var bySlot = new Dictionary<int, int>();
        var positions = new List<List<int>>();
        for (int i = 0; i < slots.Length; i++)
        {
            if (!bySlot.TryGetValue(slots[i], out var group))
            {
                group = positions.Count;
                bySlot.Add(slots[i], group);
                positions.Add([]);
            }

            positions[group].Add(i);
        }

        var result = new int[positions.Count][];
        for (int g = 0; g < result.Length; g++) result[g] = positions[g].ToArray();
        return result.Length;
    }

    [Benchmark]
    public int PackedInt64()
    {
        var slots = _slots;
        var n = slots.Length;
        var packed = ArrayPool<long>.Shared.Rent(n);
        var positions = ArrayPool<int>.Shared.Rent(n);
        for (int i = 0; i < n; i++) packed[i] = ((long)slots[i] << 32) | (uint)i;
        Array.Sort(packed, 0, n);

        int groups = 0, last = -1;
        for (int i = 0; i < n; i++)
        {
            var slot = (int)(packed[i] >> 32);
            if (slot != last)
            {
                groups++;
                last = slot;
            }

            positions[i] = (int)packed[i];
        }

        ArrayPool<long>.Shared.Return(packed);
        ArrayPool<int>.Shared.Return(positions);
        return groups;
    }

    [Benchmark]
    public int PackedUInt32()
    {
        var slots = _slots;
        var n = slots.Length;
        var packed = ArrayPool<uint>.Shared.Rent(n);
        var positions = ArrayPool<int>.Shared.Rent(n);
        for (int i = 0; i < n; i++) packed[i] = ((uint)slots[i] << 18) | (uint)i;
        Array.Sort(packed, 0, n);

        int groups = 0, last = -1;
        for (int i = 0; i < n; i++)
        {
            var slot = (int)(packed[i] >> 18);
            if (slot != last)
            {
                groups++;
                last = slot;
            }

            positions[i] = (int)(packed[i] & 0x3FFFF);
        }

        ArrayPool<uint>.Shared.Return(packed);
        ArrayPool<int>.Shared.Return(positions);
        return groups;
    }

    [Benchmark]
    public int DualInt32()
    {
        var slots = _slots;
        var n = slots.Length;
        var keys = ArrayPool<int>.Shared.Rent(n);
        var positions = ArrayPool<int>.Shared.Rent(n);
        for (int i = 0; i < n; i++)
        {
            keys[i] = slots[i];
            positions[i] = i;
        }

        Array.Sort(keys, positions, 0, n);
        int groups = 0, last = -1;
        for (int i = 0; i < n; i++)
        {
            if (keys[i] != last)
            {
                groups++;
                last = keys[i];
            }
        }

        ArrayPool<int>.Shared.Return(keys);
        ArrayPool<int>.Shared.Return(positions);
        return groups;
    }

    [Benchmark]
    public int DualUInt16()
    {
        var slots = _slots;
        var n = slots.Length;
        var keys = ArrayPool<ushort>.Shared.Rent(n);
        var positions = ArrayPool<int>.Shared.Rent(n);
        for (int i = 0; i < n; i++)
        {
            keys[i] = (ushort)slots[i];
            positions[i] = i;
        }

        Array.Sort(keys, positions, 0, n);
        int groups = 0, last = -1;
        for (int i = 0; i < n; i++)
        {
            if (keys[i] != last)
            {
                groups++;
                last = keys[i];
            }
        }

        ArrayPool<ushort>.Shared.Return(keys);
        ArrayPool<int>.Shared.Return(positions);
        return groups;
    }

#if NET
    [Benchmark]
    public int DualSpan()
    {
        var slots = _slots;
        var n = slots.Length;
        var both = ArrayPool<int>.Shared.Rent(2 * n);
        var keys = both.AsSpan(0, n);
        var positions = both.AsSpan(n, n);
        for (int i = 0; i < n; i++)
        {
            keys[i] = slots[i];
            positions[i] = i;
        }

        keys.Sort(positions);
        int groups = 0, last = -1;
        for (int i = 0; i < n; i++)
        {
            if (keys[i] != last)
            {
                groups++;
                last = keys[i];
            }
        }

        ArrayPool<int>.Shared.Return(both);
        return groups;
    }
#endif
}
