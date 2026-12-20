using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace StackExchange.Redis
{
    /// <summary>
    /// A concurrent map that is empty nearly all the time and asked "is anything in here?" on a hot path.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b><see cref="ConcurrentDictionary{TKey, TValue}.IsEmpty"/> is not a cheap read when the dictionary is empty.</b>
    /// It scans the buckets without locks, and returns at once if it finds an entry; but finding none proves nothing
    /// (an entry could have moved while it looked), so it then takes every one of the dictionary's locks and scans
    /// again. <see cref="ConcurrentDictionary{TKey, TValue}.Count"/> takes them all regardless. So the "skip the check
    /// when nothing is barred" pattern costs the most in exactly the state it was meant for, and per command, with
    /// every concurrent caller contending for the same locks. How much that costs depends on where it runs: a few
    /// percent of CPU on bare metal, but 38-64% of concurrent throughput in a VM (measured under Docker Desktop),
    /// where a virtual CPU descheduled while holding one of those locks stalls every caller behind it.
    /// </para>
    /// <para>
    /// Here, writes (rare: an endpoint barred, a replica loading, a subscription settling) take a lock and keep an
    /// exact count; <see cref="IsEmpty"/> reads the count, and lookups go straight to the dictionary, so no read
    /// takes a lock.
    /// </para>
    /// </remarks>
    /// <typeparam name="TKey">The key type.</typeparam>
    /// <typeparam name="TValue">The value type.</typeparam>
    internal sealed class SparseConcurrentMap<TKey, TValue> : IEnumerable<KeyValuePair<TKey, TValue>>
        where TKey : notnull
    {
        private readonly ConcurrentDictionary<TKey, TValue> _map = new();
        private readonly object _writeLock = new();
        private int _count;

        /// <summary>Whether the map holds nothing; a single read, never a lock.</summary>
        public bool IsEmpty => Volatile.Read(ref _count) == 0;

        /// <summary>The number of entries; a single read, never a lock.</summary>
        public int Count => Volatile.Read(ref _count);

        /// <summary>Whether <paramref name="key"/> is present.</summary>
        /// <param name="key">The key.</param>
        public bool ContainsKey(TKey key) => _map.ContainsKey(key);

        /// <summary>The value for <paramref name="key"/>, if present.</summary>
        /// <param name="key">The key.</param>
        /// <param name="value">The value.</param>
        public bool TryGetValue(TKey key, out TValue value) => _map.TryGetValue(key, out value!);

        /// <summary>Add or replace the value for <paramref name="key"/>.</summary>
        /// <param name="key">The key.</param>
        /// <param name="value">The value.</param>
        public void Set(TKey key, TValue value)
        {
            lock (_writeLock)
            {
                if (_map.TryAdd(key, value))
                {
                    Interlocked.Increment(ref _count);
                }
                else
                {
                    _map[key] = value;
                }
            }
        }

        /// <summary>Remove <paramref name="key"/>.</summary>
        /// <param name="key">The key.</param>
        /// <param name="value">The value it had.</param>
        public bool TryRemove(TKey key, out TValue value)
        {
            lock (_writeLock)
            {
                if (_map.TryRemove(key, out value!))
                {
                    Interlocked.Decrement(ref _count);
                    return true;
                }
                return false;
            }
        }

        /// <summary>Remove <paramref name="key"/> only while it still has <paramref name="value"/>, so a replacement that raced in is kept.</summary>
        /// <param name="key">The key.</param>
        /// <param name="value">The value it must still have.</param>
        public bool TryRemove(TKey key, TValue value)
        {
            lock (_writeLock)
            {
                if (((ICollection<KeyValuePair<TKey, TValue>>)_map).Remove(new KeyValuePair<TKey, TValue>(key, value)))
                {
                    Interlocked.Decrement(ref _count);
                    return true;
                }
                return false;
            }
        }

        /// <summary>A moment-in-time view of the entries; lock-free, as the dictionary's own enumerator is.</summary>
        public IEnumerator<KeyValuePair<TKey, TValue>> GetEnumerator() => _map.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
