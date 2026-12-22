using System;
using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

namespace StackExchange.Redis
{
    /// <summary>
    /// Sending one multi-key read as one request per cluster slot, and waiting for the parts.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For the commands where splitting is <i>meaningful</i>: a read whose answer for each key does not depend on
    /// the other keys (<c>MGET</c>). It is not for anything whose atomicity callers rely on (<c>MSET</c>), and
    /// never for <c>MSETNX</c>, whose all-or-nothing answer cannot be put back together from parts.
    /// </para>
    /// <para>
    /// The whole call fails if any part does: the first error (in slot-group order) is what the caller sees, and
    /// every part is still awaited, so that what the others returned can be released rather than leaked. Each part
    /// is an ordinary request, so redirects, retries, timeouts and cancellation apply to it as to any other.
    /// </para>
    /// </remarks>
    internal static class RespSlotSplit
    {
        /// <summary>The slot <paramref name="key"/> is sent to through <paramref name="context"/>: its prefix included.</summary>
        /// <param name="context">Supplies the key prefix; a hash tag is found in the whole key, so the prefix can move it.</param>
        /// <param name="key">The key, as the caller gave it; not null.</param>
        internal static int SlotOf(RespContext context, in RedisKey key)
        {
            var prefix = context.KeyPrefixBytes;
            return prefix is null
                ? ServerSelectionStrategy.GetHashSlot(in key)
                : ServerSelectionStrategy.GetHashSlot(prefix, in key); // no composed key, so no new prefix array
        }

        /// <summary>
        /// Hash the keys until one lands in a different slot from the first: the index of that key, or -1 if they all
        /// share <paramref name="firstSlot"/>.
        /// </summary>
        /// <param name="context">The context the keys will be sent through.</param>
        /// <param name="keys">At least one key.</param>
        /// <param name="firstSlot">The slot of the first key (and of every key, when the result is -1).</param>
        /// <param name="secondSlot">The slot of the key at the returned index; meaningless when it is -1.</param>
        /// <remarks>
        /// Stops at the second slot, so with keys in one slot - the common case - every key is hashed once here and
        /// not again: the request is then rendered with the slot already known (<see cref="RespSlotKeys"/>). With a
        /// second slot, the keys before it are known to be in the first without having been stored anywhere.
        /// </remarks>
        internal static int FindSecondSlot(RespContext context, ReadOnlySpan<RedisKey> keys, out int firstSlot, out int secondSlot)
        {
            firstSlot = SlotOfNonNull(context, in keys[0]);
            for (int i = 1; i < keys.Length; i++)
            {
                var slot = SlotOfNonNull(context, in keys[i]);
                if (slot != firstSlot)
                {
                    secondSlot = slot;
                    return i;
                }
            }

            secondSlot = ServerSelectionStrategy.NoSlot;
            return -1;
        }

        private static int SlotOfNonNull(RespContext context, in RedisKey key)
        {
            // the writer refuses a null key too; refuse it here, before it is hashed as "no slot"
            if (key.IsNull) throw new ArgumentException("A null key is not valid in this context");
            return SlotOf(context, in key);
        }

        /// <summary>The keys of one command in slot order: which of the caller's keys each part sends, and its slot.</summary>
        /// <remarks>
        /// Two pooled arrays, whatever the number of parts: the positions of the keys in slot order, and for each part
        /// where its run starts and its slot. <see cref="Return"/> gives them back once the reply is put together.
        /// </remarks>
        internal readonly struct Plan
        {
            private readonly int[] _positions; // the caller's indices, in slot order; rented, length >= keys
            private readonly int[] _runs; // per part: [2g] where its run starts, [2g + 1] its slot; [2 * Count] the end

            internal Plan(int[] positions, int[] runs, int count)
            {
                _positions = positions;
                _runs = runs;
                Count = count;
            }

            /// <summary>The number of parts.</summary>
            public int Count { get; }

            /// <summary>Which of the caller's keys part <paramref name="part"/> sends, in the order it sends them.</summary>
            public ReadOnlySpan<int> PositionsOf(int part)
            {
                var start = _runs[2 * part];
                return new ReadOnlySpan<int>(_positions, start, _runs[2 * (part + 1)] - start);
            }

            /// <summary>The slot every key of part <paramref name="part"/> is in.</summary>
            public int SlotOf(int part) => _runs[(2 * part) + 1];

            /// <summary>Give the arrays back; the plan is not used again.</summary>
            public void Return()
            {
                ArrayPool<int>.Shared.Return(_positions);
                ArrayPool<int>.Shared.Return(_runs);
            }
        }

        /// <summary>Keys this many or fewer pack slot and index into 32 bits: 14 for the slot, 18 for the index.</summary>
        private const int MaxPacked32 = 1 << 18;

        /// <summary>Group the keys by slot, given where <see cref="FindSecondSlot"/> stopped.</summary>
        /// <param name="context">The context the keys will be sent through.</param>
        /// <param name="keys">The keys, as the caller gave them.</param>
        /// <param name="firstSlot">The slot of every key before <paramref name="secondIndex"/>.</param>
        /// <param name="secondIndex">The first key in another slot.</param>
        /// <param name="secondSlot">Its slot.</param>
        /// <remarks>
        /// <para>
        /// Each key is hashed once in all: those before <paramref name="secondIndex"/> are known to be in
        /// <paramref name="firstSlot"/>, that one's slot is known, and only the rest are hashed here.
        /// </para>
        /// <para>
        /// Slot and index are packed into one integer and sorted, so a part is a run of the sorted array, and the index
        /// in the low bits keeps the caller's order within a slot. Measured against a dictionary of lists, and against
        /// sorting the slots with the indices as items (<c>SlotGroupingBenchmarks</c>): no allocation, and 4-9x faster
        /// with the keys spread over many slots. Only with a thousand keys in a handful of slots does the dictionary's
        /// single pass beat a sort, by about 25%, and it allocates to do it.
        /// </para>
        /// </remarks>
        internal static Plan Group(RespContext context, ReadOnlySpan<RedisKey> keys, int firstSlot, int secondIndex, int secondSlot)
        {
            var n = keys.Length;
            var positions = ArrayPool<int>.Shared.Rent(n);
            var runs = ArrayPool<int>.Shared.Rent((2 * n) + 1);
            try
            {
                var count = n <= MaxPacked32
                    ? Group32(context, keys, firstSlot, secondIndex, secondSlot, positions, runs)
                    : Group64(context, keys, firstSlot, secondIndex, secondSlot, positions, runs);
                return new Plan(positions, runs, count);
            }
            catch
            {
                ArrayPool<int>.Shared.Return(positions);
                ArrayPool<int>.Shared.Return(runs);
                throw;
            }
        }

        private static int Group32(RespContext context, ReadOnlySpan<RedisKey> keys, int firstSlot, int secondIndex, int secondSlot, int[] positions, int[] runs)
        {
            var n = keys.Length;
            var packed = ArrayPool<uint>.Shared.Rent(n);
            try
            {
                uint first = (uint)firstSlot << 18;
                for (int i = 0; i < secondIndex; i++) packed[i] = first | (uint)i;
                packed[secondIndex] = ((uint)secondSlot << 18) | (uint)secondIndex;
                for (int i = secondIndex + 1; i < n; i++) packed[i] = ((uint)SlotOfNonNull(context, in keys[i]) << 18) | (uint)i;

                Array.Sort(packed, 0, n);

                int count = 0, last = -1;
                for (int i = 0; i < n; i++)
                {
                    var slot = (int)(packed[i] >> 18);
                    if (slot != last)
                    {
                        runs[2 * count] = i;
                        runs[(2 * count) + 1] = slot;
                        count++;
                        last = slot;
                    }

                    positions[i] = (int)(packed[i] & (MaxPacked32 - 1));
                }

                runs[2 * count] = n;
                return count;
            }
            finally
            {
                ArrayPool<uint>.Shared.Return(packed);
            }
        }

        private static int Group64(RespContext context, ReadOnlySpan<RedisKey> keys, int firstSlot, int secondIndex, int secondSlot, int[] positions, int[] runs)
        {
            var n = keys.Length;
            var packed = ArrayPool<ulong>.Shared.Rent(n);
            try
            {
                ulong first = (ulong)firstSlot << 32;
                for (int i = 0; i < secondIndex; i++) packed[i] = first | (uint)i;
                packed[secondIndex] = ((ulong)secondSlot << 32) | (uint)secondIndex;
                for (int i = secondIndex + 1; i < n; i++) packed[i] = ((ulong)SlotOfNonNull(context, in keys[i]) << 32) | (uint)i;

                Array.Sort(packed, 0, n);

                int count = 0, last = -1;
                for (int i = 0; i < n; i++)
                {
                    var slot = (int)(packed[i] >> 32);
                    if (slot != last)
                    {
                        runs[2 * count] = i;
                        runs[(2 * count) + 1] = slot;
                        count++;
                        last = slot;
                    }

                    positions[i] = (int)(uint)packed[i];
                }

                runs[2 * count] = n;
                return count;
            }
            finally
            {
                ArrayPool<ulong>.Shared.Return(packed);
            }
        }

        /// <summary>Await every part; release them all and rethrow if any failed.</summary>
        /// <typeparam name="T">The part's result.</typeparam>
        /// <param name="pending">The parts, all started.</param>
        /// <param name="release">Releases a part that completed, when another did not; or <c>null</c>.</param>
        internal static async ValueTask<T[]> GatherAsync<T>(ValueTask<T>[] pending, Action<T>? release)
        {
            var results = new T[pending.Length];
            var completed = new bool[pending.Length];
            Exception? fault = null;
            for (int i = 0; i < pending.Length; i++)
            {
                try
                {
                    results[i] = await pending[i].ConfigureAwait(false);
                    completed[i] = true;
                }
                catch (Exception ex)
                {
                    fault ??= ex; // keep going: the rest are in flight, and what they return must be released
                }
            }

            if (fault is not null)
            {
                Release(results, completed, release);
                ExceptionDispatchInfo.Capture(fault).Throw();
            }

            return results;
        }

        /// <summary>
        /// The parts already started when starting the next one failed: observe them, and release what they return.
        /// </summary>
        /// <typeparam name="T">The part's result.</typeparam>
        /// <param name="pending">The parts.</param>
        /// <param name="started">How many of them were started.</param>
        /// <param name="release">Releases a part's result; or <c>null</c>.</param>
        internal static void Abandon<T>(ValueTask<T>[] pending, int started, Action<T>? release)
        {
            if (started == 0) return;
            var begun = new ValueTask<T>[started];
            Array.Copy(pending, begun, started);
            _ = AbandonAsync(begun, release);

            static async Task AbandonAsync(ValueTask<T>[] begun, Action<T>? release)
            {
                try
                {
                    var results = await GatherAsync(begun, release).ConfigureAwait(false);
                    if (release is not null)
                    {
                        foreach (var result in results) release(result);
                    }
                }
                catch
                {
                    // observed; the caller already has the error that stopped the sends
                }
            }
        }

        /// <summary>
        /// Honour <see cref="RespContext.Blocking"/>: a blocking context promises a completed task, so wait for
        /// the parts here - once, for all of them, rather than one round trip after another.
        /// </summary>
        /// <typeparam name="T">The result.</typeparam>
        /// <param name="context">The caller's context.</param>
        /// <param name="pending">The combined result.</param>
        internal static ValueTask<T> Complete<T>(RespContext context, ValueTask<T> pending)
        {
            if (!context.IsBlocking || pending.IsCompleted) return pending;
            try
            {
                return new ValueTask<T>(pending.AsTask().GetAwaiter().GetResult());
            }
            catch (Exception ex)
            {
                return new ValueTask<T>(Task.FromException<T>(ex));
            }
        }

        private static void Release<T>(T[] results, bool[] completed, Action<T>? release)
        {
            if (release is null) return;
            for (int i = 0; i < results.Length; i++)
            {
                if (completed[i]) release(results[i]);
            }
        }

        /// <summary>Owns the part leases behind a combined lease, and releases them with it.</summary>
        /// <typeparam name="T">The lease's element.</typeparam>
        internal sealed class LeaseSet<T>(ReadOnlyLease<T>[] parts) : IDisposable
        {
            public void Dispose()
            {
                foreach (var part in parts) part?.Dispose();
            }
        }
    }

    /// <summary>
    /// Keys whose cluster slot is already known, for the request writer: <c>$"{RedisCommand.MGET}{new RespSlotKeys(keys, positions, slot)}"</c>.
    /// </summary>
    /// <remarks>
    /// Written exactly as any other key - prefixed, marked for invalidation, counted - but not hashed again, because
    /// the caller already hashed them to find the slot. A wrong slot would route to the wrong node without a word, so
    /// this is internal, and DEBUG builds hash anyway and assert the two agree.
    /// </remarks>
    /// <param name="keys">The caller's keys.</param>
    /// <param name="positions">Which of them to write, in order; empty for all of them.</param>
    /// <param name="slot">The slot every key written is in.</param>
    internal readonly ref struct RespSlotKeys(ReadOnlySpan<RedisKey> keys, ReadOnlySpan<int> positions, int slot)
    {
        /// <summary>The caller's keys.</summary>
        public ReadOnlySpan<RedisKey> Keys { get; } = keys;

        /// <summary>Which of them to write; empty for all.</summary>
        public ReadOnlySpan<int> Positions { get; } = positions;

        /// <summary>Their slot.</summary>
        public int Slot { get; } = slot;
    }
}
