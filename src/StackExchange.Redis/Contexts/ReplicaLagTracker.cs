using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace StackExchange.Redis
{
    /// <summary>How usable a replica is for a read, as replica-lag tracking sees it.</summary>
    internal enum ReplicaFreshness
    {
        /// <summary>Within <see cref="ConfigurationOptions.MaxReplicaLag"/>, or not tracked.</summary>
        InDate = 0,

        /// <summary>Behind by more than <see cref="ConfigurationOptions.MaxReplicaLag"/>, but usable as a fallback.</summary>
        Lagging = 1,

        /// <summary>
        /// Behind by more than <see cref="ConfigurationOptions.MaxReplicaFallbackLag"/>, or (with that set) of unknown age:
        /// a <see cref="CommandFlags.PreferReplica"/> read goes to the primary instead.
        /// </summary>
        PastCutoff = 2,
    }

    /// <summary>
    /// How far behind its primary each replica is, in time, measured on the heartbeat; see
    /// <c>design/replica-lag.md</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The method.</b> Each heartbeat, every connected primary reports its own replication offset, which is
    /// recorded with the time it was asked, in a short per-primary history. Each connected replica reports the
    /// offset it has processed; looked up in its primary's history, the latest sample at or below it says when
    /// the primary was at that point, so the replica's data is no older than that. All times are this client's
    /// own monotonic clock, so no server clock is read.
    /// </para>
    /// <para>
    /// <b>The error only ever overstates the lag</b>: by up to one heartbeat of sampling, plus the round trips.
    /// A replica is never called in date when it is not.
    /// </para>
    /// <para>
    /// <b>Routing reads a flag, never measures.</b> Without a cutoff, nothing lagging costs one emptiness read per
    /// replica choice. With <see cref="ConfigurationOptions.MaxReplicaFallbackLag"/> set, an unmeasured replica is
    /// not trusted, so each choice looks its replica up.
    /// </para>
    /// </remarks>
    internal sealed class ReplicaLagTracker
    {
        /// <summary>The hysteresis: a flag raised above a threshold clears only below this share of it.</summary>
        internal const double ClearRatio = 0.75;

        /// <summary>The most samples a primary's history holds, whatever the thresholds ask for.</summary>
        /// <remarks>
        /// 16384 heartbeats: four and a half hours at the default 1 s. The arrays grow to it only when a threshold
        /// needs them to, so the usual history is a few dozen entries.
        /// </remarks>
        internal const int MaxHistoryLength = 16384;

        private static readonly double TimestampToMilliseconds = 1000.0 / Stopwatch.Frequency;

        private readonly ConcurrentDictionary<EndPoint, PrimaryHistory> _primaries = new();
        private readonly ConcurrentDictionary<EndPoint, ReplicaState> _replicas = new();

        // one outstanding heartbeat ROLE per endpoint, primaries included; kept apart from ReplicaState so that
        // asking a primary does not create (and then throw away) replica state for it every heartbeat
        private readonly ConcurrentDictionary<EndPoint, Probe> _probes = new();

        // the replicas currently flagged, lagging or past the cutoff: empty in the healthy case, which is what
        // lets routing skip the lookups (SparseConcurrentMap, for the reason RespTopology's maps are: an empty
        // ConcurrentDictionary answers IsEmpty by taking its locks)
        private readonly SparseConcurrentMap<EndPoint, ReplicaState> _flagged = new();

        private readonly Func<long> _clock;
        private readonly ILogger? _log;
        private int _cannotMeasureReported;

        /// <summary>Create a tracker.</summary>
        /// <param name="maxLag">The threshold for in date; must be positive.</param>
        /// <param name="cutoff">The threshold past which a preferred replica read goes to the primary; null for none.</param>
        /// <param name="heartbeat">The sampling interval.</param>
        /// <param name="log">Where transitions are logged.</param>
        /// <param name="clock">Milliseconds on a monotonic clock; for tests.</param>
        internal ReplicaLagTracker(TimeSpan maxLag, TimeSpan? cutoff, TimeSpan heartbeat, ILogger? log = null, Func<long>? clock = null)
        {
            MaxLagMilliseconds = Math.Max(1, (long)maxLag.TotalMilliseconds);
            CutoffMilliseconds = cutoff is { } c ? Math.Max(MaxLagMilliseconds, (long)c.TotalMilliseconds) : 0;
            HeartbeatMilliseconds = Math.Max(1, (long)heartbeat.TotalMilliseconds);
            _log = log;
            _clock = clock ?? Now;

            // enough history to judge the widest threshold, plus the two heartbeats a sample may be late by
            var window = Math.Max(MaxLagMilliseconds, CutoffMilliseconds) + (2 * HeartbeatMilliseconds);
            HistoryLength = (int)Math.Min(MaxHistoryLength, Math.Max(4, (window / HeartbeatMilliseconds) + 2));
        }

        /// <summary>Create a tracker for a configuration, or null when lag tracking is off.</summary>
        internal static ReplicaLagTracker? Create(ConfigurationOptions config, ILogger? log)
            => config.MaxReplicaLag is { } max && max > TimeSpan.Zero
                ? new ReplicaLagTracker(max, config.MaxReplicaFallbackLag, config.HeartbeatInterval, log)
                : null;

        internal static long Now() => (long)(Stopwatch.GetTimestamp() * TimestampToMilliseconds);

        /// <summary>The tracker's clock, in milliseconds; what a primary's sample is stamped with.</summary>
        internal long Clock() => _clock();

        /// <summary><see cref="ConfigurationOptions.MaxReplicaLag"/>, in milliseconds.</summary>
        internal long MaxLagMilliseconds { get; }

        /// <summary><see cref="ConfigurationOptions.MaxReplicaFallbackLag"/>, in milliseconds; 0 when there is none.</summary>
        internal long CutoffMilliseconds { get; }

        /// <summary>The sampling interval, in milliseconds.</summary>
        internal long HeartbeatMilliseconds { get; }

        /// <summary>The most samples each primary's history holds.</summary>
        internal int HistoryLength { get; }

        /// <summary>
        /// Whether a cutoff is set, in which case a replica of unknown age is treated as past it: the caller has said
        /// they would rather read from the primary than read stale data.
        /// </summary>
        internal bool Strict => CutoffMilliseconds != 0;

        /// <summary>Whether routing has anything to check: false while nothing is flagged and no cutoff is set.</summary>
        internal bool MayExclude => Strict || !_flagged.IsEmpty;

        /// <summary>How old a sample may be before it says nothing: the threshold plus two heartbeats.</summary>
        private long ExpiryMilliseconds => MaxLagMilliseconds + (2 * HeartbeatMilliseconds);

        /// <summary>How a replica with no usable measurement is treated.</summary>
        internal ReplicaFreshness Unknown => Strict ? ReplicaFreshness.PastCutoff : ReplicaFreshness.InDate;

        /// <summary>For tests: how many times measuring was found impossible (the warning is logged only once).</summary>
        internal int CannotMeasureCount => Volatile.Read(ref _cannotMeasureCount);

        private int _cannotMeasureCount;

        /// <summary>How usable a replica is for a read, and its measured lag (long.MaxValue when unknown).</summary>
        /// <param name="replica">The replica.</param>
        /// <param name="lagMilliseconds">The lag, for ranking replicas when none is in date.</param>
        internal ReplicaFreshness Freshness(EndPoint replica, out long lagMilliseconds)
        {
            lagMilliseconds = 0;
            if (!Strict)
            {
                // the common case: nothing flagged, so nothing to look up
                if (_flagged.IsEmpty || !_flagged.TryGetValue(replica, out var flagged)) return ReplicaFreshness.InDate;
                return Classify(flagged, out lagMilliseconds);
            }

            if (!_replicas.TryGetValue(replica, out var state))
            {
                lagMilliseconds = long.MaxValue;
                return ReplicaFreshness.PastCutoff;
            }

            return Classify(state, out lagMilliseconds);
        }

        // On the routing path, so no lock: everything a read needs is one long, published whole by Publish. Volatile
        // reads and writes of 64-bit values are atomic even on 32-bit processors, so a read never sees half a sample.
        private ReplicaFreshness Classify(ReplicaState state, out long lagMilliseconds)
        {
            var packed = Volatile.Read(ref state.Packed);
            var lag = (packed >> FlagBits) & LagMask;

            // a frozen heartbeat must not pin a replica out of rotation, nor vouch for one
            if (lag == UnknownLag || IsExpired(packed, _clock()))
            {
                lagMilliseconds = long.MaxValue;
                return Unknown;
            }

            lagMilliseconds = lag == BeyondLag ? long.MaxValue : lag;
            if ((packed & PastCutoffBit) != 0) return ReplicaFreshness.PastCutoff;
            return (packed & LaggingBit) != 0 ? ReplicaFreshness.Lagging : ReplicaFreshness.InDate;
        }

        // The published sample, in one long: bit 0 lagging, bit 1 past the cutoff, then 30 bits of lag in milliseconds
        // (about 12 days; all ones is unknown, one less is "at least that", which is also how a replica not in sync
        // reads), then the 32-bit time the sample stops counting, on a wrapping millisecond clock - compared by
        // subtraction, as RespTopology's loading windows are, so the wrap does not matter.
        private const int FlagBits = 2;
        private const long LaggingBit = 1;
        private const long PastCutoffBit = 2;
        private const long LagMask = (1L << 30) - 1;
        private const long UnknownLag = LagMask;
        private const long BeyondLag = LagMask - 1;

        internal static long Pack(bool lagging, bool pastCutoff, long lag, long expiresAt)
        {
            var lagBits = lag < 0 ? UnknownLag : Math.Min(lag, BeyondLag);
            return ((long)unchecked((uint)expiresAt) << 32)
                | (lagBits << FlagBits)
                | (pastCutoff ? PastCutoffBit : 0)
                | (lagging ? LaggingBit : 0);
        }

        private static int ExpiresAt(long packed) => unchecked((int)((ulong)packed >> 32));

        private static bool IsExpired(long packed, long now) => unchecked((int)now - ExpiresAt(packed)) > 0;

        /// <summary>A <c>ROLE</c> is about to be sent to an endpoint; false if one is still outstanding, so none is.</summary>
        /// <param name="endpoint">The endpoint.</param>
        /// <remarks>
        /// A replica whose last <c>ROLE</c> has been outstanding for longer than the threshold is flagged as lagging
        /// by at least that long: a stalled replica does not answer until the stall ends. Every call to this that
        /// returns true must be matched by <see cref="EndProbe"/>, whatever the outcome.
        /// </remarks>
        internal bool BeginProbe(EndPoint endpoint)
        {
            var now = _clock();
            var probe = _probes.GetOrAdd(endpoint, static _ => new Probe());
            var sentAt = Interlocked.CompareExchange(ref probe.SentAt, now == 0 ? 1 : now, 0);
            if (sentAt == 0) return true;

            var waited = now - sentAt;
            if (waited > MaxLagMilliseconds && _replicas.TryGetValue(endpoint, out var state))
            {
                lock (state)
                {
                    if (state.IsReplica)
                    {
                        var atLeast = Math.Max(waited, state.LagMilliseconds);
                        AtLeast(endpoint, state, atLeast, atLeast, now, "no reply to ROLE");
                    }
                }
            }

            return false;
        }

        /// <summary>The probe sent after <see cref="BeginProbe"/> has finished, however it finished.</summary>
        internal void EndProbe(EndPoint endpoint)
        {
            if (_probes.TryGetValue(endpoint, out var probe)) Volatile.Write(ref probe.SentAt, 0);
        }

        /// <summary>Record what an endpoint's <c>ROLE</c> said.</summary>
        /// <param name="endpoint">The endpoint that answered.</param>
        /// <param name="reply">Its reply.</param>
        /// <param name="sentAt">When the command was sent, from <see cref="Clock"/>; stamps a primary's sample.</param>
        /// <param name="primary">For a replica, its primary in this client's own topology; null when unknown.</param>
        internal void OnRole(EndPoint endpoint, RespHandshake.RoleReply reply, long sentAt, EndPoint? primary)
        {
            if (endpoint is null) return;
            switch (reply.Role)
            {
                case RespEndpointRole.Primary:
                    OnPrimary(endpoint, reply.Offset, sentAt);
                    break;
                case RespEndpointRole.Replica:
                    OnReplica(endpoint, primary, reply.LinkConnected, reply.Offset);
                    break;
            }
        }

        /// <summary>
        /// Lag cannot be measured through an endpoint, or at all: <c>ROLE</c> was refused (an ACL, say - it is an
        /// <c>@admin</c> command) or is disabled in the command map. Logged once, as a warning, because the feature
        /// then quietly does something other than what was asked.
        /// </summary>
        /// <param name="reason">What went wrong, for the log.</param>
        internal void CannotMeasure(string reason)
        {
            Interlocked.Increment(ref _cannotMeasureCount);
            if (_log is null || Interlocked.Exchange(ref _cannotMeasureReported, 1) != 0) return;

            var consequence = Strict
                ? "replicas of unknown lag count as past maxReplicaFallbackLag, so PreferReplica reads go to the primary"
                : "replicas of unknown lag count as in date, so replica reads are not steered by lag";
            _log.LogWarningReplicaLagCannotMeasure(reason, consequence);
        }

        /// <summary>
        /// The one primary that has answered recently, when there is exactly one: how a standalone (or sentinel)
        /// replica is paired with its primary. Only endpoints this client dialled and that described themselves
        /// as primary count - never a primary named by a replica's <c>ROLE</c>, which is the replication layer's
        /// spelling of it (an IP, where we were given a host name; the address inside a container).
        /// </summary>
        /// <remarks>
        /// "Recently" is within the sample expiry, so a primary that has gone away (a failover, with the old one
        /// not back yet) stops counting without needing to be retired.
        /// </remarks>
        internal EndPoint? SoleLivePrimary()
        {
            var now = _clock();
            EndPoint? found = null;
            foreach (var pair in _primaries)
            {
                if (now - pair.Value.NewestTime > ExpiryMilliseconds) continue;
                if (found is not null) return null; // more than one: ambiguous
                found = pair.Key;
            }

            return found;
        }

        private void OnPrimary(EndPoint endpoint, long offset, long sentAt)
        {
            // it is a primary now: whatever it was measured as while a replica no longer applies
            if (_replicas.TryRemove(endpoint, out _)) _flagged.TryRemove(endpoint, out _);
            if (offset < 0) return;

            _primaries.GetOrAdd(endpoint, _ => new PrimaryHistory(HistoryLength)).Record(sentAt, offset);
        }

        private void OnReplica(EndPoint endpoint, EndPoint? primary, bool linkConnected, long offset)
        {
            // demoted: its history as a primary belongs to a stream it no longer leads
            _primaries.TryRemove(endpoint, out _);

            var now = _clock();
            var state = _replicas.GetOrAdd(endpoint, static _ => new ReplicaState());
            lock (state)
            {
                state.IsReplica = true;

                if (!linkConnected)
                {
                    // connecting or syncing: its data is of no known age, so it is lagging without a bound
                    AtLeast(endpoint, state, long.MaxValue, long.MaxValue, now, "not in sync with its primary");
                    return;
                }

                if (offset < 0 || primary is null || !_primaries.TryGetValue(primary, out var history))
                {
                    // nothing to measure against yet: unknown, which routing treats per Unknown
                    Unmeasured(endpoint, state, now);
                    return;
                }

                switch (history.TimeBehind(offset, now, out var lag, out var estimate))
                {
                    case PrimaryHistory.Verdict.Measured:
                        Measure(endpoint, state, lag, now);
                        break;
                    case PrimaryHistory.Verdict.OlderThanHistory when lag > MaxLagMilliseconds:
                        // behind everything we have recorded, which already spans the threshold: at least that old.
                        // Ranked by the estimate, so that of two replicas both behind the history, the one further
                        // behind is not chosen as often as the other
                        AtLeast(endpoint, state, estimate, lag, now, null);
                        break;
                    default:
                        // no history, or too short a one to say (just after connecting): behind it says only that the
                        // replica is at least a few moments old, which is no evidence of lag - so unknown, not lagging
                        Unmeasured(endpoint, state, now);
                        break;
                }
            }
        }

        // The three ways a replica's state changes, each called under lock(state).

        // A measured lag: judged against each threshold, with the hysteresis.
        private void Measure(EndPoint endpoint, ReplicaState state, long lag, long now)
            => Publish(
                endpoint,
                state,
                lag,
                Judge(state.Lagging, lag, MaxLagMilliseconds),
                Strict && Judge(state.PastCutoff, lag, CutoffMilliseconds),
                now,
                measured: true,
                detail: null);

        // A lower bound, already over MaxReplicaLag: lagging for certain. Past the cutoff too, whether or not the bound
        // reaches it: if it does, certainly; if not, the true lag is not known to be under it, and with a cutoff set
        // unknown counts as past it. What is published, for ranking, is the estimate (at least the bound); what is
        // logged is the bound.
        private void AtLeast(EndPoint endpoint, ReplicaState state, long estimate, long atLeast, long now, string? detail)
        {
            var described = atLeast == long.MaxValue ? detail : "at least " + atLeast + "ms" + (detail is null ? null : ", " + detail);
            Publish(endpoint, state, Math.Max(estimate, atLeast), lagging: true, pastCutoff: Strict, now, measured: false, described);
        }

        // Nothing usable: unknown, which routing treats per Unknown. Not logged as caught up - it has not.
        private void Unmeasured(EndPoint endpoint, ReplicaState state, long now)
            => Publish(endpoint, state, -1, lagging: false, pastCutoff: false, now, measured: false, detail: null);

        private static bool Judge(bool flagged, long lag, long threshold)
            => lag > threshold || (flagged && lag >= threshold * ClearRatio);

        private void Publish(EndPoint endpoint, ReplicaState state, long lag, bool lagging, bool pastCutoff, long now, bool measured, string? detail)
        {
            state.LagMilliseconds = lag;
            state.Lagging = lagging;
            state.PastCutoff = pastCutoff;

            // published whole, for Classify; the fields above are the writer's own, read only under the lock
            Volatile.Write(ref state.Packed, Pack(lagging, pastCutoff, lag, now + ExpiryMilliseconds));

            if (lagging || pastCutoff) _flagged.Set(endpoint, state);
            else _flagged.TryRemove(endpoint, out _);

            // transitions only: lagging when first flagged, caught up only on a measurement that says so
            if (lagging && !state.Reported)
            {
                state.Reported = true;
                _log?.LogInformationReplicaLagging(new(endpoint), Describe(lag, measured, detail), MaxLagMilliseconds);
            }
            else if (!lagging && measured && state.Reported)
            {
                state.Reported = false;
                _log?.LogInformationReplicaCaughtUp(new(endpoint), lag + "ms");
            }

            // a lower bound arrives already described ("at least ..."); only a measurement is the bare figure
            static string Describe(long lag, bool measured, string? detail)
            {
                if (lag == long.MaxValue) return detail is null ? "an unknown time" : "an unknown time (" + detail + ")";
                if (measured || detail is null) return lag + "ms";
                return detail;
            }
        }

        /// <summary>
        /// Once a heartbeat: drop the flags of replicas whose sample has expired (disconnected, say), so that routing
        /// stops looking them up. What they are judged as does not change: an expired sample already reads as unknown.
        /// </summary>
        internal void Sweep()
        {
            if (_flagged.IsEmpty) return;
            var now = _clock();
            foreach (var pair in _flagged)
            {
                // under the state's lock, so a sample published between the check and the removal is not lost
                lock (pair.Value)
                {
                    if (IsExpired(Volatile.Read(ref pair.Value.Packed), now)) _flagged.TryRemove(pair.Key, out _);
                }
            }
        }

        /// <summary>Forget an endpoint, when it is retired.</summary>
        internal void Forget(EndPoint endpoint)
        {
            _primaries.TryRemove(endpoint, out _);
            _replicas.TryRemove(endpoint, out _);
            _probes.TryRemove(endpoint, out _);
            _flagged.TryRemove(endpoint, out _);
        }

        /// <summary>For tests: the last measured lag of a replica, or null when unknown.</summary>
        internal long? LagForTest(EndPoint replica)
        {
            if (!_replicas.TryGetValue(replica, out var state)) return null;
            var lag = (Volatile.Read(ref state.Packed) >> FlagBits) & LagMask;
            return lag == UnknownLag ? null : lag;
        }

        /// <summary>For tests: whether routing would look a replica up, i.e. whether it is flagged.</summary>
        internal bool IsFlaggedForTest(EndPoint replica) => _flagged.TryGetValue(replica, out _);

        /// <summary>For tests: whether an endpoint has replica state (primaries should not).</summary>
        internal bool HasReplicaStateForTest(EndPoint endpoint) => _replicas.ContainsKey(endpoint);

        /// <summary>For tests: how many samples a primary's history has room for now.</summary>
        internal int? HistoryCapacityForTest(EndPoint primary) => _primaries.TryGetValue(primary, out var history) ? history.Capacity : null;

        private sealed class Probe
        {
            internal long SentAt; // 0 when none is outstanding; only through Interlocked / Volatile
        }

        private sealed class ReplicaState
        {
            // what routing reads: published by Publish, and after construction only ever accessed through Volatile
            internal long Packed = Pack(false, false, -1, 0);

            // the writer's own state, under lock(this)
            internal long LagMilliseconds = -1;
            internal bool Lagging;
            internal bool PastCutoff;
            internal bool IsReplica;
            internal bool Reported; // whether "lagging" was the last transition logged
        }

        /// <summary>A primary's recent offsets, each with when it was asked.</summary>
        /// <param name="limit">The most samples it will hold; it starts smaller and grows to this as it fills.</param>
        internal sealed class PrimaryHistory(int limit)
        {
            private long[] _times = new long[Math.Min(limit, 16)];
            private long[] _offsets = new long[Math.Min(limit, 16)];
            private int _next, _count;
            private long _newestTime = long.MinValue / 2;

            internal enum Verdict
            {
                NoHistory,
                Measured,
                OlderThanHistory,
            }

            /// <summary>When the newest sample was taken; far in the past when there is none.</summary>
            internal long NewestTime => Volatile.Read(ref _newestTime);

            internal int Capacity
            {
                get
                {
                    lock (this) return _times.Length;
                }
            }

            /// <summary>Record an offset; an offset that went backwards starts the history again.</summary>
            internal void Record(long time, long offset)
            {
                lock (this)
                {
                    if (_count != 0 && offset < _offsets[Newest]) _count = 0; // a new stream: the old history is not its history
                    if (_count == _times.Length && _times.Length < limit) Grow();

                    _times[_next] = time;
                    _offsets[_next] = offset;
                    _next = (_next + 1) % _times.Length;
                    if (_count < _times.Length) _count++;
                    Volatile.Write(ref _newestTime, time);
                }
            }

            // full, and allowed to be larger: the same samples, oldest first, in arrays twice the size (up to the limit)
            private void Grow()
            {
                var size = (int)Math.Min(limit, _times.Length * 2L);
                var times = new long[size];
                var offsets = new long[size];
                for (var i = 0; i < _count; i++)
                {
                    var from = (_next + i) % _times.Length; // full, so _next is the oldest
                    times[i] = _times[from];
                    offsets[i] = _offsets[from];
                }

                _times = times;
                _offsets = offsets;
                _next = _count;
            }

            private int Newest => (_next - 1 + _times.Length) % _times.Length;

            /// <summary>How long ago, at most, the primary was at a replica's offset.</summary>
            /// <param name="offset">The replica's offset.</param>
            /// <param name="now">The time the replica answered.</param>
            /// <param name="lag">
            /// The lag: an upper bound when measured (the replica holds everything the primary had when that sample was
            /// asked for, and nothing later is known); when older than the history, a lower bound.
            /// </param>
            /// <param name="estimate">
            /// When older than the history: the lower bound, plus how long the primary took to write the bytes the
            /// replica is short of the oldest sample, at the rate the history shows. For ranking replicas that are both
            /// behind the history, which the bound alone cannot tell apart. Otherwise the lag.
            /// </param>
            internal Verdict TimeBehind(long offset, long now, out long lag, out long estimate)
            {
                lock (this)
                {
                    lag = estimate = 0;
                    if (_count == 0) return Verdict.NoHistory;

                    // the latest sample the replica has reached: its data is no older than that sample. That includes
                    // the newest: a replica at or past it is caught up with what we have seen, but the primary may
                    // have moved on since, so it is still "no older than the newest sample", not "not behind at all"
                    for (var i = 0; i < _count; i++)
                    {
                        var index = (Newest - i + _times.Length) % _times.Length;
                        if (_offsets[index] <= offset)
                        {
                            lag = estimate = Math.Max(0, now - _times[index]);
                            return Verdict.Measured;
                        }
                    }

                    var oldest = (Newest - (_count - 1) + _times.Length) % _times.Length;
                    lag = estimate = Math.Max(0, now - _times[oldest]);

                    var bytes = _offsets[Newest] - _offsets[oldest];
                    var millis = _times[Newest] - _times[oldest];
                    if (bytes > 0 && millis > 0)
                    {
                        var extra = (double)(_offsets[oldest] - offset) * millis / bytes;
                        estimate = extra >= long.MaxValue - lag ? long.MaxValue : lag + (long)extra;
                    }

                    return Verdict.OlderThanHistory;
                }
            }
        }
    }
}
