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

        private static readonly double TimestampToMilliseconds = 1000.0 / Stopwatch.Frequency;

        private readonly ConcurrentDictionary<EndPoint, PrimaryHistory> _primaries = new();
        private readonly ConcurrentDictionary<EndPoint, ReplicaState> _replicas = new();

        // the replicas currently flagged, lagging or past the cutoff: empty in the healthy case, which is what
        // lets routing skip the lookups (SparseConcurrentMap, for the reason RespTopology's maps are: an empty
        // ConcurrentDictionary answers IsEmpty by taking its locks)
        private readonly SparseConcurrentMap<EndPoint, ReplicaState> _flagged = new();

        private readonly Func<long> _clock;
        private readonly ILogger? _log;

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
            HistoryLength = (int)Math.Min(256, Math.Max(4, (window / HeartbeatMilliseconds) + 2));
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

        /// <summary>How many samples each primary's history holds.</summary>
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

        // On the routing path, so no lock: everything a read needs is one long, published whole by Update. Volatile
        // reads and writes of 64-bit values are atomic even on 32-bit processors, so a read never sees half a sample.
        private ReplicaFreshness Classify(ReplicaState state, out long lagMilliseconds)
        {
            var packed = Volatile.Read(ref state.Packed);
            var lag = (packed >> FlagBits) & LagMask;

            // a frozen heartbeat must not pin a replica out of rotation, nor vouch for one
            if (lag == UnknownLag || unchecked((int)_clock() - ExpiresAt(packed)) > 0)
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

        /// <summary>A <c>ROLE</c> is about to be sent to an endpoint; false if one is still outstanding, so none is.</summary>
        /// <param name="endpoint">The endpoint.</param>
        /// <remarks>
        /// A replica whose last <c>ROLE</c> has been outstanding for longer than the threshold is flagged as lagging
        /// by at least that long: a stalled replica does not answer until the stall ends.
        /// </remarks>
        internal bool BeginProbe(EndPoint endpoint)
        {
            var now = _clock();
            var state = _replicas.GetOrAdd(endpoint, static _ => new ReplicaState());
            lock (state)
            {
                if (state.ProbeSentAt == 0)
                {
                    state.ProbeSentAt = now == 0 ? 1 : now;
                    return true;
                }

                var waited = now - state.ProbeSentAt;
                if (waited > MaxLagMilliseconds && state.IsReplica)
                {
                    Update(endpoint, state, Math.Max(waited, state.LagMilliseconds), now, forced: false);
                }

                return false;
            }
        }

        /// <summary>The probe sent by <see cref="BeginProbe"/> failed or was abandoned.</summary>
        internal void EndProbe(EndPoint endpoint)
        {
            if (_replicas.TryGetValue(endpoint, out var state))
            {
                lock (state) state.ProbeSentAt = 0;
            }
        }

        /// <summary>Record what an endpoint's <c>ROLE</c> said.</summary>
        /// <param name="endpoint">The endpoint that answered.</param>
        /// <param name="reply">Its reply.</param>
        /// <param name="sentAt">When the command was sent, from <see cref="Now"/>; stamps a primary's sample.</param>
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
                default:
                    EndProbe(endpoint);
                    break;
            }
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
                state.ProbeSentAt = 0;
                state.IsReplica = true;

                if (!linkConnected)
                {
                    // connecting or syncing: its data is of no known age, so it is lagging without a bound
                    Update(endpoint, state, long.MaxValue, now, forced: true);
                    return;
                }

                if (offset < 0 || primary is null || !_primaries.TryGetValue(primary, out var history))
                {
                    // nothing to measure against yet: unknown, which routing treats per Unknown
                    Update(endpoint, state, -1, now, forced: false);
                    return;
                }

                switch (history.TimeBehind(offset, now, out var lag))
                {
                    case PrimaryHistory.Verdict.Measured:
                        Update(endpoint, state, lag, now, forced: false);
                        break;
                    case PrimaryHistory.Verdict.OlderThanHistory:
                        // behind everything we have recorded: at least that old, and treated as behind both
                        // thresholds - the safe way to err, and it clears on the next sample if it was marginal
                        Update(endpoint, state, lag, now, forced: true);
                        break;
                    default:
                        Update(endpoint, state, -1, now, forced: false);
                        break;
                }
            }
        }

        // called under lock(state)
        private void Update(EndPoint endpoint, ReplicaState state, long lag, long now, bool forced)
        {
            var wasLagging = state.Lagging;
            state.LagMilliseconds = lag;

            if (lag < 0)
            {
                state.Lagging = state.PastCutoff = false;
            }
            else
            {
                state.Lagging = Judge(state.Lagging, lag, MaxLagMilliseconds, forced);
                state.PastCutoff = Strict && Judge(state.PastCutoff, lag, CutoffMilliseconds, forced);
            }

            // published whole, for Classify; the fields above are the writer's own, read only under the lock
            Volatile.Write(ref state.Packed, Pack(state.Lagging, state.PastCutoff, lag, now + ExpiryMilliseconds));

            if (state.Lagging || state.PastCutoff) _flagged.Set(endpoint, state);
            else _flagged.TryRemove(endpoint, out _);

            if (_log is not null && wasLagging != state.Lagging)
            {
                if (state.Lagging)
                {
                    _log.LogInformationReplicaLagging(new(endpoint), lag == long.MaxValue ? "unknown (not in sync)" : lag + "ms", MaxLagMilliseconds);
                }
                else
                {
                    _log.LogInformationReplicaCaughtUp(new(endpoint), lag < 0 ? "unknown" : lag + "ms");
                }
            }

            static bool Judge(bool flagged, long lag, long threshold, bool forced)
                => forced || lag > threshold || (flagged && lag >= threshold * ClearRatio);
        }

        /// <summary>Forget an endpoint, when it is retired.</summary>
        internal void Forget(EndPoint endpoint)
        {
            _primaries.TryRemove(endpoint, out _);
            _replicas.TryRemove(endpoint, out _);
            _flagged.TryRemove(endpoint, out _);
        }

        /// <summary>For tests: the last measured lag of a replica, or null when unknown.</summary>
        internal long? LagForTest(EndPoint replica)
        {
            if (!_replicas.TryGetValue(replica, out var state)) return null;
            var lag = (Volatile.Read(ref state.Packed) >> FlagBits) & LagMask;
            return lag == UnknownLag ? null : lag;
        }

        private sealed class ReplicaState
        {
            // what routing reads: published by Update, and after construction only ever accessed through Volatile
            internal long Packed = Pack(false, false, -1, 0);

            // the writer's own state, under lock(this)
            internal long LagMilliseconds = -1;
            internal long ProbeSentAt;
            internal bool Lagging;
            internal bool PastCutoff;
            internal bool IsReplica;
        }

        /// <summary>A primary's recent offsets, each with when it was asked.</summary>
        internal sealed class PrimaryHistory(int capacity)
        {
            private readonly long[] _times = new long[capacity];
            private readonly long[] _offsets = new long[capacity];
            private int _next, _count;

            internal enum Verdict
            {
                NoHistory,
                Measured,
                OlderThanHistory,
            }

            /// <summary>Record an offset; an offset that went backwards starts the history again.</summary>
            internal void Record(long time, long offset)
            {
                lock (this)
                {
                    if (_count != 0 && offset < _offsets[Newest]) _count = 0; // a new stream: the old history is not its history
                    _times[_next] = time;
                    _offsets[_next] = offset;
                    _next = (_next + 1) % _times.Length;
                    if (_count < _times.Length) _count++;
                }
            }

            private int Newest => (_next - 1 + _times.Length) % _times.Length;

            /// <summary>How long ago the primary was at a replica's offset.</summary>
            /// <param name="offset">The replica's offset.</param>
            /// <param name="now">The time the replica answered.</param>
            /// <param name="lag">The lag; when older than the history, the lower bound.</param>
            internal Verdict TimeBehind(long offset, long now, out long lag)
            {
                lock (this)
                {
                    lag = 0;
                    if (_count == 0) return Verdict.NoHistory;

                    // the latest sample the replica has reached: its data is no older than that sample
                    for (var i = 0; i < _count; i++)
                    {
                        var index = (Newest - i + _times.Length) % _times.Length;
                        if (_offsets[index] <= offset)
                        {
                            lag = i == 0 ? 0 : Math.Max(0, now - _times[index]);
                            return Verdict.Measured;
                        }
                    }

                    var oldest = (Newest - (_count - 1) + _times.Length) % _times.Length;
                    lag = Math.Max(0, now - _times[oldest]);
                    return Verdict.OlderThanHistory;
                }
            }
        }
    }
}
