using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using RESPite;
using RESPite.Buffers;
using StackExchange.Redis.Protocol;

namespace StackExchange.Redis.Caching
{
    /// <summary>
    /// The rendered <c>SCRIPT LOAD</c> for a script, and its hash, kept so the body is
    /// encoded once rather than once per call.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A request cache, not a response cache.</b> It looks superficially like
    /// <see cref="RespClientCache"/> and behaves oppositely: it is keyed by the script text rather than by
    /// a frame, and it <b>never invalidates</b>, because the bytes of <c>SCRIPT LOAD &lt;body&gt;</c> and
    /// the SHA of a script are pure functions of that script. Only the belief about whether a
    /// <i>server</i> holds it is soft, and that lives elsewhere.
    /// </para>
    /// <para>
    /// <b>Right-sized arrays, not pooled rents.</b> Entries live for the life of the connection, and a rent
    /// held indefinitely is worse than wasteful - it is permanently removed from the pool, which degrades
    /// the pool for everything else. So the frame is rendered into a pooled buffer, copied out to an exact
    /// array, and the rent is handed straight back. One allocation per script, in the generation where
    /// long-lived things belong.
    /// </para>
    /// <para>
    /// <b>Bounded by the flag rather than by a limit.</b> The population that would grow this without end
    /// is scripts generated per call - which the Redis documentation calls an anti-pattern, and which
    /// <see cref="CommandFlags.NoScriptCache"/> already marks. Those are not admitted, so the flag means
    /// "transient" on both sides: the server puts such a script in its evictable pool, and we do not retain
    /// its rendering. A well-behaved application has a handful of scripts.
    /// </para>
    /// </remarks>
    internal sealed class RedisScriptCache
    {
        private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

        /// <summary>
        /// This cache's entries for declared scripts, keyed by the <see cref="RedisScript"/> object rather than its text,
        /// so finding one costs a reference hash however long the script is. Only for scripts whose own slot
        /// (<see cref="RedisScript.CachedEntry"/>) another cache claimed first.
        /// </summary>
        private readonly ConcurrentDictionary<RedisScript, Entry> _declared = new(ByReference.Instance);

        /// <summary>The number of scripts whose rendering is held.</summary>
        public int Count => _entries.Count;

        /// <summary>Scripts rendered for the first time; compare with <see cref="Count"/> to see churn.</summary>
        public long Rendered => Volatile.Read(ref _rendered);

        /// <summary>Lookups by script text: every call of the text API, and the first call of a declared script.</summary>
        public long TextLookups => Volatile.Read(ref _textLookups);

        private long _textLookups;

        /// <summary>
        /// The bytes held by cached renderings - exactly, because the arrays are exactly sized.
        /// </summary>
        /// <remarks>
        /// Worth exposing rather than inferring: it is the one externally visible difference between
        /// keeping a copy and keeping the pooled rent it was made from. A rent is bucket-sized, so this
        /// number would exceed the bytes actually on the wire; a copy makes them equal. That is the whole
        /// claim this type makes about its memory, so it should be checkable.
        /// </remarks>
        public long Bytes
        {
            get
            {
                long total = 0;
                foreach (var pair in _entries) total += pair.Value.Length;
                return total;
            }
        }

        private long _rendered;

        /// <summary>
        /// The hash and the rendered <c>SCRIPT LOAD</c> for a script, rendering it if this is the first time.
        /// </summary>
        /// <param name="context">The context to render through.</param>
        /// <param name="script">The Lua source.</param>
        /// <param name="hash">The script's SHA1, lower-case hex, as the server reports it.</param>
        /// <param name="gate">Decides at write time whether the endpoint still needs this preamble.</param>
        /// <returns>A request over the cached bytes; it owns nothing poolable, so disposing it is a no-op.</returns>
        internal RespRequest GetPreamble(RespContext context, string script, out string hash, out IRespPreambleGate gate)
        {
            var entry = GetEntry(context, script);
            hash = entry.Hash;
            gate = entry.Gate;
            return entry.AsRequest();
        }

        /// <summary>
        /// As <see cref="GetPreamble(RespContext, string, out string, out IRespPreambleGate)"/>, for a declared script:
        /// the entry is kept on the <see cref="RedisScript"/>, so a call does not hash and compare the whole text.
        /// </summary>
        internal RespRequest GetPreamble(RespContext context, RedisScript script, out string hash, out IRespPreambleGate gate)
        {
            var entry = Find(context, script);
            hash = entry.Hash;
            gate = entry.Gate;
            return entry.AsRequest();
        }

        /// <summary>This cache's entry for a declared script, without hashing its text after the first call.</summary>
        /// <remarks>
        /// <para>
        /// <b>Two levels, so that multiplexers sharing a script don't take turns.</b> The script's own slot holds the
        /// entry of whichever cache claimed it first, and that cache finds it with a field read. It is not replaced
        /// while its entry is live: replacing it on every miss meant two multiplexers calling alternately - the members
        /// of a connection group - each missed every time and fell back to the text. Every other cache keeps its entry
        /// in <see cref="_declared"/>, keyed by the script object.
        /// </para>
        /// <para>
        /// The entries are per cache, not shared: the rendering depends on the command map, and being forgotten after a
        /// <c>NOSCRIPT</c> is one multiplexer's business. A forgotten entry is found again by text, once.
        /// </para>
        /// </remarks>
        private Entry Find(RespContext context, RedisScript script)
        {
            var claimed = script.CachedEntry as Entry;
            if (claimed is not null && ReferenceEquals(claimed.Owner, this) && !claimed.Forgotten) return claimed;

            if (!_declared.TryGetValue(script, out var entry) || entry.Forgotten)
            {
                entry = GetEntry(context, script.Script);
                _declared[script] = entry;
            }

            // the slot is free if nobody holds it, or its holder's entry is forgotten (or its multiplexer has gone,
            // which forgets them all); a lost race just leaves this cache on the second level
            if (claimed is null || claimed.Forgotten)
            {
                Interlocked.CompareExchange(ref script.CachedEntry, entry, claimed);
            }

            return entry;
        }

        /// <summary>Forget every entry, because the multiplexer has been disposed.</summary>
        /// <remarks>
        /// A declared script lives in a static field, so its slot would otherwise keep this cache, and everything it
        /// rendered, alive for the life of the process; forgotten, the slot is free for the next cache to claim.
        /// </remarks>
        internal void Retire()
        {
            foreach (var pair in _entries) pair.Value.Forgotten = true;
            _entries.Clear();
            _declared.Clear();
        }

        private Entry GetEntry(RespContext context, string script)
        {
            Interlocked.Increment(ref _textLookups);
            if (!_entries.TryGetValue(script, out var entry))
            {
                entry = Render(context, script);

                // a race just renders twice and keeps whichever landed; both are byte-identical, and the
                // loser is an exact array that the GC takes, not a rent that had to be given back
                entry = _entries.GetOrAdd(script, entry);
            }

            return entry;
        }

        /// <summary>Drop a script's cached rendering, after the server proved the belief wrong.</summary>
        /// <param name="script">The Lua source.</param>
        /// <remarks>
        /// A <c>NOSCRIPT</c> says the endpoint does not hold this script after all - flushed, restarted, or
        /// a failover to a node that never saw the load. Keeping the entry would have the next caller trust
        /// the same disproved record; dropping it makes them re-load, which is the safe direction and cheap.
        /// </remarks>
        internal void Forget(string script)
        {
            // a declared script may still hold the entry: mark it, so the next call renders afresh
            if (_entries.TryRemove(script, out var entry)) entry.Forgotten = true;
        }

        /// <summary>The script whose hash this is, if it is held; for profiling, which reports the text of an EVALSHA.</summary>
        /// <param name="hash">The SHA1 the request named.</param>
        /// <remarks>
        /// A scan, deliberately: it only runs for a profiled EVALSHA, and a reverse index would cost every
        /// application that never profiles memory for every script it runs.
        /// </remarks>
        internal string? FindScript(string hash)
        {
            foreach (var pair in _entries)
            {
                if (string.Equals(pair.Value.Hash, hash, StringComparison.OrdinalIgnoreCase)) return pair.Key;
            }

            return null;
        }

        private Entry Render(RespContext context, string script)
        {
            Interlocked.Increment(ref _rendered);

            var frame = context.Render($"{RedisCommand.SCRIPT}{RespLiterals.Load}{script.AsRedisValue()}");
            try
            {
                return new Entry(this, script, Scripts.Sha1Hex(script), frame.Span.ToArray(), frame.ArgCount);
            }
            finally
            {
                // the rent goes back immediately; what we keep is the copy
                frame.Dispose();
            }
        }

        /// <summary>Reference identity, whatever the type says equality is; for keying by the script object.</summary>
        private sealed class ByReference : System.Collections.Generic.IEqualityComparer<RedisScript>
        {
            public static readonly ByReference Instance = new();

            public bool Equals(RedisScript? x, RedisScript? y) => ReferenceEquals(x, y);

            public int GetHashCode(RedisScript obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }

        private sealed class Entry(RedisScriptCache owner, string script, string hash, byte[] bytes, int argCount)
        {
            internal RedisScriptCache Owner { get; } = owner;

            internal volatile bool Forgotten;

            internal string Hash { get; } = hash;

            /// <summary>Whether the endpoint being written to still needs this preamble.</summary>
            /// <remarks>
            /// One per entry rather than one per call: the entry is global and immutable, and so is the
            /// (script, hash) pair the gate closes over. The belief it consults is per-endpoint and lives
            /// on the endpoint, so sharing this costs nothing and keeps the ASCII hash rendered once.
            /// </remarks>
            internal IRespPreambleGate Gate { get; } = new ScriptLoadGate(script, hash);

            /// <summary>The exact size of the rendering; see <see cref="RedisScriptCache.Bytes"/>.</summary>
            internal int Length => bytes.Length;

            /// <remarks>
            /// <see cref="RefCountedBuffer.CreateFixed"/>: the array is ours for ever, so the request must
            /// not be able to hand it to a pool when its references drop. Everything downstream - retain,
            /// release, dispose - then works as usual and simply never reclaims anything.
            /// </remarks>
            internal RespRequest AsRequest()
                => new(bytes, RefCountedBuffer.CreateFixed(bytes), 0, bytes.Length, argCount: argCount, command: RedisCommand.SCRIPT);
        }
    }
}
