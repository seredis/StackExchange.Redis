using System;
using System.Collections.Generic;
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
        /// <summary>Whether a request rendered as <paramref name="frameSlot"/> should be split for <paramref name="context"/>.</summary>
        /// <param name="context">The context it would be sent through.</param>
        /// <param name="frameSlot">The slot the rendered request carries.</param>
        internal static bool ShouldSplit(RespContext context, int frameSlot)
            => frameSlot == ServerSelectionStrategy.MultipleSlots && context.Executor is { SplitsCrossSlot: true };

        /// <summary>The keys of one command grouped by slot, in order of first appearance.</summary>
        internal sealed class Groups(RedisKey[][] keys, int[][] positions)
        {
            /// <summary>The keys of each group, in the order the caller gave them.</summary>
            public RedisKey[][] Keys { get; } = keys;

            /// <summary>Where each key of each group sits in the caller's list.</summary>
            public int[][] Positions { get; } = positions;

            /// <summary>The number of groups.</summary>
            public int Count => Keys.Length;
        }

        /// <summary>Group <paramref name="keys"/> by the slot each will be sent to.</summary>
        /// <param name="context">Supplies the key prefix: the slot is that of the key as sent, prefix included.</param>
        /// <param name="keys">The keys, as the caller gave them.</param>
        internal static Groups Group(RespContext context, ReadOnlySpan<RedisKey> keys)
        {
            var prefix = context.KeyPrefixBytes;
            var bySlot = new Dictionary<int, int>();
            var positions = new List<List<int>>();
            for (int i = 0; i < keys.Length; i++)
            {
                // hashed as sent: a hash tag is found in the whole key, so the prefix can change the slot
                var slot = ServerSelectionStrategy.GetHashSlot(prefix is null ? keys[i] : RedisKey.WithPrefix(prefix, keys[i]));
                if (!bySlot.TryGetValue(slot, out var group))
                {
                    group = positions.Count;
                    bySlot.Add(slot, group);
                    positions.Add([]);
                }

                positions[group].Add(i);
            }

            var groupKeys = new RedisKey[positions.Count][];
            var groupPositions = new int[positions.Count][];
            for (int g = 0; g < positions.Count; g++)
            {
                var indices = groupPositions[g] = positions[g].ToArray();
                var subset = groupKeys[g] = new RedisKey[indices.Length];
                for (int j = 0; j < indices.Length; j++)
                {
                    subset[j] = keys[indices[j]];
                }
            }

            return new Groups(groupKeys, groupPositions);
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
}
