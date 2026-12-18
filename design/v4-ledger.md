# v4 ledger

The current list of what is pending on `v4` and what is waiting on a decision. **Keep it short:** when an
item closes, delete it here and let the commit message hold the story. History and reasoning live in
`v4-alpha-plan.md` (how the old core was retired) and `message-core-replacement.md` (why); closed ledger
entries live in this file's git history. Behaviour differences v3 → v4 that belong in release notes are
catalogued in `notes/v3-v4-behaviour-audit.md`.

Last updated: 2026-12-18.

## Release order (decided 2026-12-18)

1. **4.0.0-rc1:** `v4` is squash-merged into `main`, which builds as `4.0.0-rc1` (`version.json` is `4.0-rc1` with
   `versionHeightOffset: -1`), and is released from `main`. `main`'s own history is already recorded by the merge
   93bc1eda (`main` at 3.6.0), so the squash applies cleanly.
2. **NRedisStack on the RC:** its v4 PR (redis/NRedisStack#577) retargets `4.0.0-rc1` and migrates *everything*
   onto the 4.0 surface, to prove the surface works for a real extension library.
3. **GA after that migration**, with anything it turns up fixed in 4.0 first, while the API is still unshipped.

## Decisions waiting on Marc

None open.

Closed since the last update:
- **D9** (the Windows plain-TCP stall, 2026-12-13): option (a) behind a feature flag. `LargeReceiveBuffer`, on by
  default on Windows, gives TCP sockets a fixed 1MiB receive buffer; `SEREDIS_LARGERECEIVEBUFFER=0` restores
  auto-tuning. Flags now take integers: a new `SetFeatureFlag(string, long)` (and any non-zero integer in
  `SEREDIS_*`) enables a flag and keeps the number as its value - here, the buffer size in bytes.
  Documented in `docs/FeatureFlags.md`. The evidence is in Status.
- **D4** (post the v4-port findings to #3251): posted 2026-12-05
  (https://github.com/seredis/StackExchange.Redis/pull/3251#issuecomment-7435973477).
- **D3** (alpha cadence): cut whenever CI is green; what matters is that the GitHub Release is marked
  pre-release (and not latest), since `version.json`'s `-alpha` already covers NuGet. 4.0.196-alpha was cut
  2026-12-04 on cd75f7e0.
- **D8** (`Proxy.Twemproxy`): not optional. Proxy support has to work in 4.0; done, see Status.
- Earlier: **D5** — SER014 (later SER103, retired 2026-12-18) batch/transaction shipped as-is (2ca83a9d) and has not needed revisiting:
  conditions stay on the shipped `Condition` type, `RespBatch`/`RespTransaction` stay structs.

## Pending work (no decision needed)

- **Absorb `main` by merging** (absorbed through 3.6.0 on 2026-12-18, recorded by the merge 93bc1eda), little and often; resolve each conflict by re-expressing the change in v4
  terms and say how in the merge message. **The drift-check command is now misleading:** #3298 and #3355 were
  intent-ports squash-merged onto v4, so ancestry is not joined and `git rev-list --count v4..origin/main`
  overstates. Measure drift from the newest `main` commit the last port covered: the 3.5.0 absorption
  (#3403-#3415) covered through e56835e2 (#3396), and since then #3429 (50c59fc7, SslHost) was cherry-picked
  and #3433 (826b8431, twemproxy) was itself a backport of #3428/#3430, and #3449 (b8e062b4, package pins incl.
  System.Text.Json 10.0.16) was cherry-picked 2026-12-13 keeping v4's v3 baseline pin (#3457). On 2026-12-13
  the rest was ported, through 8f28c5e9 (#3454), and #3460 (4b1f7336, tunnels told the handoff target) on 2026-12-13: #3448 and #3447 as pinning tests (v4 was already correct; #3447's
  mechanism test drives v3's write lock and was not ported), #3452 directly, #3454's `TimeoutAfter` half (its
  heartbeat half has no v4 counterpart), and #3334, which also stops `ZREMRANGEBYLEX` reordering its bounds, as
  v3 never did. #3435 (release.yml) was already on v4. On 2026-12-16 `main` through ec723598 (#3474): the
  GHSA-xwcw-j975-4rq6 fix (#3476), #3455 (#3479), #3465 as pinning tests (#3477), #3468 (#3478), and #3474's
  API ship (the same 3.5.15 lines moved to Shipped here). On 2026-12-18 `main` through c48eff88 (#3494): #3488 (#3505), #3486 (the SER309 password-in-config analyzer; v4's own
  SER309, the interpolation literal rule, became SER311), and #3494 needed nothing (v4 had #3493 and its test).
  **True drift right now is none.** The final landing on `main` must be a
  real merge, never a squash.
- **Cache performance — ideas still to explore** (the design as built, with reasons and rejections:
  `design/client-side-cache.md`; tools: `CacheHitSendBenchmarks` with `--inProcess`, `cache-scaling`,
  `design/admitsim.py` — a model of doorkeeper + slabs + budget that imports RespFest's `harness.keyseq`).
  Roughly in order:
  - [ ] The gap to Lettuce's 79% hit rate (check which cache its runner uses; Caffeine's W-TinyLFU compares
    the candidate's frequency with the victim's). Model before code: second-chance eviction and
    frequency-vs-victim admission in `admitsim.py`, on standard traces (ARC/LIRS, Caffeine's simulator) as
    well as Zipf — not fitted to one benchmark. Current default measures 75.9–76.1%; under ~1 point: close.
  - [ ] Second chance at slab eviction: a write-once "touched" flag per entry; touched entries copied forward
    rather than evicted with their slab. Only if the Zipf workload shows hot keys churning out.
  - [ ] The cached miss sends untyped and parses afterwards, where an uncached send parses typed on the reader.
  - [ ] `RespMultiplexerExecutor.CanWritePreamble` still resolves a route (server selection + the endpoint
    lock) on every paired send; the executor is bound to one database, so it is probably fixed per instance.
    Check, then compute it once.
  - [ ] `RespKeyTable` nodes: check whether a key's node outlives every entry that depended on it (growth
    with the keyspace, not the cache).
  - [ ] Slab recycling via per-thread reader counters — only if large-object churn (gen2) shows up as a cost.
  - [ ] The interpolated builder: ~26ns over a 4ns floor, plus 10–15ns on every group method from
    inline-budget exhaustion (6548bffe). Draft parked as `design/parked/builder-inlining.patch`
    (`git apply` it); unmeasured.

  Rejected, with reasons in the commits: per-entry striped refcounts (~150 MB of padded counters),
  pinned-object heap for entries (no better), finalizer-driven slab recycling (interior pointers outlive
  the wrapper; finalizable objects are mid-life by construction).
- **A failed first connect waits out `ConnectTimeout`.** `ConnectAsync` waits on the endpoint's pending connect
  monitors, which v4 completes only on success (`ServerEndPoint.OnConnected`); v3 also completed them when the
  interactive connection failed (`OnDisconnected` -> "Disconnected"), so a refused port or a dead host was reported
  as soon as the attempt failed. #3508 does this for an authentication failure only
  (`OnConnectFailedDefinitively`), because a general version interacts with retry: within the timeout, a later
  attempt may still succeed. Decide which failures end the wait (refused, DNS, TLS?), and what `ConnectRetry`
  means then. Measure first: `SecureTests.ConnectWithWrongPassword` was 5s on v4 against 0.18s on v3 before #3508.
- **Replica lag (#3470).** Spec on v4: `design/replica-lag.md`. Implementation not started: measurement and
  logging first, then routing; open questions are listed in the spec.
- **Two-core leftovers:**
  - `Subscription._subscribed` / `IsSubscribed` / `AnySubscribed` now mean only "something subscribed
    this"; collapsing them changes the never-sent case — look, don't delete.
  - ~24 `ConnectionsIfCreated?.` null-tolerances; `ServerEndPoint.IsConnecting => false`.
  - Topology flows both ways between `RespTopology` and `ServerSelectionStrategy` ("phase D").
  - Test comments that still describe two cores as current, which need checking against today's behaviour
    rather than rewording: `ConfigTests.cs:434`, `RespConnectionStateTests.cs:291` and `:378`,
    `RespProtocolTests.cs:93`, `RespSubscriptionConnectionTests.cs:145`, `RespCacheInvalidationFrameTests.cs:17`,
    `LockingTests.cs:110`.

### Watch (flakes, not yet reproducible)

- **`ClusterFailoverRolesUnitTests.LosingAnEstablishedConnectionPromptsATopologyRefresh`** — once, Windows,
  PR #3441 (2026-12-05), which is test-only and elsewhere: `RedisCommandException: Command cannot be issued
  to a replica: SET` at line 159, i.e. the SET was routed while the node was still believed a replica.
- **`FailedSubscribeUnitTests.DeclinedSubscribeIsRetried`** (RESP3) — once, Windows, on the re-run of the
  same PR (2026-12-05): `Assert.NotNull` at line 91; green on the next re-run.
- **`ClusterTopologyUnitTests.ShardHeldByAddressMovesToItsAnnouncedHostname`** — once, Ubuntu, PR #3425
  (2026-12-04), which does not touch topology: the old address `127.0.0.1:6380` was still listed beside the
  announced hostname. 5 of 5 clean locally. Looks like the test reading the node list before the move has
  settled; the test came with #3359.
- **net8.0 cluster tests timing out at 10s under the full suite** (`DisabledCommandsStillConnectCluster`
  and friends). Seen 2 of 7 full runs after the per-thread operation cache (03bbb05a), 0 of 3 before;
  0 of 16 alone. If it recurs, compare with and without that commit first.
- **Known flakes:** `SentinelTests.AbortOnConnectFailFalseRecoversOnceSentinelsAppear` (Ubuntu),
  `TouchIdleTime` (6381), `RespAggregateTiming`, `ADeferredWalkNeedsNoStorageAtAll` (net8, full suite only),
  `ADeferredWalkAgainstMaterialiseThenRead` (again 2026-11-13, Windows), `SlotLessNodesAreKnownButNotConnected`
  (net8 full suite). Pub/sub under full-suite load: `PubSubRouted` and
  `KeyNotification_CanObserveSimple_ViaQueue` have each failed in two full runs (RESP2 and RESP3), always
  clean in isolation — the leading suspect if a pattern holds.
- Dropped from Watch: `GetServerByKeyMemoization` — not seen since the speculative fix d45eadf7
  (2026-10-09), across every CI run since. `QueuedResultTests.RetryTransactionFireAndForgetSharesOneCompletedTask`
  — both sightings predate #3405, which replaced the `IsCompleted` peek that failed with a bounded wait; 40/40
  clean locally since.

## Backlog (after the alpha)

- **`RedisArrayIndex` ergonomics.** It converts to `int`/`long` only by explicit checked cast, and has no
  `IComparable` or `<`/`>` operators, so `count > 0` goes through the implicit `ulong` conversion and comparing
  with an `int` needs a cast. Additive options: comparison operators and `IComparable<RedisArrayIndex>`. Shipped
  in 3.x, so additive only.
- **Done: `ActiveActiveCacheScenarioTests` run against a real Active-Active deployment** (2026-12-18, f968661c
  plus the test fix, Debug net10.0, env0 AWS multi-cluster, `re-active-active` with one member per cluster):
  passes, 4 runs of 4. Both properties hold: a write made through member1 is not answered from member0's cache
  after failback, and an inactive member's cache hears a write that reached it only through replication. The
  test needed two fixes before it could say so. It set `ConfigurationOptions.ClientCache` on the members, which
  a group has refused since the cache became a group-level setting (`MultiGroupOptions.ClientCache`). And it
  took "the cache asked the server" to mean `Stored` moved; against real replication the first read after
  failback is a fill refused as raced (`RefusedRaced`), because member0's server invalidates the key while the
  read is in flight. Measured: raced 3 runs of 3 reading straight away, stored 2 runs of 2 after a 2 s wait;
  the read returned the new value every time.
- **Alternative client-side-cache invalidation sources.** The opt-in/out story is now largely settled:
  per-multiplexer via `ConfigurationOptions.ClientCache` (null by default), per-command via the serve/store
  `CommandFlags` and `CachePolicy` (#3354, which also added `CachePolicy.Storage = External` for layered
  caches such as HybridCache). What remains: invalidation sources for deployments without usable
  `CLIENT TRACKING` (proxies, older servers, some managed offerings) — **keyspace notifications**
  (`__keyspace@<db>__:*`; needs `notify-keyspace-events` server-side, no RESP3 requirement) and **explicit
  pub/sub** (an application-defined channel the writer publishes to) — and the policy when the chosen
  source is unavailable: refuse loudly, as RESP2 + cache does today, versus degrade to no caching.
- **Client-side cache: public counters / metrics** — hits, misses, stored, refused (admission),
  invalidations, stale-served. They exist internally (`RespClientCache.Stored`, `Count`, …; tests read
  them) but nothing public: pick a shape (`System.Diagnostics.Metrics` instruments, a snapshot struct, or
  both).
- **Operation pool size at batch depth, then buffer packing.** The 2026-10-07 batch profile (SADD, 50
  callers × 100 per batch): v4 is round-trip bound, command assembly is 0.9–1.5% of samples — so packing at
  construction cannot pay — and the real lever is the operation pool's 128 slots against thousands in
  flight, which makes most operations (266 B + request bytes) allocate fresh. A larger or depth-adaptive
  pool first (watch the 8-probe `TryTake`); then batch/transaction **buffer packing** — one shared buffer,
  contiguous run to the transport. The abandoned RESPite spike implemented packing fully (PR #2959,
  `marc/respite`: `RespBatch`, `{Buffering,Merging}BatchConnection`, `SynchronizedBlockBufferSerializer`).
  Check first whether the interpolated writer's reserved `*N` prologue still lets frames sit adjacently,
  or leaves gaps that cost a copy.
- **Unobserved faults on the new surface:** a non-pooled `async ValueTask` that completes asynchronously is
  `Task`-backed (every one down-level, 10 of 13 on net6+), so a faulted one the caller drops can still
  raise `UnobservedTaskException`. Dropping an un-awaited `ValueTask` is already misuse; low priority.
- **Performance, remaining ideas** (each promises single-digit percent, so parked): `RespPayload` as a
  struct (public API, ~32 B/op); small request bytes inline in the operation; `IDatabase`'s remaining
  ~100 B/op over the context API is the `Task` plus the pool work item that runs its completion — the work
  item could go if the operation queued itself (`IThreadPoolWorkItem`, net6+); slim the operation further
  (266 B: token + registration are 24, request memory/owner/refcount 28); a growable SPSC ring for the
  pending queue (risky, three threads touch it). Not worth it: stackalloc request rendering, delaying the
  writer to coalesce, a dedicated small-buffer pool. **Warm-up** is JIT tiering, as for v3: left to
  applications, and benchmarks should warm up before measuring.
- **Trusted-callback completion:** inline completion measured and ruled out as a default (head-of-line
  blocking pins throughput to the serial 1/N ceiling — RespFest work league, `results/work-league-20261007`,
  against Respire's `CompletionScheduler`). The one variant left: batching pool wakes per parse pass with
  continuations kept asynchronous.
- **Non-nullable `AppendFormatted(double)` overload** on `RespRequestBuilder`, beside today's `double?`
  (asked for by the NRedisStack port; `long` landed with #3419's integer holes). Needs an overload-resolution
  sweep across the interpolated call sites before adding.
- **Builder "reserve"** (render once, send many without consuming): under consideration only. It needs a
  concrete render-once/send-many caller with a measured cost, since the saving is the render of a cache hit
  (~30-60ns), and a static pre-built frame is wrong across multiplexers.
- **The C# 15 memory-safety rules** (`updated-memory-safety-rules`): sized on SDK 11.0.100 and shelved until
  .NET 12 / C# 16. No shims are needed (the attributes are synthesized on every TFM), but it is ~150-250
  edits, about half of them `stackalloc` under the module-wide `[SkipLocalsInit]`, and it needs
  `LangVersion=preview` in the shipped package while the design is still moving.
- **`IServer` overload audit:** the overload-minimalism audit (`notes/api-surface/overload-audit.md`, acted
  on in #3356) deliberately did not examine `IServer` — large, node-scoped, mostly one method per command,
  but unexamined.
- **.NET 11 APIs:** runtime async and caller-driven TLS (`TlsBufferSession`), behind `IncludePreviewTargets`
  locally. A `net11.0` target only if one of them earns it: a TFM is added to use an API, not because of how a
  runtime performs, and consumers choose their runtime (decided 2026-12-13). The build already uses the stable 11
  SDK (#3463). The Linux thread-pool regression is the runtime's (dotnet/runtime#135855; fix in
  dotnet/runtime#138808); `SEREDIS_DEDICATEDTHREADS=1` remains the documented workaround for anyone hit by it.

## Status

Newest first; closed entries are deleted (this file's git history holds them).

- **2026-12-18: ready for the RC.**
  - `main` absorbed up to 3.6.0:
    - #3524: `CommandFlags.PreferAny`, declared last for .NET Framework's enum formatting;
    - #3525: tests for #3506;
    - #3527: `VectorSetRange` is never null;
    - #3528: #3253, #3471, #3241 and #3258, and the #3510 API promotion, so the shipped API matches `main`'s;
    - the merge 93bc1eda.
  - #3526: `RespBatch`/`RespTransaction.ExecuteAsync` return `ValueTask`, and `AppendFormatted(double)` is added.
  - `version.json` is `4.0-rc1` (db7ce214). The docs site carries a pre-release banner, `prerelease_banner` in
    `docs/_config.yml`, cleared at GA (fc8c1708). `CONTRIBUTING.md` documents the branches: `main` is 4.x, `v3`
    and `v2` are maintenance, and `v1.2.x` is reference only. `AGENTS.md` describes the v4 architecture.
  - The alpha packages are unlisted and deprecated on NuGet.
  - Merged the same day:
    - #3529 and #3531, comments that still described the v3 pipeline as live, and dead code;
    - #3530, which removes the unused public `RespFrameWriter` and `RespHandlers.NullableValueLease`;
    - #3532, which rewrites the command skills for the group surface: new commands go on the command groups only,
      not on `IDatabase`/`IServer` unless that is explicitly asked for;
    - #3533, `docs/Upgrading.md`: nothing has to change; the case for the groups (performance, discoverability,
      cancellation); what to check. Release notes link to it. The `ReadLease` source break is one line in the
      release notes, not on that page: it only reaches code reading replies with `RespReader` directly.
  - Left before rc1: the release notes, and the squash of `v4` into `main` (Marc's go-ahead).

- **2026-12-18: `preventthreadtheft` works again** (#3517). v4 kept the flag, and its automatic setting under classic
  ASP.NET, but nothing read it, so an awaited operation under a context whose `Post` runs inline resumed on the reader.
  With the flag on, the captured context is now posted to from the thread pool. `ThreadTheftTests`.
- **2026-12-18: experimental scope cut for the RC.** Retired: SER011 (Redis 8.12) and SER012 (cluster slot stats) in
  #3516, SER103 (context-surface batches and transactions) in #3518 - a batch completes when written, both stay
  structs - and SER002/003/006 pages now say so. RESPite is described as a lower-level RESP utility library open for
  direct use, and `AsciiHash` left SER004 (#3519); SER004 now covers only buffer pooling and frame scanning.
  Still experimental: SER004, SER005, SER009, SER101, SER102.
- **2026-12-18: subscription re-aim no longer waits for its in-flight send to fail.** Measured on Windows on top of
  #3407: 9-29ms from black-holing the node to the subscription leaving it, including with the refusal delayed by 3s
  (it was ~2s before).

- **2026-12-17: retries work after a lost connection again, and the test-coverage debts are all paid.** Every command on
  a lost connection was given one shared exception, without its own flags or sent status, so `WithRetry` would not retry
  even a `GET`. Each now gets its own (`ExceptionFactory.PerCommand`, v3's `PerMessage`). Found from the last of the
  regression pins lost with the old core; most of the nine turned out to be covering a live bug
  (`notes/v3-v4-behaviour-audit.md`).
- **2026-12-17: connect-timeout messages name the host plainly**, not as `Unspecified/host`: the occasional
  `NoConnectionException` failure. `TransportCloseTests.AConnectTimeoutNamesTheHostPlainly`.
- **2026-12-17: the "nothing inbound" stall was an empty page at the front of the send buffer.** `CycleBuffer` sizes a
  page from the previous one, so a small page could be emptied, be too small for the next write, and be trimmed to
  nothing with a bigger one added after it. It was then offered as "no data": the writer went idle with requests still
  to send, for the rest of that connection's life. Found from the watchdog in `RespCacheChurnTests` (12,609 bytes
  committed, writer idle, and exactly that many missing at the server). Also in 3.x since 3.0.7.
  `CycleBufferTests.CommittedDataIsAlwaysOffered`.
- **2026-12-17: a same-endpoint `MOVED` no longer dials twice.** If a command had already reconnected while the drop was
  being recorded, the forced dial replaced that connection without closing it. Found from `MovedUnitTests` failing
  when run alone on net481. `MovedToSameEndpoint_DoesNotDialAgainIfAlreadyReconnected`.
- **2026-12-17: a failed read reaches callers as `RedisConnectionException`, as in v3.** They were given whatever the
  stream threw: an `IOException`, or a cancellation that looked like their own. `AFailedReadIsAConnectionFailure`.
- **2026-12-17: a custom `DuplexTransport` is flushed under the write lock again, as in v3.** v4 flushed after releasing
  it, so a transport with no lock of its own could send a request twice, and every later caller got somebody else's
  reply. The lock's holder now flushes before letting go; our stream transport has its own lock and is still flushed
  outside ours (`DuplexTransport.SynchronizesWrites`). A `Flush` that throws is now a failed write.
- **2026-12-17: a close no longer frees the receive buffer while a reply is being read from it.** `Close` can run on
  any thread and released `_inbound` itself, so a reply being parsed could be read out of memory already back in the
  pool. Whichever finishes last now releases it (`RespConnection._receiveState`). Found by tightening
  `OrdinaryClosureTests`, which also showed callers getting a raw `InvalidOperationException` when a write raced a
  close (now `SocketClosed`): 10 of 25 runs failed before, none of 50 after. Also in 4.0.237-alpha and earlier.
- **2026-12-17: a failed write takes the connection out of use (#2919 again, in v4's core).** Re-pinning the audit debt
  found that v4 had the bug: after a write that threw (no memory for a buffer, or a tunnel's transport throwing), the
  request stayed queued and later callers on that connection got each other's replies. `RespConnection._writeFault` is
  set before anything that can fail, stops further writes and reply matching, and the connection closes once the write
  lock is released. The command fails with `RedisConnectionException`, not the raw exception. Same fix: with
  `CombineWrites`, a failure writing for another sender left the write lock held. 4.0.237-alpha and earlier have both.
- **2026-12-17: a failed connect no longer takes the backlog out of the queue to decide its fate.** When it was then
  kept, the gap let counters miss it (the `TotalOutstandingIncludesBacklogQueue` flake), and let another connect send
  newer commands first. Also, commands held by a batch or transaction that was waiting for the connection were put
  back after a dispose, so their callers were never answered; they are now failed.
- **2026-12-17: 4.0.237-alpha cut** on 9ae56ba4, with the GHSA-xwcw-j975-4rq6 fix.
- **2026-12-16: transport-owning tunnels follow a `MOVING` too (#3455 from `main`).** `Tunnel` gains
  `ConnectTransportAsync(endpoint, connectTo, ...)`, which the library now calls (its default calls the old
  overload), and `DuplexTransport` gains a virtual `RemoteEndPoint` (default null). `RespTransportFactory` passes
  `HandoffTarget ?? endpoint` and takes the connection's remote address from what the transport reports (read
  safely: a throw is "unknown"; IPv4-mapped IPv6 is reported as IPv4), so the moving-endpoint type and the DNS
  probe work behind a transport as they do behind a socket. `LoggingTunnel` forwards both. `TransportMaintenanceTests`
  came over unchanged; all 8 fail on v4 without the factory change. Closes the gap left by #3458 and #3461.
- **2026-12-16: log values never expose an object graph (#3468 from `main`).** A structured-logging provider
  can serialize a logged object's whole graph, and on `main` a `PhysicalBridge` reached the password through
  `Multiplexer.Configuration` (#3467). v4 had no bridge (`LogInformationResurrecting` already took a string) but
  still logged `ServerCounters` raw in the server summary; it is now wrapped in `ServerCountersLogValue`.
  `LoggerValueTests` came over unchanged: the reflection check fails on v4 without the wrapper.
- **2026-12-16: unsubscribe after a role change (#3465 from `main`) - pinning tests only.** On `main` an
  unsubscribe carried the subscription's primary/replica preference, so after a role swap the client refused to
  send it to the connection that owned the subscription. v4 already unsubscribes on the owning server, and both
  of main's tests pass unchanged on v4 without a code change. The second test drained each subscription
  connection with an old-core internal round trip; on v4 it checks the server-side subscriber count instead.
- **2026-12-16: `MaxReplySize` and RESP length hardening (GHSA-xwcw-j975-4rq6, #3476 from `main`).** A reply
  whose declared size exceeds `ConfigurationOptions.MaxReplySize` (default 2 GiB) fails the connection before it is
  buffered. The `RespReader` bulk-length and streaming-chunk bounds checks, aggregate counts, scan deltas and frame
  arithmetic are computed in `long`, so a length near `int.MaxValue` cannot wrap. v4 only: a frame larger than any
  receive buffer can hold (`MaxBufferSize`) fails the connection instead of overflowing the growth arithmetic;
  v4's geometric growth is kept, and main's `EffectiveMaxReplySize` was not ported because that close covers it.
- **2026-12-16: the command-group types are `Redis*`.** `RespArrays` ... `RespVectorSets` are now
  `RedisArrays` ... `RedisVectorSets`: they are the Redis command surface. `Resp` stays on the protocol and
  infrastructure types (batch, transaction, contexts, executor, `Protocol`), and on the borrowed counterparts of
  owned `Redis*` types (`RespKey`, `RespResult`, `RespValue`, `RespNameValueEntry`, the stream replies). The
  accessors (`db.Hashes`) and the static method classes (`Hashes`) were already unprefixed, so callers only see
  the change where they name the type. Historical design notes keep the old names.
- **2026-12-15: a flush racing a fill could leave an entry no invalidation reaches.** Found running the
  `seredis/demos` caching app against v4: after `FLUSHDB`, one trial in 20 served a cached nil for the full
  60s `TimeToLive` despite a later `SET` from another connection. `RespKeyTable.GetOrAdd` looks the key up
  without a lock and then revives the node (`EnsureLive`); `InvalidateAll` could stamp and drop the node
  between the two, so the fill recorded a fresh generation against a node the table no longer held. Removal
  now retires the node, `EnsureLive` refuses a retired node, and `GetOrAdd` goes back through the locked path.
  Pinned by `RespKeyTableTests` (the stress test fails every run without the fix). After the fix, 100
  `FLUSHDB` trials per mode showed a worst window of 18ms.
- **2026-12-13: tunnels are told the handoff target (#3460 from `main`).** After #3458 a plain socket dialled a
  `MOVING`'s named successor, but a tunnel was still asked only about the logical endpoint - and a proxied client
  does get a successor, since the endpoint type is classified from the proxy's address. `Tunnel` gains
  `GetSocketConnectEndpointAsync(endpoint, connectTo, ct)` (the default dials `connectTo` where it would have
  dialled the endpoint) and `BeforeAuthenticateAsync(endpoint, connectTo, ...)`; `HttpProxy` `CONNECT`s to
  `connectTo`, `LoggingTunnel` forwards both. `RespTransportFactory` passes `HandoffTarget ?? endpoint` to both.
  Transport-owning tunnels still wait on #3455.
- **2026-12-13: the Windows plain-TCP stall is the receive window; `LargeReceiveBuffer` fixes it (D9).** With
  enough reply bytes in flight on one connection (about 512KiB: 64 callers x 8KiB, or 32 x 16KiB), plain TCP on
  Windows loopback dropped to ~50k ops/s at 16KiB with a ~15ms p99, against ~150k for TLS or 16 callers.
  Reproduced against Garnet, so not the toy server. Instrumented (since removed): every request was already
  written, the long gaps had nothing in the socket, the short ones a full 64KiB waiting - the window fills
  while we copy and scan, the server stops at zero window, and Windows takes about a tick to restart it. A
  bare-socket client with a 16KiB or 64KiB buffer stalls the same way. Not GC, leases, the read/write modes or
  Nagle. Client `ReceiveBufferSize` at 16KiB x 64: default 51.7k ops/s (8,666 requests over 10ms); 64KiB
  11.9k; 256KiB 62.1k; 1MiB 164.5k (p99 0.63ms, none over 10ms); 4MiB 196.7k. Windows only: fixing the size
  turns off auto-tuning, and on Linux `net.core.rmem_max` (~208KiB) caps it. Untested: Linux, real networks.
  `toys/TcpStallBench` reproduces it (`BENCH_RCVBUF` varies the buffer; `SEREDIS_LARGERECEIVEBUFFER=0` shows
  the stall again).
- **2026-12-13: a `MOVING` that names a successor dials it again (#3456).** On `main`, `PhysicalConnection`
  dials `ServerEndPoint.HandoffTarget` in place of the endpoint for as long as the announced window lasts; that
  went with the old core, and `RespTransportFactory.ConnectAsync` took the logical endpoint only, so v4 recorded
  the successor and then reconnected to the node being retired. The factory now takes the target as a separate
  dial address; identity, the hooks and the TLS host/SNI stay on the logical endpoint, and (as on `main`) a
  tunnel's own answer wins. Pinned by `HandoffDialTests`, which puts the in-process server behind two real
  loopback listeners - the in-process transport routes by endpoint, so it could only ever check the intent.
  Transport-owning tunnels follow when `main`'s #3455 (a `connectTo` overload and `DuplexTransport.RemoteEndPoint`)
  is ported. **Lesson:** the core swap dropped a behaviour that only a socket could observe; other "recorded but
  not acted on" state deserves the same check.
- **2026-12-07: a multi-segment raw reply is copied once.** `RespPayloadOperation.ParseFrame` linearized a
  frame that straddles buffer segments into a scratch array and then copied it again into the payload;
  `RespPayload.Create(in ReadOnlySequence<byte>)` copies it straight in. From #3364.
- **2026-12-06: CI runs `RESPite.Tests` on .NET Framework.** Ubuntu ran them on net10.0 only, and the Windows
  job ran only `StackExchange.Redis.Tests`, so net481 never saw them - and one was failing there unnoticed:
  `RespReader.CopyTo(Span<char>)` could leave the high half of a surrogate pair in the caller's buffer one
  past the count it returned, because the framework's decoder writes it before finding the low half will not
  fit. Direct decoding now holds back the target's last char, so a cut-off pair always lands in the tail,
  which takes whole characters only. Pinned by `RespReaderTests.CopyToChars_NeverWritesPastWhatItReports`
  (every target length, contiguous and chunk-per-byte).
- **2026-12-05: background connection work no longer reports ordinary closures as `InternalError`.** Five
  fire-and-forget catch-alls in `RespConnectionManager` (the subscription and interactive re-dials, the
  connect loop, the configuration-channel subscribes) announced a refused or killed connection as an
  internal library fault, on top of the ordinary reporting (last fault, log, retry). Connection, timeout,
  cancellation and dispose-time faults are now skipped there; anything else (`NOPERM`, a real bug) is still
  raised. Pinned by `OrdinaryClosureTests`, which re-pins audit debt 6.
- **2026-12-05: a close racing a send no longer orphans the request.** `RespConnection` senders check closed
  before taking the write lock, and `Close` (which does not take it) drains `_pending`: a request staged after
  the drain sat in a dead connection's queue, never answered or failed, and invisible to the heartbeat (which
  times out the replacement) - found by `OrdinaryClosureTests` as a writer waiting out the 2-minute test
  backstop. `Stage` now re-checks closed after enqueueing and fails what is left, as `Park` already did.
  Pinned in `RespConnectionTests.ACloseThatRacesASendStillFailsTheRequest`.
- **2026-12-05: `CancellationTests.WithCancellation_CancelledToken_...` no longer races.** It cancels through
  `Strings.SetAsync`'s own token instead of `Task.WaitAsync`, and also pins that a pre-cancelled call is never
  sent (the key stays absent); the net481 skip that only existed for `WaitAsync` is gone.
- **2026-12-05: `MaintenanceOptInServerTests.SequenceIdsAdvanceAndCanBeRepeated` fixed; it was not ordering.**
  The class connected under the suite's default protocol (RESP2) and then sent push frames, which a RESP2
  connection reads as an unsolicited reply ("A reply arrived with no operation pending") and drops; the replay
  then reached nobody. net481 lost that race every time, net10 usually won it. The three sending tests now
  connect RESP3 with the client's own opt-in off, and the replay waits a round trip so the race cannot hide it.
- **2026-12-05: a renamed `MULTI`/`EXEC`/`UNWATCH` is honoured.** They were pre-built frames that ignored the command
  map (left open by the Twemproxy entry below); `CommandMap.GetTransactionFrame` now builds them once per map, and a
  map that disables `UNWATCH` skips it. Pinned in `RespTransactionTests`.
- **2026-12-05: abandoned connects let go.** A timed-out attempt in the default (async) mode kept its socket in
  SYN-SENT until the OS gave up; the connect token now disposes the socket, as the dedicated-thread path did, which
  also releases a stalled TLS handshake. The handshake and the configuration-channel subscribe honour their token by
  closing the not-yet-published connection, so a silent server is hung up on at the connect timeout rather than
  after every request's own. `PrepareRunAsync` lost a token nothing passed. Pinned by `ConnectAbandonTests`.
- **2026-12-05: `Proxy.Twemproxy` works (D8).** Verified against a real twemproxy: a new `twemproxy` compose
  service (0.5.0, port 7016, in front of 6379), which Ubuntu CI starts with the rest; Windows/WSL skips.
  #3428 restored the two missing v3 behaviours: transactions refused at creation (MULTI/EXEC/DISCARD were
  fixed frames that never consulted the command map) and cross-slot multi-key commands refused
  (`RespTopology.RefusesCrossSlot`). #3430 made `CommandMap.Twemproxy` an include list taken from
  twemproxy 0.5.0's parser, so anything newer is refused client-side instead of costing a reconnect;
  `ROLE` had been allowed, which would have dropped a multi-endpoint twemproxy connection. Pinned by
  `TwemproxyTests`. Still open, and not twemproxy-specific: a command map that *renames* MULTI/EXEC is
  ignored by the same fixed frames.
- **2026-12-04: #3425** — group methods forward their `CancellationToken` through every private core:
  geo search/search-and-store, `Bitmaps.FieldAsync`, `Keys.SortAsync`/`SortAndStoreAsync`,
  `VectorSets.SimilaritySearchAsync`, and the list push and multi-key pop methods all dropped it. Pinned by
  `CancellationForwardingTests`. The connection-path leftovers are under Pending.
- **2026-12-04: ledger refresh.** Closed since 2026-11-17 and removed above: the Windows-red
  `ServerTakesPrecendenceOverSnapshot` (#3360: a declined dial no longer overwrites the endpoint's last
  fault), the #3333 drift (#3359), the #3353 port (#3407), and the `RequestBufferPool` coverage debt
  (#3416). Twemproxy moved from Pending to Decisions (D8).
- **Late November / December, shipped in order:** the **main 3.5.0 absorption** (#3399, #3403-#3415:
  pub/sub channel slots, overlapping-restore de-dup, ack-driven retirement and heartbeat subscribe retry,
  non-blocking sentinel recovery and replica reconcile, LOADING-replica reroute, `ReauthenticateAsync`,
  Redis 8.12 commands, the 3.5.0 API surface); #3401 the generated scripts/functions design; #3398 the
  NOSCRIPT retry built from the rendered EVALSHA; #3404 transactions honour replica preference and profile
  as EXEC; #3405 retry-transaction proxy tasks; #3416 `RequestBufferPool` honoured for request staging,
  request hashes computed once; #3417 the two Debug-only test failures; #3419 integer holes on C# 10-12;
  #3421 a sync unsubscribe no longer waits behind an in-flight subscribe; #3422/#3423
  `RespRequestBuilder.Holder`, to carry a part-built request across an `await`.
- **2026-11-17: ledger refresh.** Closed since 2026-10-13 and removed above, the headline being the
  **method-replaying decorators are gone** (#3338 + the tx-retry work): `KeyPrefixed*` (~4,100 lines of
  member-by-member tests with them), `RetryDatabase`, `RetryTransaction`, the `[AutoDatabase]` generator and
  `CapturedArgs` are deleted; `WithKeyPrefix`/`WithRetry` re-context onto the executor chain, retrying
  transactions replay frames per attempt (`RespRetryTransactionExecutor`) and now carry `asyncState`, and
  `MultiGroupDatabase` is a slim `RedisDatabase` over `RespGroupExecutor`. The stale `RetryDatabase`/
  `RespRetryExecutor` comments went with the files.
- **November, shipped in order:** #3349 cache hits reuse the deserialized result for provably-shareable
  types (with #3350's per-key removal notifications folded into its branch) — the HybridCache enablers;
  #3338 decorators onto the context/executor core; #3354 per-command cache serve/store flags and
  `CachePolicy.Storage = External`; #3355 intent-merge of `main` to 3.4.31 (MOVING drain hold, CLUSTER
  SLOT-STATS, keyed routing tests, SER1xx experiment block); #3356 overload minimalism (`SortedSetRange`,
  `Expiration` on RESTORE, `GeoCenter`; audit and outcome in `notes/api-surface/overload-audit.md`).
- **2026-11-03: independent v3 → v4 behaviour audit** for release notes: `notes/v3-v4-behaviour-audit.md`.
  Empirical headline: both branches' full suites, same server, fail on exactly the same tests; v4 runs
  ~1,270 more, all new coverage. Its "known gaps" and "test-coverage debts" are folded into Pending above.
- **2026-10-30: ASK re-sends drop the `CLIENT CACHING` prefix and `ASKING` is exempt from the sequence
  check** (4744cfc7) — the two one-shot server flags cannot be ordered so both survive; the redirect wins,
  the cache refuses the prefix-dropped reply (`RefusedUntracked`). `design/command-flow.md` has the detail.
- **2026-10-29: high-integrity mode restored** (`ConfigurationOptions.HighIntegrity`, lost with the old
  core): `ECHO <counter>` behind every checked command at the `Stage` choke point, reply held until the
  check validates, `ResponseIntegrityFailure` on mismatch. After the look-ahead + staged-write mitigation
  (9106f4ce, 91810686): allocation per op equal to mode-off, RSS at baseline; cost of the mode is −5%
  sequential, −18…−26% at high concurrency — the rest is the mode itself (twice the frames each way).
  Mechanism and tests: `design/command-flow.md`, `RespSequenceCheckTests`, `HighIntegrityWireTests`.
- `v4` branched 2026-10-06 from `marc/v4-core-operation`; packages compute as `4.0.N-alpha` (latest
  4.0.196-alpha, 2026-12-04), assembly version `4.0.0.0`. `main` drift: none (the 3.5.0 absorption covered
  through #3396, then #3429, #3433, #3449 and the 2026-12-13 ports through #3460; the rev-list count overstates since the squashed intent-ports). CI at the branch head
  75992dad (#3425): green on Ubuntu and Windows, after one re-run of a flake (see Watch).
