using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Threading;

namespace StackExchange.Redis
{
    /// <summary>What the client knows about whether it is talking to a cluster.</summary>
    /// <remarks>
    /// <b>Three states, not two</b>, because "we have not found out yet" behaves differently from both
    /// answers: see <see cref="RespTopology"/>.
    /// </remarks>
    internal enum RespClusterState
    {
        /// <summary>Nobody has connected yet, so nobody knows.</summary>
        Unknown = 0,

        /// <summary>Known not to be a cluster; slots mean nothing and cost nothing.</summary>
        No = 1,

        /// <summary>Known to be a cluster; slots decide routing.</summary>
        Yes = 2,
    }

    /// <summary>Which side of a replication pair an endpoint is, as far as the core has been told.</summary>
    /// <remarks>
    /// <b>Three states again, and for the same reason <see cref="RespClusterState"/> has three.</b> "We
    /// have not asked" is not "it is a primary": a <see cref="CommandFlags.DemandReplica"/> answered from
    /// a default of <see cref="Primary"/> would silently send a read to the wrong side, where answered
    /// from <see cref="Unknown"/> it defers to whoever does know.
    /// </remarks>
    internal enum RespEndpointRole
    {
        /// <summary>Nobody has said.</summary>
        Unknown = 0,

        /// <summary>Accepts writes; the owner of its slots.</summary>
        Primary = 1,

        /// <summary>Replicates a primary; may serve reads.</summary>
        Replica = 2,
    }

    /// <summary>
    /// What the client currently believes about the shape of the server it is talking to.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A mutable cell rather than a value, because the answer is not known when it is first needed.</b>
    /// A multiplexer can be constructed - and <c>GetDatabase()</c> called, and a context built and
    /// memoised - while still disconnected, at which point nobody knows whether this is a cluster. Baking
    /// the answer into the context at that moment means a deployment that turns out to be a cluster is
    /// routed as if it were not, permanently, because the context is cached for the life of the
    /// multiplexer.
    /// </para>
    /// <para>
    /// <b>And three states rather than two, which is the part that is easy to get wrong.</b> With a plain
    /// bool defaulting to "not a cluster", a request rendered before the answer arrived carries no slot -
    /// so when the answer does arrive, that request cannot be routed and has to be sent somewhere
    /// arbitrary and corrected by a redirect. <see cref="RespClusterState.Unknown"/> instead computes
    /// slots <i>speculatively</i>: the cost is a hash per key during the brief window before the first
    /// connection reports back, and in exchange there is no window in which a request exists that cannot
    /// be routed.
    /// </para>
    /// <para>
    /// Note the asymmetry between the two questions, which is why there are two properties rather than
    /// one. <see cref="NeedsSlots"/> is "might this matter?" and is true while unknown, because computing
    /// a slot nobody needs is merely wasted work. <see cref="RoutesBySlot"/> is "does this decide where
    /// the command goes?" and is false while unknown, because acting on a guess is not wasted work, it is
    /// wrong.
    /// </para>
    /// <para>
    /// <b>Read on the hot path</b> - every key written to a request consults <see cref="NeedsSlots"/> -
    /// so it is one volatile int and no indirection beyond that.
    /// </para>
    /// <para>
    /// <b>The alternative, and why it is not what this does yet.</b> The simpler design is to compute no
    /// slots while unknown, route those commands anywhere, and let <c>-MOVED</c> correct them: no
    /// speculative hashing, no third state. That is very likely the right end state - redirect handling
    /// is needed <i>regardless</i>, because a reshard moves slots under a running client and no amount of
    /// care at connection time helps with that. But the core has no redirect handling at all today,
    /// so "let MOVED do the thing" is a promise rather than a mechanism: those commands would surface the
    /// redirect to the caller as an error. The speculative hash is how this window is made correct
    /// <i>before</i> that exists, and <see cref="RespClusterState.Unknown"/> is deletable once it does.
    /// </para>
    /// <para>
    /// <b>The redirect cost is ordering, but only at the boundary.</b> The blunt version of this claim -
    /// "a redirect loses ordering" - is wrong, and it is worth writing down why. If a redirect is handled
    /// <i>in the IO loop</i>, in reply order, then commands that were redirected <i>together</i> keep
    /// their order: they were sent to the wrong node in order, that node answers <c>-MOVED</c> to each in
    /// that same order, and re-enqueueing as the replies arrive puts them on the new connection in the
    /// caller's original order. (Resubmitting from arbitrary threads would lose it even here, so "in the
    /// IO loop" is doing real work in that sentence.)
    /// </para>
    /// <para>
    /// What genuinely inverts is the <b>mixed</b> case, which is exactly the discovery boundary: one
    /// command issued while the topology was unknown takes the slow path - wrong node, redirect, new
    /// connection - while the next, issued a moment later with the answer in hand, goes straight to the
    /// owner. A caller issuing <c>INCR k</c> then <c>GET k</c> across that boundary can have the
    /// <c>GET</c> complete while the <c>INCR</c> is still in flight, and read the value from before its
    /// own write.
    /// </para>
    /// <para>
    /// <b>What keeps this design out of that case is an invariant, and it should be stated rather than
    /// relied on quietly:</b> <see cref="RespClusterState.Unknown"/> means no connection has reported
    /// yet, which in practice means there is no connection - so commands issued then are <i>backlogged,
    /// not sent</i>, and drain in arrival order once the topology is known and their speculative slots
    /// become meaningful. No redirect, no inversion. The invariant breaks if a connection is ever brought
    /// up and used while its server type is still unset, so whoever owns an endpoint must set the topology
    /// as part of bringing a connection up, <b>before</b> draining the backlog.
    /// </para>
    /// </remarks>
    internal sealed class RespTopology
    {
        private int _state;

        /// <summary>Create a topology cell, optionally with what is already known.</summary>
        /// <param name="state">What is known now; <see cref="RespClusterState.Unknown"/> if nothing is.</param>
        internal RespTopology(RespClusterState state = RespClusterState.Unknown) => _state = (int)state;

        /// <summary>Create a topology cell from a known server type.</summary>
        /// <param name="serverType">The server type.</param>
        internal RespTopology(ServerType serverType)
            => _state = (int)(serverType == ServerType.Cluster ? RespClusterState.Yes : RespClusterState.No);

        /// <summary>What is currently known.</summary>
        internal RespClusterState State
        {
            get => (RespClusterState)Volatile.Read(ref _state);
            set => Volatile.Write(ref _state, (int)value);
        }

        /// <summary>Record what a connection reported.</summary>
        /// <param name="serverType">The server type the handshake or configuration discovered.</param>
        /// <remarks>
        /// <para>
        /// <b>The transition this is designed around is <see cref="RespClusterState.Unknown"/> to known,
        /// and only that one.</b> A deployment that genuinely changes between cluster and not is a
        /// reconfiguration, and reconfigurations are expected to be disruptive - in-flight commands may be
        /// routed on the old answer, get redirected or fail, and be retried. That is a bump, and bumps are
        /// acceptable there; designing the hot path around making them seamless would be paying, on every
        /// command forever, for something that happens approximately never.
        /// </para>
        /// <para>
        /// So this is written to be called repeatedly with the same answer, and it is not an error to
        /// change it - but nothing downstream promises to make a change graceful.
        /// </para>
        /// </remarks>
        internal void OnServerType(ServerType serverType)
            => State = serverType == ServerType.Cluster ? RespClusterState.Yes : RespClusterState.No;

        /// <summary>
        /// Whether a key's hash slot should be computed - true unless we know it cannot matter.
        /// </summary>
        /// <remarks>
        /// Speculative while unknown. A slot computed and never used costs a hash; a slot NOT computed and
        /// then needed cannot be recovered, because by then the request is rendered and the key bytes have
        /// been handed on.
        /// </remarks>
        internal bool NeedsSlots => RefusesCrossSlot || (RespClusterState)Volatile.Read(ref _state) != RespClusterState.No;

        /// <summary>
        /// Whether a multi-key command whose keys hash to different slots is refused client-side even though
        /// nothing routes by slot: twemproxy, fixed for the life of the multiplexer.
        /// </summary>
        /// <remarks>
        /// v3's <c>ServerSelectionStrategy</c> did this for <see cref="ServerType.Twemproxy"/>. Twemproxy shards
        /// by its own hash, not the cluster one, but hash tags mean the same to both - so the cluster slot is a
        /// close enough proxy for "these keys might live on different backends", which twemproxy only handles
        /// for the commands it knows how to split. Keeps <see cref="NeedsSlots"/> true, so the slot is
        /// computed.
        /// </remarks>
        internal bool RefusesCrossSlot { get; init; }

        /// <summary>Whether the slot decides which endpoint serves the command.</summary>
        /// <remarks>False while unknown: routing on a guess is wrong, not merely wasteful.</remarks>
        /// <summary>Whether commands are routed by slot: a cluster, <b>with a slot map</b>.</summary>
        /// <remarks>
        /// A server <i>saying</i> it is a cluster is not enough (main #3285, #3284): proxied deployments announce
        /// "cluster" in <c>HELLO</c> while refusing every <c>CLUSTER</c> subcommand, and with no map the only
        /// thing cluster routing would add is refusing cross-slot commands client-side that the proxy would have
        /// accepted. So until a map exists - from the handshake, a refresh, or a <c>-MOVED</c> - routing falls to
        /// the selector as it does for a standalone server; the map is never cleared once populated, so an
        /// established cluster whose refresh is refused keeps routing as one. <see cref="NeedsSlots"/> is the
        /// other question - "might this be a cluster?" - and stays true here so slots are still computed and
        /// asked for.
        /// </remarks>
        internal bool RoutesBySlot => (RespClusterState)Volatile.Read(ref _state) == RespClusterState.Yes && Volatile.Read(ref _slots) is not null;

        /// <summary>The server type, as far as anyone knows.</summary>
        internal ServerType ServerType => RoutesBySlot ? ServerType.Cluster : ServerType.Standalone;

        // ---- the slot map -------------------------------------------------------------------------------

        /// <summary>Who serves one contiguous run of slots.</summary>
        /// <remarks>
        /// <b>One instance per range, referenced from every slot in it</b>, so a three-primary cluster is
        /// three objects behind 16,384 references rather than 16,384 objects - and so a read is an index
        /// and a field, with no search and no lock.
        /// <para>
        /// Immutable, which is what lets the whole answer for a slot - primary AND its replicas - be
        /// swapped with one reference write. A mutable pair would let a reader see a new primary beside
        /// the old primary's replicas, which is a routing table nobody ever published.
        /// </para>
        /// </remarks>
        internal sealed class SlotOwners
        {
            internal SlotOwners(EndPoint primary, EndPoint[]? replicas)
            {
                Primary = primary;
                Replicas = replicas is { Length: > 0 } ? replicas : Array.Empty<EndPoint>();
            }

            /// <summary>The endpoint that accepts writes for these slots.</summary>
            internal EndPoint Primary { get; }

            /// <summary>The endpoints replicating them; empty, never null.</summary>
            internal EndPoint[] Replicas { get; }
        }

        /// <summary>Who owns each slot, or null while nothing has said.</summary>
        /// <remarks>
        /// <b>The core's own map, and the point of it is that it is its own.</b> Routing used to resolve a
        /// slot through <c>ServerSelectionStrategy</c>, whose map is a <c>ServerEndPoint[]</c> filled from a
        /// <c>CLUSTER NODES</c> that the v3 core issued during its auto-configure - so while v3's bridges
        /// still ran alongside the core could not route until the other had connected, and both had to stay up for every
        /// command. That one fact is behind every symptom in section 9a.
        /// <para>
        /// Endpoints rather than executors: an executor is created on demand and may be retired, while the
        /// answer "slot 42 lives at 127.0.0.1:7001" outlives both. Allocated on first write, because a
        /// standalone deployment never needs 16,384 of anything.
        /// </para>
        /// </remarks>
        private SlotOwners?[]? _slots;

        /// <summary>Whether something has suggested the slot map is out of date.</summary>
        /// <remarks>
        /// <b>The reason a connection re-asks, rather than the connection itself being the reason.</b> Every
        /// handshake used to issue <c>CLUSTER SLOTS</c>, so a six-node cluster paid six probes to learn one
        /// map - eleven with a subscription connection to each - and every reconnect paid again. Worse than
        /// the round trips, two nodes mid-reshard answer differently, so the map flapped between their views
        /// for no reason but the order sockets happened to open.
        /// <para>
        /// A redirect is the honest signal: the server has just said a slot is not where we thought. Set
        /// there, cleared by the probe that acts on it.
        /// </para>
        /// </remarks>
        internal bool SlotMapSuspect
        {
            get => Volatile.Read(ref _slotMapSuspect) != 0;
            set => Volatile.Write(ref _slotMapSuspect, value ? 1 : 0);
        }

        private int _slotMapSuspect;

        /// <summary>Whether the core has a slot map of its own yet.</summary>
        /// <remarks>
        /// The caller falls back to the selector while this is false, which is what let the map be adopted
        /// before it was complete: an empty map routes as the selector does rather than routing wrongly.
        /// </remarks>
        internal bool HasSlotMap => Volatile.Read(ref _slots) is not null;

        /// <summary>Who serves a slot, or null if the core has not been told.</summary>
        /// <param name="slot">The hash slot.</param>
        internal SlotOwners? Owners(int slot)
        {
            var map = Volatile.Read(ref _slots);
            return map is null || (uint)slot >= (uint)map.Length ? null : Volatile.Read(ref map[slot]);
        }

        /// <summary>The endpoint that owns a slot, or null if the core has not been told.</summary>
        /// <param name="slot">The hash slot.</param>
        internal EndPoint? SlotOwner(int slot) => Owners(slot)?.Primary;

        /// <summary>Record who serves an inclusive range of slots.</summary>
        /// <param name="from">First slot, inclusive.</param>
        /// <param name="to">Last slot, inclusive.</param>
        /// <param name="primary">The endpoint accepting writes for them.</param>
        /// <param name="replicas">The endpoints replicating it, if any.</param>
        /// <remarks>
        /// Written per slot rather than as ranges because reads are on the command path and must be an
        /// index, not a search; 16,384 references is 128KB once per deployment.
        /// <para>
        /// The roles fall out of the same reply, and are recorded here rather than by the caller so that
        /// "what the map says" and "what role an endpoint has" cannot disagree - a keyless
        /// <c>PreferReplica</c> and a keyed one would otherwise be answered from two sources.
        /// </para>
        /// </remarks>
        internal void SetSlotRange(int from, int to, EndPoint primary, EndPoint[]? replicas = null)
        {
            if (primary is null || from < 0 || to < from || to >= RedisClusterSlotCount) return;

            var map = Volatile.Read(ref _slots);
            if (map is null)
            {
                var created = new SlotOwners?[RedisClusterSlotCount];
                map = Interlocked.CompareExchange(ref _slots, created, null) ?? created;
            }

            var owners = new SlotOwners(primary, replicas);
            for (var slot = from; slot <= to; slot++) Volatile.Write(ref map[slot], owners);

            OnRole(primary, RespEndpointRole.Primary);
            _primaryOfReplica.TryRemove(primary, out _); // promoted, if it was a replica: no longer anybody's
            foreach (var replica in owners.Replicas)
            {
                OnRole(replica, RespEndpointRole.Replica);
                _primaryOfReplica[replica] = primary;
            }

            SlotMapSuspect = false; // answered by whoever just told us
        }

        /// <summary>Whether the slot map names an endpoint as the owner or a replica of any slot.</summary>
        /// <param name="endpoint">The endpoint.</param>
        /// <returns>Whether it serves anything; true when there is no map to judge by.</returns>
        /// <remarks>
        /// The definition of a cluster node that is "known but inert": discovery registers a node that serves
        /// no slots so it stays addressable, and deliberately does not dial it, because nothing would ever be
        /// routed there. Answered from the map rather than from the node's own <c>CLUSTER NODES</c> view,
        /// because a node nobody has connected to has no view - and a slot-serving node not yet dialled must
        /// not be mistaken for an inert one.
        /// </remarks>
        internal bool ServesAnySlot(EndPoint endpoint)
        {
            var map = Volatile.Read(ref _slots);
            if (map is null || endpoint is null) return true;

            SlotOwners? previous = null;
            foreach (var owners in map)
            {
                // ranges share one SlotOwners instance, so consecutive repeats are skipped cheaply
                if (owners is null || ReferenceEquals(owners, previous)) continue;
                previous = owners;

                if (Equals(owners.Primary, endpoint)) return true;
                foreach (var replica in owners.Replicas)
                {
                    if (Equals(replica, endpoint)) return true;
                }
            }

            return false;
        }

        /// <summary>One slot from each shard: the first slot each primary serves, in slot order.</summary>
        /// <returns>The slots; or null when there is no map, or any slot has no owner.</returns>
        /// <remarks>
        /// <para>
        /// For the commands that answer about a node's whole keyspace (<c>DBSIZE</c>, <c>FLUSHDB</c>, <c>SCAN</c>):
        /// sent once to each shard, routed by the slot returned here, they cover the database once. Grouped by
        /// primary rather than by range, because one primary can serve several ranges, and asking it twice would
        /// count its keys twice.
        /// </para>
        /// <para>
        /// <b>A gap is null, not a shorter list.</b> A slot nobody owns is keys nobody can be asked about, and an
        /// answer that silently left them out would look complete.
        /// </para>
        /// </remarks>
        internal List<int>? ShardSlots()
        {
            var map = Volatile.Read(ref _slots);
            if (map is null) return null;

            var primaries = new HashSet<EndPoint>();
            var slots = new List<int>();
            SlotOwners? previous = null;
            for (var slot = 0; slot < map.Length; slot++)
            {
                var owners = Volatile.Read(ref map[slot]);
                if (owners is null) return null;

                // ranges share one SlotOwners instance, so consecutive repeats are skipped cheaply
                if (ReferenceEquals(owners, previous)) continue;
                previous = owners;
                if (primaries.Add(owners.Primary)) slots.Add(slot);
            }

            return slots;
        }

        /// <summary>Move a single slot, as a <c>MOVED</c> says to.</summary>
        /// <param name="slot">The slot that moved.</param>
        /// <param name="endpoint">Where the server says it went.</param>
        /// <remarks>
        /// <b>Only when a map already exists.</b> One <c>MOVED</c> is evidence about one slot, not grounds
        /// to invent a map in which every other slot is unknown - that would flip routing from "ask the
        /// selector" to "ask a map that knows almost nothing", which is worse than not having one.
        /// <para>
        /// The new owner arrives with no replicas, and inventing some would be worse than having none: a
        /// <c>MOVED</c> names one endpoint, and carrying the OLD range's replicas across would point
        /// replica reads at nodes that no longer replicate this slot. They come back with the next
        /// <c>CLUSTER SLOTS</c>; until then a replica preference resolves to the primary, which is what
        /// "prefer" means.
        /// </para>
        /// </remarks>
        internal void OnSlotMoved(int slot, EndPoint endpoint)
        {
            var map = Volatile.Read(ref _slots);
            if (map is not null && (uint)slot < (uint)map.Length && endpoint is not null)
            {
                Volatile.Write(ref map[slot], new SlotOwners(endpoint, null));
                OnRole(endpoint, RespEndpointRole.Primary);

                // one slot is corrected; the rest of the map came from the same reply and is now suspect,
                // so the next connection re-asks instead of trusting it indefinitely
                SlotMapSuspect = true;
            }
        }

        // ---- roles --------------------------------------------------------------------------------------

        /// <summary>What role each endpoint plays, as far as anyone has said.</summary>
        /// <remarks>
        /// <b>Separate from the slot map because the question outlives it.</b> A standalone primary/replica
        /// pair has no slots at all and still has to answer <see cref="CommandFlags.PreferReplica"/>, and a
        /// keyless command in a cluster has no slot to look the answer up by.
        /// </remarks>
        private readonly SparseConcurrentMap<EndPoint, RespEndpointRole> _roles = new();

        /// <summary>The endpoints known to be replicas, for choosing one without a slot.</summary>
        /// <remarks>
        /// A snapshot array rather than a filter over <see cref="_roles"/>: the read is on the routing path
        /// and wants an index, while the write happens once per endpoint per discovery. Replaced wholesale
        /// so a reader either sees the old set or the new one, never a half-built one.
        /// </remarks>
        private EndPoint[] _replicaSet = Array.Empty<EndPoint>();

        /// <summary>Whether it is worth asking a standalone server which side of a pair it is.</summary>
        /// <remarks>
        /// <b>A cost guard, not a correctness one.</b> The cluster map reports roles for free, inside a
        /// reply that is being read anyway; a standalone server needs its own <c>INFO REPLICATION</c>, one
        /// per connection. With a single endpoint configured there is nothing to prefer a replica OVER, so
        /// that round trip buys a fact routing cannot act on - and it would be paid on every connection.
        /// </remarks>
        internal bool WantsRoles { get; set; }

        /// <summary>Whether anything is known about any endpoint's role.</summary>
        /// <remarks>
        /// False means "defer to whoever does know" rather than "there are no replicas". Asked per keyless
        /// <see cref="CommandFlags.PreferAny"/> command, hence a map whose emptiness is a single read.
        /// </remarks>
        internal bool HasRoles => !_roles.IsEmpty;

        /// <summary>What role an endpoint plays, as far as anyone has said.</summary>
        /// <param name="endpoint">The endpoint.</param>
        internal RespEndpointRole RoleOf(EndPoint endpoint)
            => endpoint is not null && _roles.TryGetValue(endpoint, out var role) ? role : RespEndpointRole.Unknown;

        /// <summary>The endpoints currently believed to be replicas.</summary>
        internal EndPoint[] Replicas => Volatile.Read(ref _replicaSet);

        /// <summary>Endpoints that must not be chosen for new work, and why.</summary>
        /// <remarks>
        /// <b>Ownership and usability are different questions, and the slot map only answers the first.</b>
        /// The map says which endpoint SERVES a slot; it says nothing about whether that endpoint may be
        /// used right now - it may be retiring, redundant, the wrong server type for this deployment, or
        /// being migrated away from. Routing from ownership alone sent work to a retired server and to one
        /// mid-maintenance, which is how this gap was found: it is the second of the two blockers on
        /// removing the fallback to <c>ServerSelectionStrategy</c>, and the one that survived eager connect.
        /// <para>
        /// <b>Pushed rather than polled.</b> These are decisions the client makes about a server - during
        /// reconfiguration, retirement, a maintenance notification - rather than facts read from it, so
        /// there is nothing to discover on a handshake. The decisions are still <c>ServerEndPoint</c>'s,
        /// made during reconfiguration, and arrive here as they are made; if they move here, nothing about
        /// the reading side changes.
        /// </para>
        /// </remarks>
        // a SparseConcurrentMap, not a ConcurrentDictionary: HasUnselectable is asked per routed command, and an empty
        // ConcurrentDictionary answers IsEmpty by taking every one of its locks
        private readonly SparseConcurrentMap<EndPoint, bool> _unselectable = new();

        /// <summary>Whether an endpoint may be chosen for new work.</summary>
        /// <param name="endpoint">The endpoint.</param>
        /// <remarks>
        /// Silent on whether it is CONNECTED, which is a separate question with a separate answer
        /// (<see cref="RespConnectionState"/>): an endpoint nothing has dialled yet is perfectly
        /// selectable, and one that is connected may still be retiring.
        /// </remarks>
        internal bool IsSelectable(EndPoint endpoint)
        {
            if (endpoint is null) return false;

            // per routed command, and nothing is barred nearly always: two reads, rather than hashing the endpoint
            // for two lookups that cannot find anything
            if (_unselectable.IsEmpty && _loadingUntil.IsEmpty) return true;
            return !_unselectable.ContainsKey(endpoint) && !IsLoadingSuppressed(endpoint);
        }

        /// <summary>Whether anything at all is currently barred, so the common case can skip the check.</summary>
        internal bool HasUnselectable => !_unselectable.IsEmpty || !_loadingUntil.IsEmpty;

        /// <summary>How long a replica that answered <c>-LOADING</c> is left out of selection.</summary>
        /// <remarks>
        /// A probe interval rather than a state: nothing tells the client when loading ends, so the replica is
        /// simply offered work again once the window passes, and a replica still loading answers <c>-LOADING</c>
        /// again and re-opens it. The figure is main's (#3382).
        /// </remarks>
        internal const int LoadingProbeIntervalMilliseconds = 2000;

        // endpoint => the Environment.TickCount at which it may be selected again; empty in the common case, so
        // the selectability check costs one read until a replica has actually said -LOADING. That read is why this
        // is a SparseConcurrentMap: IsSelectable runs per routed command, and an empty ConcurrentDictionary answers
        // IsEmpty by taking every one of its locks (in a VM, 38-64% of concurrent throughput, from 4.0.183 to rc1)
        private readonly SparseConcurrentMap<EndPoint, int> _loadingUntil = new();

        /// <summary>Leave a replica that answered <c>-LOADING</c> out of selection for a probe interval.</summary>
        /// <param name="endpoint">The replica.</param>
        /// <remarks>
        /// A decision the client makes about a server, so pushed here like the others - but timed, which the
        /// others are not, and kept apart from them so that expiring it cannot clear a retirement.
        /// </remarks>
        internal void SuppressWhileLoading(EndPoint endpoint)
        {
            if (endpoint is null) return;
            _loadingUntil.Set(endpoint, unchecked(Environment.TickCount + LoadingProbeIntervalMilliseconds));
        }

        private bool IsLoadingSuppressed(EndPoint endpoint)
        {
            if (_loadingUntil.IsEmpty || !_loadingUntil.TryGetValue(endpoint, out var until)) return false;
            if (unchecked(Environment.TickCount - until) < 0) return true;

            // expired: remove THIS entry only, so a refresh that raced in is kept
            _loadingUntil.TryRemove(endpoint, until);
            return false;
        }

        /// <summary>Record whether an endpoint may be chosen for new work.</summary>
        /// <param name="endpoint">The endpoint.</param>
        /// <param name="selectable">Whether it may be chosen.</param>
        internal void OnSelectable(EndPoint endpoint, bool selectable)
        {
            if (endpoint is null) return;

            if (selectable) _unselectable.TryRemove(endpoint, out _);
            else _unselectable.Set(endpoint, true);
        }

        /// <summary>Told whenever a role is learned or changes, so the answer does not stay in here.</summary>
        /// <remarks>
        /// <b>The other half of the push <c>RespConnectionManager.OnRole</c> makes inbound.</b> Roles arrive here from
        /// three places - a <c>ROLE</c> reply, the owners in a <c>CLUSTER SLOTS</c> reply, and the primary a
        /// <c>-MOVED</c> names - and every one of them is news the rest of the client cannot get any other
        /// way now the v3 <c>INFO replication</c> sweep is gone.
        /// <para>
        /// It matters most after a failover, which is the case that has no second chance: the slot map
        /// follows, but <c>ServerEndPoint.IsReplica</c> is what refuses a write client-side, so a stale flag
        /// turns every write to the promoted node into <c>Command cannot be issued to a replica</c> - with no
        /// <c>-MOVED</c> coming back, because nothing reached the server to be redirected.
        /// </para>
        /// <para>
        /// A delegate rather than a multiplexer reference because this type deliberately knows nothing about
        /// one; it is also how the tests that construct a bare topology stay bare.
        /// </para>
        /// </remarks>
        internal Action<EndPoint, bool>? RoleLearned { get; init; }

        /// <summary>Record what role an endpoint plays.</summary>
        /// <param name="endpoint">The endpoint.</param>
        /// <param name="role">What it turned out to be.</param>
        /// <remarks>
        /// Idempotent, and cheap when it is: the snapshot is only rebuilt when the answer actually changed,
        /// so re-running a handshake against an unchanged cluster allocates nothing - and
        /// <see cref="RoleLearned"/> only fires on a real change, so it is not a per-handshake callback.
        /// </remarks>
        internal void OnRole(EndPoint endpoint, RespEndpointRole role)
        {
            if (endpoint is null || role == RespEndpointRole.Unknown) return;

            if (_roles.TryGetValue(endpoint, out var existing) && existing == role) return;
            _roles.Set(endpoint, role);
            RoleLearned?.Invoke(endpoint, role == RespEndpointRole.Replica);

            lock (_roles)
            {
                var replicas = new List<EndPoint>();
                foreach (var pair in _roles)
                {
                    if (pair.Value == RespEndpointRole.Replica) replicas.Add(pair.Key);
                }

                Volatile.Write(ref _replicaSet, replicas.Count == 0 ? Array.Empty<EndPoint>() : replicas.ToArray());
            }
        }

        // ---- replica lag -------------------------------------------------------------------------------

        /// <summary>Replica-lag tracking, or null when <see cref="ConfigurationOptions.MaxReplicaLag"/> is not set.</summary>
        /// <remarks>Here because routing and the handshake both reach the topology, and both need it.</remarks>
        internal ReplicaLagTracker? Lag { get; init; }

        // replica => the primary the slot map pairs it with; the pairing lag measurement needs, in OUR addresses
        private readonly ConcurrentDictionary<EndPoint, EndPoint> _primaryOfReplica = new();

        /// <summary>Which primary a replica replicates, in this client's own topology; null when that is not known.</summary>
        /// <param name="replica">The replica.</param>
        /// <remarks>
        /// <para>
        /// <b>Our topology, never the replica's own report of its primary.</b> <c>ROLE</c> names the primary the way
        /// replication sees it - an announced IP, the replication port - which does not reliably match the endpoint
        /// this client dials (a host name, an address behind NAT), and a failed match is silent. So: in a cluster,
        /// the slot map's pairing; otherwise the one primary that lag tracking has heard from itself.
        /// </para>
        /// <para>
        /// Not the roles recorded here, outside a cluster: those include the primary a replica's <c>ROLE</c> named,
        /// in the replication layer's spelling, so a primary configured by host name appears twice - once as
        /// configured, once as the IP its replica reported - and "the one primary" would never be found.
        /// </para>
        /// <para>
        /// Standalone with more than one primary answering is ambiguous, and answers null (the lag is then unknown).
        /// </para>
        /// </remarks>
        internal EndPoint? PrimaryOf(EndPoint replica)
        {
            if (replica is null) return null;
            if (HasSlotMap) return _primaryOfReplica.TryGetValue(replica, out var owner) ? owner : null;
            return Lag?.SoleLivePrimary();
        }

        /// <summary>Forget an endpoint's replica-lag pairing and state, when it is retired.</summary>
        internal void ForgetLag(EndPoint endpoint)
        {
            _primaryOfReplica.TryRemove(endpoint, out _);
            Lag?.Forget(endpoint);
        }

        /// <summary>The slot count a cluster deployment uses; mirrors <c>ServerSelectionStrategy</c>'s constant.</summary>
        private const int RedisClusterSlotCount = 16384;
    }
}
