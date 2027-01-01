# Replica selection: lag and availability zone (draft)

Status: the lag parts of phases 1 and 2 are implemented (#3598); availability zone, `DiscoverReplicas` and the
health-check probe are not. The connect mode in phase 3 shipped as `ConnectMode.ReplicasOnDemand` (#3575). Tracks
#3470 (replica lag, from OSS replication data, not the Enterprise REST API) and #2983 (preferring replicas in the
client's availability zone). Both change the same choice, which replica a read goes to, so they are designed
together. Lag ships first, and the zone separately (see "Phasing").

## Goal

Let a caller say "do not serve my replica reads from a replica that is more than *X* behind its primary",
and have routing honour it without adding work to the command path. Off by default.

And, independently: when the client is told which availability zone it is in, and the servers report
theirs, prefer replicas in the same zone. Cross-zone traffic is usually billed, and adds latency; replica
reads are a large share of it. Off unless the client's zone is configured (see "Availability zone").

Targets v4: it is a new feature (at least a minor), and v4 is where the routing code it changes now lives
(`RespConnectionManager.ChooseByRole` / `PickReplica`, `RespTopology`).

## Decisions, and why

This section records *why*, so that later changes can tell a deliberate choice from an accident. The
sections that follow have the detail.

1. **v4, not v3.** It is a new feature, so it needs at least a minor version, and another v3 minor is
   unlikely. The routing it changes lives in v4's core.
2. **`ROLE`, not `INFO replication`, `CLUSTER SHARDS` or the Enterprise REST API.**
   - `ROLE` has the offsets we need in a structured reply, and is already parsed (`RoleHandler`) and
     already sent.
   - `INFO` is text to scan. Its extra time fields (`lag`, `master_last_io_seconds_ago`) measure whether
     the link is alive, not whether the data is stale.
   - `CLUSTER SHARDS` offsets travel by gossip, so they can be seconds old.
   - The REST API: see its section.
3. **Time, not bytes.**
   - A byte gap depends on the write rate: a healthy replica trailed by ~300 KB at ~360 KB/s.
   - Users mean "how stale could my read be". The Enterprise check already uses a `TimeSpan`
     (`LagAwareOptions.LagTolerance`).
   - Redis reports no time-behind, so we derive it: the primary's own offset, with a timestamp, each
     heartbeat.
4. **Ask each replica about itself. Never read the primary's list of replicas.**
   - **The primary's list cannot be joined to our endpoints reliably.** It names replicas the way
     replication sees them: `replica-announce-ip` or the IP of the connection, and the *replication*
     port. Our endpoints are what we were configured with or routed to.
     - `cluster-preferred-endpoint-type=hostname` gives us host names, but `ROLE` still reports IPs.
     - Docker and NAT give us a different IP from the one replication sees.
     - The join fails silently.
   - Pairing a replica with its primary uses **our own** topology instead: the slot map, or the learned
     roles.
   - It is also more accurate. The primary only learns a replica's offset from its once-a-second
     acknowledgement, which gives a ~1 s error. The replica's own answer is exact to the sample interval.
   - A stalled replica does not answer, which is detected as lag.
   - The cost: replicas we have not dialled are not measured (see 6).
5. **Measured on the heartbeat; routing reads a flag.** Nothing is added to the command path beyond one
   `IsEmpty` check when nothing is lagging. This is the pattern `-LOADING` suppression already uses.
6. **Unknown counts as in date, unless a cutoff is set; and a dialled replica is never unknown for long.**
   Every handshake's `ROLE` seeds the offset, so "dialled" means "measured" up to one sample. What is left
   unknown is a replica not dialled yet (under `ConnectMode.OnDemand` or `Primaries`, see "Connecting"), or a
   sample that has expired. Without a cutoff, unknown is in date: otherwise a replica that is only dialled on
   first use could never be reached. A caller who sets `MaxReplicaFallbackLag` has said they would rather
   read from the primary than read stale data, so for them unknown counts as past the cutoff, and those reads
   go to the primary until the replica has been dialled and measured (see "With a cutoff: unknown is not
   trusted").
7. **`DemandReplica` never fails because of lag.** A lagging replica can still serve, just stale, so the
   least-lagged one is used. This is unlike `-LOADING`, where the replica cannot serve at all. Failing the
   demand would turn replication lag into an outage.
8. **`PreferReplica` only moves to the primary past an explicit cutoff, and by default there is none.**
   - Moving reads to the primary under lag is a positive-feedback loop: a write burst lags the replicas,
     the reads join the writes on the primary, and that makes the lag worse.
   - So the default only reorders reads among replicas, and does not change the load the primary sees.
     That is the "no impact on existing users" default.
   - The cutoff is a second lag rather than a "fall back to the primary" flag, because the flag is a
     special case of it (cutoff = `MaxReplicaLag`).
9. **No new `CommandFlags`.** The flags are nearly full, and lag tolerance is a property of the
   deployment, not of each call.
10. **No public way to read the value yet; `IServer` is not extended.** `IServer` mixes node metadata
    with the execution pipe, and is not to grow further. A future node API, separate from execution,
    would be the place for it. If a health-check probe is added later (see 11), the context passed to
    every probe (`HealthCheckContext`) is the place for it before then.
11. **No health-check probe in the first cut.**
    - Health checks exist only for multi-group databases, which is a niche.
    - A lag probe there is not simple:
      - a check has one probe, so a lag-only probe would stop checking that primaries are alive;
      - it is only safe as a failback check;
      - doing it properly means wrapping or combining probes.
    - That is enough design for a separate change. Nothing in the first cut prevents adding it later. The
      groundwork is under "Deferred: a health-check probe".
12. **Discovering replicas is opt-in and separate from lag.** It changes where existing `PreferReplica`
    reads go, and it has to trust replication's addresses (see 4), which are often unreachable.
13. **The Enterprise REST API is not used.**
    - It answers a different question: whether an Active-Active database has caught up with its peer
      clusters.
    - Its shard records have no host or port, and reading it needs management credentials.
    - It would mean polling the management plane every heartbeat.
    - Where Enterprise exposes replicas to clients (OSS Cluster API), the data plane already answers.

14. **The zone is configured on the client, not discovered.** `HELLO` tells us each server's zone, but
    nothing on the wire tells the client its own. The alternatives are the cloud provider's metadata
    service (different per provider, often blocked, and not something a Redis client should call) or
    inferring "near" from measured round-trip times. So the setting is the client's zone, a string; there
    is no separate on/off switch, because supplying the zone *is* the opt-in.
15. **No latency measurement for locality.** Ranking replicas by heartbeat round-trip time would work on
    servers that do not report a zone, but it adds sampling, a tolerance band to stop one replica taking all
    the load, and a second notion of "near" to explain. A declared zone is exact and free. Servers that
    declare none are simply unaffected.
16. **The zone is a preference among usable replicas, never a reason to use an unusable one.** Usability
    (connected, not loading, in date) is decided first; the zone only orders what is left, ahead of the
    rotation. Otherwise a same-zone replica that is loading, or far behind, would beat a healthy one in
    another zone, and the zone preference would quietly undo the lag protection.

## What the server can tell us

Measured locally (Redis 8.12, one primary and one replica, ~360 KB/s of writes, sampled every 250 ms).

| Source | Gives | Notes |
|---|---|---|
| `ROLE` on the primary | primary offset; each replica's `ip`, `port`, acknowledged offset | One call per primary covers all its replicas. The offset is what the replica last acknowledged, and replicas acknowledge about once a second. |
| `ROLE` on a replica | its own offset; link state (`connect`, `connecting`, `sync`, `connected`) | Exact, but one call per replica, and a stalled replica does not answer at all. |
| `INFO replication` | the same offsets, plus `lag` (seconds since the last acknowledgement) and `master_link_status` | Text to scan. `lag` measures whether the link is alive, not whether the data is stale. |
| `CLUSTER SHARDS` | `replication-offset` per node | Redis 7+. Offsets of other nodes arrive by gossip, so they can be seconds old. |

`ROLE` is the right command. It returns the same offsets as `INFO` in a structured reply,
`RespHandshake.RoleHandler` already parses it, and the role refresh already sends it.

### The unit: time, not bytes

The healthy replica's acknowledged offset trailed the primary by up to ~300 KB, in a sawtooth that reset
every second. That is just the acknowledgement cadence. A byte threshold depends on the write rate, so no
single figure means anything to a user. Redis's own `lag` field (seconds since the last acknowledgement)
only detects a dead link. What users mean is "how stale could my read be", which is a time.

#### Computing time-behind, in practice

**The idea:** the replication offset is a byte position in one stream that only moves forward. If we
remember *when* the primary was at each position, then a replica's position tells us *when* its data is
from.

**State:** per primary, a small ring of `(timestamp, offset)` samples, holding enough to cover the
largest threshold plus two heartbeats. A dozen or so, at one per heartbeat. It starts at 16 entries and grows as it
fills, up to what the thresholds need, with a ceiling of 16384 (four and a half hours at one sample a second), so
a long `MaxReplicaFallbackLag` is measured rather than assumed.

**Each heartbeat:**

1. Send `ROLE` to the primary. Record `(t_sent, P)`, where `P` is the primary's own offset.
2. Send `ROLE` to each of its replicas. Read `R`, the replica's offset, and take `now` as the moment the
   reply arrived.
3. For each replica, find the **latest** sample with `P <= R`. Its lag is `now - t` for that sample.
   - That includes the newest sample. A replica at or above the newest `P` has everything we have seen, but the
     primary may have written more since, so its lag is `now - t_newest`, not 0. (An earlier draft said 0 here,
     which is the one case where the answer would understate.)
   - If `R` is below every sample in the ring, the lag is at least `now - oldest`: a lower bound. Once the ring
     spans the threshold, that is over it, so the replica is lagging. Before then (just after connecting, when the
     ring holds a sample or two) it says only that the replica is a few moments behind, which is no evidence of
     lag, so the lag is *unknown*.
   - Two replicas both below the ring share that lower bound. To rank them, the fallback adds the time the primary
     took to write the bytes each is short of the oldest sample, at the rate the ring shows. The estimate is used
     only for ranking; thresholds and log messages use the bound.

**Why this is sound:** `P <= R` means the replica holds everything the primary had at time `t`. So the
replica's data is no older than `t`.

**Worked example.** Heartbeat 1 s, writes at ~360 KB/s (the rate measured locally):

| time | primary's offset `P` |
|---|---|
| 10.0 | 1,000,000 |
| 11.0 | 1,360,000 |
| 12.0 | 1,720,000 |
| 13.0 | 2,080,000 |

At 13.0 a replica answers `R = 1,400,000`.

- The samples at or below `R` are those at 10.0 and 11.0. The latest is 11.0.
- So its lag is **at most 2.0 s**.
- The true figure, assuming steady writes between samples, is ~1.9 s.

**Clocks:** every timestamp is the client's own monotonic clock (`Stopwatch` / `Environment.TickCount64`).
No server clock is read, so there is nothing to synchronise. The primary and replica are asked at
slightly different moments, and that does not matter. We are not comparing two live offsets; we are
looking the replica's offset up in the primary's history.

**Error, and which way it goes:**

- **Sampling:** the answer overstates the lag by up to one heartbeat interval.
- **Round trips:** stamping the primary's sample with its send time, and the replica's with its receipt
  time, overstates it by up to the round trips.
- **Never understated.** A replica is never called in date when it is not. Every measured figure is an upper
  bound on how old the replica's data is, including for a replica caught up with the newest sample.
- **The practical floor** is one heartbeat interval: a healthy replica reads 0–1 s with the default 1 s
  heartbeat. Measured: 0–0.25 s with 0.25 s sampling.
  - Thresholds should be at least about two heartbeat intervals, and the docs say so.
  - Linear interpolation between the two samples either side of `R` would remove most of the
    sampling error. In the example it gives 1.89 s.
  - Interpolation assumes writes were steady inside the interval. It is a possible refinement; it is not
    in the first cut, which keeps the conservative answer.

**Edge cases:**

- **An idle primary:** its offset barely moves (a replication `PING` every 10 s), so a caught-up replica
  has `R` equal to the newest `P`, and reads the newest sample's age: under one heartbeat.
  - A replica can be stalled while nothing is written, and still read in date. That is correct: its data is
    not stale.
  - The stall still shows up as the replica not answering.
- **A role change or failover in the shard:** the ring is cleared. The history belongs to the old
  primary.
- **No ring yet** (the primary has not been sampled): the lag is unknown.

Measured with this method (sampling every 0.25 s), on a healthy replica and then one stalled for 3s (`DEBUG SLEEP 3`, on a
throwaway pair):

| | primary's view (`ROLE` on the primary) | replica's view (`ROLE` on the replica) |
|---|---|---|
| healthy | sawtooth 0.25–1.0 s | 0–0.25 s (the sample interval) |
| 3 s stall | climbs to ~4.0 s, recovers within one ack | climbs to ~3.0 s. The probe itself hangs for the stall, which is itself a signal. |

So the primary's view has a floor of about one second, and thresholds below ~2 s would flap with it.
The replica's own view has no such floor, which is one reason the proposal uses only that (see Sampling).

This is also the vocabulary we already use. `LagAwareOptions.LagTolerance` is a `TimeSpan`, and the
Enterprise setting behind it is `availability_lag_tolerance_ms`.

## Prior art

Surveyed in December 2026 from source: shallow clones of each project's default branch, checked with
searches for offset, lag, staleness, `ROLE`, `INFO replication` and link status. Docs were used where
noted. The issue searches hit GitHub's rate limits, so "no issue found" is indicative, not exhaustive.

### Redis clients: nobody does this

No mainstream Redis client filters or ranks replicas by replication lag.

| Client | Replica read options | Anything lag-related |
|---|---|---|
| Jedis | cluster: random replica, else primary | none |
| Lettuce | `ReadFrom`: `REPLICA_PREFERRED`, `LOWEST_LATENCY`, `ANY`, subnet, regex... | skips a replica whose offset is 0, i.e. one that has received nothing yet |
| Redisson | `ReadMode` + balancers (random, round-robin, static weights) | optional `master_link_status:down` filter: on by default with sentinel, off in cluster |
| redis-py | `load_balancing_strategy` (round-robin, random) | none |
| node-redis | `useReplicas` (rotates over the primary and replicas) | none |
| ioredis | `scaleReads` (`master`, `slave`, `all`, or a function) | none built in. A `preferredSlaves` function receives sentinel's raw fields, including `slave-repl-offset`, so users *could* roll their own |
| go-redis | `ReadOnly`, `RouteByLatency`, `RouteRandomly` | drops nodes whose `CLUSTER SHARDS` health is not `online` |
| rueidis | `ReadNodeSelector` / `SendToReplicas` callbacks | drops nodes whose `CLUSTER SHARDS` health is not `online` |
| redis-rs | pluggable `ReadRoutingStrategy` | none |
| Valkey GLIDE | `ReadFrom`: `PreferReplica`, AZ affinity variants | none |
| phpredis, predis, redis-rb | random, or round-trip latency (redis-rb) | none |

Sentinel-based clients (redis-py, node-redis, ioredis, go-redis, rueidis, redis-rs) filter replicas
only by sentinel's down/disconnected flags. They ignore the `master-link-down-time` and
`slave-repl-offset` fields that sentinel returns.

Points that bear on this design:

- **Latency is not lag.** Several clients route by round-trip time: Lettuce `LOWEST_LATENCY`, go-redis
  `RouteByLatency`, redis-rb `:latency`. Lettuce renamed `NEAREST` to `LOWEST_LATENCY` (lettuce #1997)
  precisely so it would not be mistaken for freshness. Our naming should be just as unambiguous:
  `MaxReplicaLag` is about *data age*.
- **Discovering standalone replicas from the primary has precedent.**
  - Lettuce (`MasterReplica`), predis (`discoverFromMaster`) and GLIDE (standalone) all parse the `slaveN:`
    lines of the primary's `INFO replication`.
  - All three use the announced `ip`/`port` as given, which supports keeping `DiscoverReplicas` opt-in
    (decision 12).
  - All three also discard the `offset=` and `lag=` fields on those same lines. The data is fetched and
    thrown away.
- **"Lag-aware" exists, but means something else.** Jedis, Lettuce, redis-py, node-redis and go-redis
  each have a multi-database health check that calls the Enterprise REST availability API with
  `extend_check=lag`. That is our `HealthCheckProbe.LagAware`, not replica routing: it is in milliseconds,
  defaults to 5000 ms in all of them, and is used to gate fail-back.
- **Nobody has asked.** None of the repos surveyed has an issue requesting lag-aware replica reads. The
  nearest is a Redisson question about monitoring lag (#5204).

So this would be new among Redis clients, and there is no existing convention to align with.

### Redis infrastructure

- **Envoy `redis_proxy`** has `read_policy` (`PREFER_REPLICA`, `ANY`, zone affinity...) with no lag
  check. Its docs simply warn that non-primary reads "may return stale data". Predixy (static read
  priorities), Twemproxy, Redis Cluster Proxy and hiredis-cluster (none of which read from replicas)
  have nothing either.
- **Sentinel's choice of replica to promote** (`sentinelSelectSlave` in `src/sentinel.c`) is the closest
  Redis precedent, and it has the same two-stage shape as this design:
  1. It discards replicas that are down, unresponsive, priority 0, or have stale `INFO`. It also discards
     those whose `master_link_down_time` exceeds a **time** cutoff (the source calls the cutoff "pretty
     much black magic").
  2. It ranks the survivors by priority, then by **largest replication offset**.

### Databases: where this is established

| System | Setting | Unit | Measured by | Minimum | No replica qualifies |
|---|---|---|---|---|---|
| MongoDB drivers | `maxStalenessSeconds` | seconds | heartbeat timestamps (below) | 90 s, enforced | `secondaryPreferred`: primary. `secondary`: error |
| ProxySQL | `max_replication_lag` | seconds | `Seconds_Behind_Master`, polled every 10 s | none | no automatic fallback (operators add the writer to the reader group) |
| pgpool-II | `delay_threshold_by_time` | ms | `pg_stat_replication.replay_lag` | none | primary. Or, with `prefer_lower_delay_standby`, the least-delayed standby first |
| pgpool-II | `delay_threshold` | WAL bytes | primary vs standby position | none | as above. Superseded by the time setting where available |
| AWS RDS Proxy | (none exposed) | internal | internal | n/a | waits, then errors; never the writer |

**MongoDB** has the closest design, and is documented in `mongodb/specifications` (server-selection,
max-staleness).

- **Formula:** `staleness = (S.lastUpdateTime - S.lastWriteDate) - (P.lastUpdateTime - P.lastWriteDate) + heartbeatFrequencyMS`.
  Pairing server time with client time cancels clock skew. We avoid clocks altogether: our timestamps
  are all the client's, and the server only supplies offsets.
- **The 90 s minimum** has two parts:
  - **A hard part.** It must be at least `heartbeatFrequencyMS + idleWritePeriodMS`. MongoDB measures
    the *time of the last write*, so an idle primary (one no-op write every 10 s) looks stale.
  - **A deliberate part.** The spec chose 90 s "to emphasize that maxStalenessSeconds is a low-precision
    heuristic", and to have one figure that is easy to document across every topology.
- **What applies to us:**
  - We compare *offsets*, so an idle primary reads 0 and the idle-write term does not apply.
  - Our floor is the heartbeat interval. Measured, a healthy replica reads 0–1 s.
  - We document a minimum of about two heartbeats, and do not enforce 90 s.
  - The spirit holds, though: this is a coarse, periodic estimate, and the docs should say so.

**pgpool-II moved from bytes to time.** `delay_threshold` (WAL bytes) came first.
`delay_threshold_by_time` was added later and overrides it when set. That is the same conclusion as
decision 3. pgpool also accepts an external command that reports delay per replica, for platforms that
measure it themselves.

**ProxySQL:**

- **A replica that reports no lag at all counts as lagging.** When replication has stopped and
  `Seconds_Behind_Master` is NULL, it treats that as `monitor_slave_lag_when_null` (default 60 s).
  That matches our rule that a replica not in the `connected` state, or not answering, counts as
  lagging.
- **Damping:** it can require N consecutive readings over the threshold before shunning a replica. We
  use a hysteresis threshold instead (flagged above the limit, cleared below ~75%).

**RDS Proxy does one thing we do not.** When it moves a connection from one reader to another, it
compares their lag, so the application never sees time go backwards.

### What this means for the design

1. **Time, not bytes:** the unanimous choice where this is established. pgpool started with bytes and
   added time later.
2. **Periodic and coarse, with a documented minimum:** the same as every system above. Our minimum is
   far smaller than MongoDB's, for the reason given above.
3. **Off by default:** the same as all of them (null, or 0, disables it).
4. **What happens when no replica is in date: we differ from the databases, on purpose.**
   - MongoDB `secondaryPreferred` and pgpool fall back to the primary. pgpool's
     `prefer_lower_delay_standby` is closest to our default (least-lagged replica first).
   - Our default, a null cutoff, never moves reads to the primary. Redis replica reads are mostly about
     taking load *off* the primary, and moving reads to it under lag is the feedback loop described in
     decision 8.
   - `MaxReplicaFallbackLag` gives the database behaviour to anyone who wants it.
   - For a *demand*, MongoDB's `secondary` fails when nothing qualifies, and AWS errors. We serve the
     least-lagged replica (decision 7), the more available choice.
5. **Reads can go backwards in time, as in every Redis client today.** Rotating among in-date replicas
   can serve a read from a replica slightly behind the one used before, within `MaxReplicaLag`. This
   design does not try to prevent that, unlike RDS Proxy. It should say so in the docs. Doing better
   would need per-caller state, which is out of scope.

## Proposal

### Configuration

Two settings, both off by default.

```csharp
// ConfigurationOptions
public TimeSpan? MaxReplicaLag { get; set; }         // "maxReplicaLag=<ms>"; null (default): off, no extra traffic
public TimeSpan? MaxReplicaFallbackLag { get; set; } // "maxReplicaFallbackLag=<ms>"; null (default): no cutoff
```

- **`MaxReplicaLag`, the preference.** Replicas under it are *in date*, and are chosen ahead of the
  others.
- **`MaxReplicaFallbackLag`, the cutoff.** A `PreferReplica` read only falls back to a replica that is
  out of date (the least lagged) while that replica is under the cutoff. Past it, the read goes to the
  primary.
  - Null (the default) means **no cutoff**: lag reorders reads among the replicas, but never moves them
    onto the primary.
  - Setting it equal to `MaxReplicaLag` gives "primary if no replica is in date".
  - It is ignored unless `MaxReplicaLag` is set, and must not be below it.

Validation:

- The values must be positive.
- A `MaxReplicaFallbackLag` below `MaxReplicaLag` is treated as equal to it, rather than refused. The two readings
  of such a value agree on what the caller wants (the primary past that point), so refusing it would only be
  pedantry, and the docs say so.
- The docs state the resolution: the heartbeat interval (1 s by default).
- We do not clamp. A small value is legal, just noisy.

The sampling interval is the heartbeat (`HeartbeatInterval`, 1 s), not a new setting.

**Resolution, as the user docs state it.** The measurement is taken once per `HeartbeatInterval`, and it
errs high by up to one interval (see "Error, and which way it goes"). So:

- a healthy replica reads anywhere from 0 to one heartbeat;
- the smallest useful `MaxReplicaLag` is about **two heartbeats**: 2 s with the default 1 s heartbeat.
  Below that, healthy replicas cross the threshold on sampling noise alone;
- to go lower, lower `HeartbeatInterval` as well. That sharpens the measurement at the cost of one more
  `ROLE` per connected node per heartbeat, and it shortens the heartbeat for everything else it drives
  (keep-alives, timeout checks).

A worked example in the docs: with the default heartbeat, `maxReplicaLag=2000` is the floor and
`maxReplicaLag=5000` is comfortable; for a 500 ms threshold, set `HeartbeatInterval` to 250 ms too (a property; it has
no configuration-string key).

#### Common configurations

The two settings combine into three behaviours. The docs lead with these, rather than with the settings
one at a time, because the second is the one people most often want and is not obvious from the names:

| Want | Set |
|---|---|
| Prefer fresh replicas, but never move load onto the primary (the default once enabled) | `MaxReplicaLag` |
| Never serve a `PreferReplica` read older than *X*; use the primary instead | `MaxReplicaLag = X`, `MaxReplicaFallbackLag = X` |
| Prefer fresh replicas; tolerate somewhat stale ones; primary only past *Y* | `MaxReplicaLag = X`, `MaxReplicaFallbackLag = Y` (*Y* > *X*) |

`DemandReplica` reads behave the same in all three: they are never sent to the primary (decision 7).

#### What it does not promise

This is a bound on how stale a replica read can be. It is not read-your-writes, and the docs say so
alongside the settings:

- **A write and a following read.** Within the threshold, a replica read can still miss a write the same
  caller has just made. For read-your-writes, read that key from the primary (`DemandMaster`), or wait
  for replication (`WAIT`) before reading from a replica.
- **Reads can go backwards in time.** Successive reads can land on different in-date replicas, one
  slightly behind the other (see "What this means for the design", point 5).
- **It is a periodic estimate.** Lag that starts between two heartbeats is not seen until the next one;
  a replica can serve for up to one heartbeat after it falls behind. A replica whose `ROLE` is outstanding for
  longer than `MaxReplicaLag` is treated as lagging, which bounds that window for a stalled replica: it is noticed
  within `MaxReplicaLag` plus two heartbeats of the stall starting (the probe that hangs is sent up to a heartbeat
  after the stall begins, and is found overdue at a heartbeat). Measured on real servers, with a 1 s threshold and
  a 250 ms heartbeat: flagged at ~1.44 s.

Flapping near either threshold is handled internally, with no setting: a replica is flagged above the
threshold, and the flag clears only once it is back under about 75% of it.

### Availability zone

```csharp
// ConfigurationOptions
public string? AvailabilityZone { get; set; } // "availabilityZone=<zone>"; null (default): no zone preference
```

**Where the servers' zones come from.** Valkey reports a node's `availability-zone` setting as an
`availability_zone` field in the `HELLO` reply (checked locally):

| Server | `HELLO` reports the zone |
|---|---|
| Valkey 8.1, 9.0 | yes, on both `HELLO 2` and `HELLO 3`; the field is absent when no zone is configured |
| Valkey 8.0 | no: the setting exists, but `HELLO` does not report it |
| Valkey 7.2 | no: the setting does not exist |
| Redis | no equivalent |

The handshake already reads `HELLO` (`RespHandshake.HelloHandler`), so this is one more field, stored on
the node (`ServerEndPoint`) and replaced on every handshake. No extra command is sent, and nothing is added
to the heartbeat. In a cluster, `CLUSTER SLOTS` carries no zone; each node's own `HELLO` does.

**Matching.** A node is *local* when its reported zone equals `AvailabilityZone`, compared ordinally. A
node that reports no zone is not local. When the setting is null, or no node is local, routing is exactly as
it is today: the feature is inert on Redis, on older Valkey, and on Valkey without zones configured.

**Where it sits.** In every replica choice, the order is:

1. **Usable:** connected, selectable, not loading, and (with `MaxReplicaLag` set) in date.
2. **Local:** of those, the ones in the client's zone, if there are any.
3. **Rotation**, as today, over what is left.

So the zone narrows the rotation and never widens it. The lag fallbacks in the routing table (least-lagged
replica; the primary past `MaxReplicaFallbackLag`) are unchanged and take no account of the zone: they are
only reached when no replica is in date, and at that point freshness matters more than distance. Two
replicas are almost never equally lagged, so the zone would rarely decide anything there anyway.

`PreferAny` applies the same step across the primary and the in-date replicas: a local primary is as good as
a local replica. `DemandMaster` and primary-only commands are unaffected; there is one primary per shard.

**Not inferred from the configured endpoint (for now).** It is tempting to take the client's zone from the
node the configured endpoint reaches. That would be convenient where each application zone is given an
endpoint in its own zone. But the common single-endpoint cases are a cluster configuration endpoint, a DNS
name that resolves round-robin to any node, or a sentinel. There the node reached is arbitrary, so the
inferred zone would be random: every replica read pinned to one arbitrary zone, mostly still cross-zone, and
with the load concentrated on that zone's replicas. It is also unstable (DNS re-resolves, the seed node fails
over), so reads would move for no visible reason. Whoever chooses a zonal endpoint already knows its zone, and
can put `availabilityZone=...` beside it in the same connection string. If inference is asked for, it can be
added later as an explicit opt-in value (say `availabilityZone=auto`: the zone of the node the first
configured endpoint reaches), never as the default.

**Prior art.** Valkey's own client, GLIDE, has the same shape: an availability-zone affinity read strategy,
with the client's zone supplied in its configuration.

### Sampling (heartbeat only, never the command path)

**Always ask the replica directly.** We never read the replica list in the primary's `ROLE`, so we never
have to map the replication layer's addresses onto ours. Each endpoint reports only about itself, on a
connection we already route through. Which primary a replica belongs to comes from **our own** topology,
which already holds the grouping in our own address universe:

- in a cluster, the slot map: the slot's primary and its replicas;
- standalone or sentinel, the one dialled endpoint that has itself answered `ROLE` as a primary within the sample
  expiry. Not "the endpoint whose learned role is primary": learned roles include the primary a replica's `ROLE`
  names, in the replication layer's spelling, so a primary configured by host name would appear twice (as
  configured, and as the IP its replica reports), and the pairing would silently fail. A primary that has stopped
  answering (failed over, not back yet) drops out of the count on its own.

The replica's own `ROLE` also names its primary (`master_host`, `master_port`), but that is the
replication layer's spelling again, so it is not used for matching.

Only when `MaxReplicaLag` is set, on each heartbeat, from `RespConnectionManager.OnHeartbeat`:

1. **Primaries:** send `ROLE` to each connected primary and append its **own** offset, with a timestamp,
   to that primary's ring. The replica list in the reply is ignored.
2. **Replicas:** send `ROLE` to each connected replica. This gives its exact offset and its link state. It
   takes the place of the idle keep-alive `PING`: the `ROLE` is a write, so a connection sampled every heartbeat is
   never idle long enough for the `PING` to be sent, and the `ROLE` round trip records the server's latency as the
   `PING` did.
3. **Compute:** measure each replica's offset against its primary's ring. Set or clear the **lagging**
   flag in `RespTopology`.

Offsets are comparable across the whole chain:

- **A replica of a replica:** it propagates the primary's stream byte for byte, so its offsets are on the
  same scale as the top primary's.
- **After a failover:** with PSYNC2, the replication history and its offsets carry on. A role change
  resets that shard's ring, since the history belongs to the old primary.

Rules when data is missing:

- **No sample yet, or an endpoint we have not dialled: treated as fresh** (no cutoff set). Under the
  on-demand connect modes, treating unknown as lagging would stop the first replica read from ever reaching
  a replica. The handshake's `ROLE` seeds the offset, so a dialled replica is unknown only until its
  handshake completes.
- **No primary history for the shard** (primary not connected yet, or just changed): *unknown*, and
  treated as fresh (no cutoff set).
- **With a cutoff set, unknown is treated as past it**; see below.
- **Treated as lagging (no bound):**
  - the replica reports a state other than `connected` (`connect`, `connecting`, `sync`, `handshake`);
  - the replica's `ROLE` has been outstanding for longer than `MaxReplicaLag`. This catches a stalled
    replica promptly: in the measurements, a replica stalled with `DEBUG SLEEP` simply did not answer
    until the stall ended.
- **A sample older than `MaxReplicaLag` plus two heartbeats:** the flag is cleared to *unknown*. A frozen
  heartbeat must not pin a replica out of rotation. The heartbeat also drops expired flags, so a flagged replica
  that disconnects stops costing routing a lookup.
- **A lower bound** (the replica is behind the whole ring, or has not answered for longer than `MaxReplicaLag`)
  makes the replica lagging. With a cutoff set it also makes it past the cutoff, whether or not the bound reaches
  it: the true lag is not known to be under the cutoff, and unknown counts as past it.
- **`ROLE` refused or disabled** (it is `@admin` and `@dangerous`, so an ACL for an ordinary application user
  refuses it): nothing can be measured, and every replica is unknown. A warning is logged once, saying which of the
  two consequences applies (no effect without a cutoff; the primary for `PreferReplica` with one), because either
  way the feature is then quietly doing something other than what was configured.
- **A replica we cannot reach** is already routed around (`IsKnownDown`).

Fire-and-forget, like the keep-alive: the heartbeat never waits for a reply.

#### With a cutoff: unknown is not trusted

When `MaxReplicaFallbackLag` is set, the caller has chosen the primary over stale data, so "unknown"
must not mean "fresh":

- **The first offsets come from the handshake.** The `ROLE` the handshake sends seeds the primary's ring
  and each replica's offset. A replica slightly behind at that instant reads as lagging until the next
  heartbeat; that errs the safe way.
- **Unknown counts as past the cutoff** for `PreferReplica`: no ring for the shard, a replica not yet
  dialled or sampled, a sample expired, or a role change that cleared the ring. Those reads go to the
  primary until the replica has been measured: at once under `ConnectMode.Eager`, where every replica is
  dialled at connect, and after the shard's first replica dial under `Primaries` (see "Connecting").
- **`DemandReplica` is unchanged**: unknown replicas rank after measured ones but are still used rather
  than failing the read (decision 7).

The cost is primary load while a shard's replicas are being dialled or re-measured: after connect, the
first use of a shard under `Primaries`, or a failover in the shard. That is what this caller asked for.
The cutoff no longer requires every replica to be dialled at connect: under `Primaries` the window is one
dial per shard in use, resolved toward the primary.

Cost, only when the feature is on: one `ROLE` per connected primary and per connected replica, per
heartbeat. A replica we read from was going to be sent a keep-alive anyway.

**What this gives up:** the primary's list would also show replicas we have not dialled. Those stay
*unknown* until they are dialled, and are then measured from their handshake.

**Measured accuracy** (the `ROLE` on the replica column above):

- a healthy replica reads 0 to one sample interval;
- a 3 s stall reads ~3 s;
- there is no one-second acknowledgement floor, so thresholds down to about two heartbeat intervals are
  meaningful.

**Why the primary's view of its replicas was rejected.** Matching its addresses to ours does not work
reliably. The primary's `ROLE` reports each replica by `replica-announce-ip` (or the IP it sees the
connection come from), and by the *replication* port: `replica-announce-port`, else `tls-port` with
`tls-replication`, else `port`. Checked in redis/redis `src/replication.c` (`roleCommand`) at 3ebbed6c,
2026-11-17.

- **`cluster-preferred-endpoint-type` has no effect on that address.** It governs only:
  - `-MOVED`/`-ASK`;
  - `CLUSTER SLOTS`;
  - the `endpoint` field of `CLUSTER SHARDS`.

  `CLUSTER NODES` is always `ip:port@cport`, with `,hostname` appended when one is announced.
- **In a cluster set to `hostname`**, we route by name and the primary reports by IP.
- **Standalone behind Docker or NAT**, the IP replication sees is not the IP we dial.
- **Either way the join fails silently.** It also carried the one-second acknowledgement floor.

### Connecting: primaries up front, replicas on demand

`ConnectMode` (#3575) has two values: `Eager` (the default: every server at connect) and `OnDemand` (one
server at connect, the rest the first time a command needs them). `OnDemand` suits a client confined to a
few shards by hash tags (#2852). It is the wrong shape for this feature: a primary that nothing has used
yet has no offset history, so its replicas cannot be measured, and a write to it waits for a dial.

This adds a third value, provisionally **`ConnectMode.Primaries`** (`connectMode=primaries`; it shipped as
`ConnectMode.ReplicasOnDemand`, `connectMode=replicasOnDemand`), raised in
#3470: **every primary at connect, and a shard's replicas the first time a read wants one.** It is aimed at
the common client that uses every shard but reads from replicas rarely or never, which today holds a
replica connection (and a subscription connection) per replica for nothing.

- **At connect**, exactly as `Eager` for primaries: a bad host, password or TLS setup on a primary still
  fails the connect, and writes and default reads never wait for a dial. Replicas are known from the slot
  map (cluster) or from Sentinel, but not dialled, and are handled as #3575 handles any undialled server:
  skipped by the connect wait, `Inconclusive` to health checks, given their role from the topology.
- **The unit is the shard's replicas, not one replica.** The first read in a shard that wants a replica
  (`PreferReplica`, `DemandReplica`, `PreferAny`) dials *all* of that shard's replicas, in the background.
  Choosing only one would need its zone and lag, which are only known once it is dialled (zone from `HELLO`,
  lag from `ROLE`), and reads are meant to spread across the replicas in date. So a client pays for the
  replicas of the shards it reads from replicas in, not for every replica in the deployment.
- **While they dial:**
  - `PreferReplica` goes to the primary, rather than waiting. Without a cutoff that is a short, one-off
    exception to the preference; with one it is what "unknown counts as past the cutoff" already says.
  - `DemandReplica` waits in the backlog for the dial (and the handshake's `ROLE`), bounded by the command's
    timeout. It cannot fall back to the primary, and failing it would turn a cold connection into an error.
  - `PreferAny` uses the primary.
- **A replica promoted to primary is dialled at once**, when the topology says so, not on the first write
  to it. Otherwise the first writes after a failover would pay for the dial.
- **A replica that fails its dial** (certificate, ACL) is reported then, through the usual connection
  failure and log events, rather than at connect. That is the trade a caller makes by choosing this mode.
- **Standalone with several configured endpoints**: roles are only learned by connecting, so endpoints are
  dialled in order until the primary is found (`OnDemand` stops at the first that answers); replicas found by then stay connected,
  and the rest (and any adopted by "Standalone replica discovery") are dialled on demand.
- **Availability zone** then limits nothing at connect, but the per-shard dial means a client reading in
  three shards holds those shards' replicas only, of which reads prefer the same-zone ones.

`Eager` stays the default. `Primaries` changes failover timing (a dial at promotion) and when a broken
replica is noticed, so it should be chosen, and the default revisited once there are failover
measurements.

### Routing

The check reads a flag, in the same way that `_loadingUntil` costs one `IsEmpty` read when nothing is
loading. `HasLagging` short-circuits the common case.

| Flags | Pass 1 | If no fresh replica |
|---|---|---|
| `DemandReplica` | a fresh replica (rotation as today) | the least-lagged replica, never the primary |
| `PreferReplica` | a fresh replica | the least-lagged replica while it is under `MaxReplicaFallbackLag` (always, when that is null); else the primary. With a cutoff, an unmeasured replica counts as past it |
| `PreferMaster` | the primary | if the primary is down: fresh replica first, then any replica |
| `DemandMaster` | unchanged | unchanged |
| `PreferAny` (#3390, if it lands) | rotation over the primary and the fresh replicas | the primary is always eligible, so there is no fallback question |

A primary-only command still goes to the primary, as it does today.

`DemandReplica` deliberately differs from `-LOADING`. A replica that is loading cannot serve, so a demand
with every replica loading fails (`ChooseByRole` returns null). A replica that is lagging can serve, just
stale, so a demand still gets the least-bad replica. Failing the demand instead would turn replication
lag into an outage.

Moving reads to the primary is opt-in (`MaxReplicaFallbackLag`) because it is a positive-feedback loop.
A write burst lags every replica, the reads move to the primary, and the primary, already the busiest
node, slows further. Documented with the setting.

The keyless path (`EndpointForAny` / `Choose`) and the selector fallback apply the same order. The
selector itself (`ServerSelectionStrategy`) is not taught about lag; this core checks its answer the
same way it checks `IsSelectable`.

### Observability

**Logging:** an event when a replica starts lagging and one when it stops, each with the measured lag.
These are transitions, not one log line per sample.

**No public API for the value in the first cut.** The measurement is internal state in `RespTopology`.
`IServer` is not extended; see Decisions.

### Deferred: a health-check probe

Not in the first cut (decision 11). Recorded here so the analysis is not lost, and so a later change
starts from it.

**Why it is deferred:**

- Health checks only exist for multi-group databases, a small share of users.
- The design questions below are each larger than they first look.
- None of them affect lag-aware routing, which is useful on its own.

**Where the value would live:** the context passed to every probe, `HealthCheckContext`, a public struct.
A property such as `TimeSpan? ReplicaLag` could be added there, rather than on `IServer`.

**The likely shape: `HealthCheckProbe.ReplicaLag(TimeSpan tolerance, HealthCheckProbe? inner = null)`.**

Facts that shape it (`HealthCheck.Execute.cs`, `MultiGroupMultiplexer.cs`):

- Health checks exist only in multi-group:
  - `MultiGroupOptions.HealthCheck` and `FailbackHealthCheck`;
  - the same two per `ConnectionGroupMember`.

  There is no health check on a single multiplexer or in `ConfigurationOptions`.
- A `HealthCheck` has **one** probe. For an endpoint-scope probe, it runs once per server, and the results
  are collated: any `Unhealthy` makes the member unhealthy; otherwise any `Healthy` makes it healthy;
  otherwise the member is `Inconclusive`.

So a lag-only probe *replaces* the liveness check, and that is the problem with it.

- It would have to answer primaries with `Inconclusive` (or `Healthy`), so a dead primary would no longer
  fail the check.
- The same is already true of `HealthCheckProbe.LagAware`, which is documented as a failback check for
  that reason.

**Proposed: the probe extends, by wrapping another probe (default `Ping`).**

- Every endpoint runs `inner`, primaries included.
- A replica additionally fails when its lag is over `tolerance`.
- With `inner` null, `Ping` is used.
- This keeps "one probe per check" intact, and needs no change to how checks run.

**It is intended as a `FailbackHealthCheck`, and is documented that way.**

- As the main `HealthCheck`, one lagging replica would mark the member unhealthy and move all traffic,
  writes included, to another member. That is far too strong a response to stale replica reads.
- As the failback check, it means "do not move back to this member until its replicas have caught up".
  That is the case it is for: a member recovering from an outage, with its replicas still resyncing.

**Where the measurement comes from:**

- from the heartbeat sampling when `MaxReplicaLag` is set;
- otherwise, from one `ROLE` on the replica and its primary when the probe runs. The probe therefore
  works without lag-aware routing.

**Rejected: a general composite** (`HealthCheckProbe.All(...)`, combining any probes).

- It is the more general answer, and would also let `LagAware` and `Ping` be combined.
- But probes declare a scope (`Endpoint` or `Member`), and combining scopes changes how checks run.
- Worth doing if a second case appears. Not for this.

### The Enterprise REST API: not extended

- **A different question.** `HealthCheckProbe.LagAware` asks whether a database is available and, for
  Active-Active, caught up with its *peer clusters*. That is member-level and inter-cluster. This feature
  is node-level and intra-shard.
- **Replicas are usually unreachable.** Redis Software does not normally hand replicas to clients. The
  exception is the OSS Cluster API with `READONLY`, and there the data plane (`ROLE`, `CLUSTER SLOTS`)
  already answers. That needs verifying on a real cluster; see below.
- **The REST data does exist, but is a poor fit.** `GET /v1/shards?extra_info_keys=master_repl_offset&extra_info_keys=slave_repl_offset`
  returns per-shard offsets and `master_last_io_seconds_ago`. However:
  - a shard has only `node_uid`, no host or port, so mapping it to an endpoint takes another call;
  - it needs management credentials;
  - it means polling the management plane every heartbeat.
- **What to share:** only the vocabulary, a `TimeSpan` tolerance.

## Standalone replica discovery

**Today, neither core discovers replicas from a primary.** This is from reading the code, not from a test.

- **v4:**
  - `RespTopology.WantsRoles` is only set with more than one endpoint, or with sentinel. With one
    configured endpoint, `ROLE` is never sent.
  - When it is sent, the peers it names only get a *role* in `RespTopology`, not a `ServerEndPoint`.
  - Standalone routing chooses from `_multiplexer.GetEndPoints()`, so an unconfigured replica is never
    used.
- **v3:** `AutoConfigure` reads `master_host` into `ServerEndPoint.PrimaryEndPoint`, but does not add an
  endpoint.
- **Sentinel and cluster** are the only discovering modes (`ServerProvenance.Sentinel` and
  `ClusterTopology`).
- **The result:** configured with only the primary, `PreferReplica` reads all go to the primary, and
  `DemandReplica` has nothing to choose.

**This feature gives us an efficient route to discovery.** The primary's `ROLE`, sent every heartbeat
for lag, already lists every replica's `ip:port`. Discovery is then a matter of adopting those addresses:

- a new `ServerProvenance.Replication`, adopted with `activate: false` (dialled lazily, as cluster
  replicas are);
- pruned when the primary has stopped listing it for some interval. Like cluster pruning, it never
  touches configured endpoints.
- The role refresh that already exists (`ConfigCheckSeconds`) can do the same without lag sampling, at
  its own slower pace.

**It must be opt-in, separately from lag:**

- **Behaviour change.** Someone who configured only the primary and sends `PreferReplica` today gets
  primary reads. Silently starting to send those reads to replicas changes what they see.
- **Reachability.** `ROLE` reports the *announced* address, which is often unreachable from the client:
  Docker, Kubernetes pod IPs, NAT, a private network behind a load balancer.
- **TLS.** `ROLE` reports IPs, so certificate validation has to use the configured or inferred host
  name, as it does for cluster nodes reported as IPs. Verify against main #3420's rule (per-node SNI only
  for discovered *host names*).

```csharp
public bool DiscoverReplicas { get; set; } // default false; config string "discoverReplicas=true"
```

This is a separate setting because lag-aware routing is useful with an explicit endpoint list, and
discovery is useful without lag checks. It could ship before the lag work, as it is smaller, or with
phase 1 of it, since both need the same `ROLE` reply.

## Phasing

Lag and availability zone were designed together, but ship separately: lag first (#3598), the zone after. They can
ship apart because the zone only orders replicas that are already usable (decision 16), so it changes nothing that
lag decides, and lag was the feature asked for (#3470). The order of work is:

0. (Optional, independent) `DiscoverReplicas`.
1. Measurement and logging, with the routing unchanged: lag sampling, and reading the zone from `HELLO`.
   This lets us check the numbers on real deployments.
2. Routing: `DemandReplica`, `PreferReplica` (with `MaxReplicaFallbackLag`), `PreferMaster`, and
   keyless, with the zone step in each.
   With a cutoff set, this phase also includes seeding from the handshake, since the cutoff is not safe
   without it.
3. `ConnectMode.Primaries`, building on #3575's handling of servers not dialled yet: which servers are
   dialled at connect, the per-shard replica dial on first need, the dial at promotion, and the routing
   while a dial is in flight.

Not planned: the health-check probe (decision 11); a separate change if it is wanted.

## Tests

- **Unit:**
  - the ring and time-behind maths;
  - the rules when data is missing, with and without a cutoff;
  - the routing table above, using `RespTopology` with flags set directly.
- **In-process server:** canned `ROLE` replies, including an absent replica, state `sync`, and a
  replica that never answers.
- **With a cutoff:** a `PreferReplica` read issued immediately after connect goes to the primary until
  the replica has been measured, and to the replica once it has.
- **Real servers:**
  - Our compose topology has `DEBUG` disabled. A dedicated debug-enabled primary/replica pair (6386/6387) is used
    rather than enabling it on 6379/6380, which other tests share.
  - A `DEBUG SLEEP` on the replica must flip it to lagging within `MaxReplicaLag` plus two heartbeats,
    and back within a heartbeat or two once it recovers (`ReplicaLagServerTests`).
- **Cluster:** not on real servers. The cluster nodes (7000–7005) are shared, and a `DEBUG SLEEP` there would stall
  other tests; the routing and the failover re-pairing are covered against the in-process cluster instead.
- **Pairing:** a replica whose `ROLE` names its primary by an address we were not given is still measured; a
  refused `ROLE` is reported.
- **Availability zone:**
  - unit: `HELLO` replies with and without `availability_zone`, on RESP2 and RESP3;
  - routing: with two replicas, one local, every replica read goes to the local one; with the local one
    lagging (or loading), reads go to the other; with no zone configured, or no node reporting one, the
    rotation is unchanged;
  - real servers: a Valkey 8.1+ primary with two replicas in different zones (`--availability-zone`), in
    the compose topology or a dedicated container.

## To verify on a real Redis Enterprise cluster

- With the OSS Cluster API on: are replicas listed in `CLUSTER SLOTS`, and readable with `READONLY`?
- Is `ROLE` allowed, and does it report real offsets (not a proxy's)?
- Without the OSS Cluster API, nothing here applies. Confirm the feature stays inert, with no extra
  traffic and no errors.

## Open questions

1. `DiscoverReplicas`: ship it first and on its own, or together with phase 1?
2. The 75% hysteresis: is a fixed internal ratio fine, or should it be derived from the heartbeat
   interval?
3. ~~With a cutoff set, is dialling every replica at connect acceptable on a large cluster?~~ Answered by
   `ConnectMode.Primaries`: the caller chooses, and under it the cutoff costs one window per shard in use,
   resolved toward the primary.
4. The name `ConnectMode.Primaries`: it says what is dialled at connect, but not that replicas follow on
   demand. Alternatives: `PrimariesFirst`, `ReplicasOnDemand`.
