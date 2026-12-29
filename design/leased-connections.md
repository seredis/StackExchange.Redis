# Blocking commands on dedicated connections

Status: **implemented** in #3539, for 4.0, with the whole feature behind one experimental ID (`SER104`) so that its shape
can still move after GA. The design below is what was agreed; [As built](#as-built) records where the implementation
departs from it, and what was left out of the first cut.

## The problem

Blocking commands - `BLPOP`, `BRPOP`, `BLMOVE`, `BLMPOP`, `BZPOPMIN`/`BZPOPMAX`, `BZMPOP`, `XREAD`/`XREADGROUP` with
`BLOCK`, `WAIT`, `WAITAOF` - park the *connection* on the server until they are satisfied or time out. On a multiplexed
connection that is fatal: every command behind the blocked one waits too, the heartbeat times the blocker out at
`AsyncTimeout` while the server is still holding it, and the dead-socket rule can then drop the connection for everyone.
So the library has always refused them as policy (`docs/CommandCoverage.md`, `docs/PipelinesMultiplexers.md`), and the
only escape has been a raw `Execute("BLPOP", ...)` that hurts exactly as described.

That policy was right for a shared connection, and it is not going away. What is missing is a connection that is *not*
shared, for as long as one blocking command needs it. Extension libraries hit this first - NRedisStack's blocking
commands have nowhere honest to go on the 4.0 surface - and 4.0 is the release where adding to the surface costs least.

## Design

Two layers, one implementation: blocking methods on the ordinary groups, which is what most callers use, built on a
public connection lease, which is what extension libraries build their own blocking commands on and the only place
`WAIT` means anything.

## Blocking methods on the ordinary groups

The blocking commands sit next to their non-blocking relatives, and each call borrows a dedicated connection for its
own duration:

```csharp
var db = muxer.GetDatabaseContext();
var item = await db.Lists.BlockingLeftPopAsync(["q:1", "q:2"], TimeSpan.FromSeconds(30), cancellationToken);
var entries = await db.Streams.BlockingReadAsync(positions, count: 10, TimeSpan.FromSeconds(5), cancellationToken);
```

Inside, the method leases a connection through its context - the public API below, nothing private - sends the one
command on it, and returns the connection:

```csharp
// roughly, in Groups/Lists.Methods.cs; an extension library writes exactly the same thing
await using var lease = await context.LeaseConnectionAsync(key, flags, cancellationToken);
return await lease.Database.SendAsync($"{RedisCommand.BLPOP}{keys}{timeout:sblock}", handler, cancellationToken);
```

- **The commands**: `BlockingLeftPopAsync` / `BlockingRightPopAsync` (`BLPOP`/`BRPOP`), `BlockingMoveAsync` (`BLMOVE`;
  `BRPOPLPUSH` as its legacy spelling), `BlockingPopAsync` (`BLMPOP`) on `Lists`; `BlockingPopMinAsync` /
  `BlockingPopMaxAsync` / `BlockingPopAsync` (`BZPOPMIN`/`BZPOPMAX`/`BZMPOP`) on `SortedSets`; `BlockingReadAsync` /
  `BlockingReadGroupAsync` (`XREAD`/`XREADGROUP ... BLOCK`) on `Streams`. Each one `[Experimental(SER104)]`.
- **The `Blocking` prefix is deliberate.** It says the call holds a socket for up to its timeout, which an overload such
  as `LeftPopAsync(keys, TimeSpan timeout)` would hide. (It shares a word with `RespContext.Blocking()`, which means
  sync-over-async; at method level the two read differently enough, and the docs spell out the difference.)
- **`WAIT` and `WAITAOF` are not group methods**: they live on the lease (below), the only shape where they mean
  anything.
- **Extension libraries** implement their own blocking commands the same way, through the same public lease; that is
  where NRedisStack's blocking commands land.

### The rules

**Asynchronous, without jamming the multiplexer.** The lease is its own socket, dialled with the multiplexer's
configuration (`RespTransportFactory.ConnectAsync`: tunnel, proxy, TLS) and its own handshake, so nothing it does can
hold up a shared connection. Through `ctx.Blocking()` the methods work, and hold the calling thread for the whole wait;
that is the caller's explicit choice, and the docs warn about what it does to the thread pool.

**Routing as usual.** The context routes the call by key exactly as it would route `LPOP`, and the lease is taken on that
endpoint (primary, unless the flags allow a replica and the command is a read - `XREAD BLOCK` can be; the pops cannot).
A `MOVED` or `ASK` means the server did not run the command, so it is safe to follow once, on a lease from the new
owner; after that it surfaces as the `RedisServerException` it is. Multi-key commands keep the usual same-slot rule.

**Batches and transactions refuse them.** Inside `MULTI` a blocking command does not block (the server runs it
immediately), and in a batch it would hold everything queued after it - neither is what the caller asked for. The
capability is an executor's to offer (below), and the batch and transaction executors do not offer it, so the call
throws `NotSupportedException` at once.

**No pub/sub, and no client-side caching, on the leased connection.** The handshake neither subscribes nor enables
tracking, and no push handler is attached; a push frame on a lease is a protocol fault and closes it. The blocking
commands are pops and stream reads, so there is nothing to cache, and coherence is unaffected: the server invalidates
the shared cache whoever writes, so a pop through a lease invalidates it like any other write.

**Cancellation does not have to doom the connection.** A token that fires while a blocking command is in flight is
answered at once (`OperationCanceledException`, as everywhere else), and the library then sends
`CLIENT UNBLOCK <client-id> TIMEOUT` **from the multiplexer's ordinary connection** to that server. The server ends the
blocked command as if it had timed out (a null reply), the lease's pending slot absorbs it, and the connection is clean
again and goes back to the pool. Only if that fails - an older server, one that does not implement it, a timeout on
the unblock - is the connection closed rather than pooled. An item that a racing pop took before the unblock landed is
lost to the caller who cancelled, which is the contract cancellation already has ("one already written still runs on
the server, and its reply is discarded").

**Only acquisition has a timeout; commands on a lease have none.** The client imposes no deadline on a command it sends
on a lease: a blocking command's wait is the server's block time, which the caller chose, and a client timer on top of
it would only be a second, artificial guess at the same thing (and commands on one socket queue behind each other, so
any per-command timer would also fire on a `GET` that is merely waiting behind a `BLPOP`). The caller's cancellation
token is the way out, as it is for anything they choose to wait on. What *is* bounded is taking the lease: waiting for
a free slot, and the dial.

**A pool, which every call uses.** Dialling plus handshake is several round trips, and a worker looping on
`BlockingLeftPopAsync` must not pay that per message. So: an idle pool per endpoint, filled on demand (no pre-dial);
a connection goes back to it when it is clean (nothing in flight, not timed out, not cancelled without a successful
unblock), its database put back lazily by the next user's first command (the *connection* tracks which database it is on,
and every command - from whichever lease - compares against that and emits `SELECT` only when it differs; nothing assumes a
reused connection is on the default database. `RESET` is not an option, since it also drops authentication). Idle connections are
closed after an idle timeout (60s as built; they are not pinged, so one the server dropped while idle fails the next lease's
first command); connections in use are not touched.

**The cost is a socket per waiting caller, so there is a cap: `MaxLeasedConnections`.** 200 concurrent
`BlockingLeftPopAsync` calls are 200 sockets, and nothing in the call says so. So the number of connections *actively
leased* is capped, by a configuration option:

- **`ConfigurationOptions.MaxLeasedConnections`** (config string `maxLeased=`), default **5**, `[Experimental(SER104)]`
  like the rest. (`MaxBlocking` was the first name; "leased" is the accurate one, since a lease held only for `WAIT`
  blocks nothing.) `0` turns leasing off: every acquire fails at once, with the message below. Negative is rejected.
- **Per endpoint**: each server gets its own count, its own waiters and its own idle pool. `maxclients` is a
  per-server limit, so this is the number an operator sizes against ("each server sees at most 5 leased connections
  from each client process"); and on a cluster, a burst of blocking calls against one shard cannot take the slots
  that callers of every other shard need - which a single per-multiplexer count would allow. The cost is that the
  process-wide total is the cap times the endpoints leased against; the docs say so. Idle pooled connections do not
  count; each endpoint's idle pool is trimmed to at most the cap, since more could never be used at once.
- **The count follows the endpoint, not its role.** A lease taken against a primary that is then demoted keeps its
  slot on that endpoint until it is disposed; a new lease routed to the new primary counts there.
- **A slot is taken before the dial**, so connections being dialled count, and a dial or handshake that fails gives its
  slot back and surfaces as the ordinary `RedisConnectionException` - not as the cap.
- **Acquiring waits, with a timeout and a token.** `LeaseConnectionAsync(key, flags, TimeSpan? timeout = null,
  CancellationToken cancellationToken = default)`: `null` means the configured `AsyncTimeout`. Waiters are served first
  come, first served. The `Blocking*` methods use the `AsyncTimeout` default and their own token; their surface does not
  grow an acquire timeout. Note that a blocking call's total wait is then acquire plus block.
- **Failing to acquire says exactly why.** A `RedisTimeoutException` (so existing timeout handling still catches it)
  whose message names the setting and the state, for example: *"Timed out after 5000ms waiting to lease a connection to
  127.0.0.1:6379: 5 of 5 leased connections are in use (ConfigurationOptions.MaxLeasedConnections, config `maxLeased=5`).
  Each in-flight Blocking\* call and each undisposed RespConnectionLease holds one; dispose leases when done, or raise the
  limit. Waiting: 3; leaked (collected without being disposed): 0."* The same counts are meant to appear, per endpoint, in
  `GetCounters()` and in the multiplexer's status text (not in the first cut).
- **A lease taken inside a lease costs nothing**: a `Blocking*` call on a lease's own context runs on that lease's
  connection and does not take a second slot.

**A lease that is never disposed still gives its slot back.** A leaked lease would otherwise pin a slot for ever, and
with a cap of 5, five leaks stop every blocking call in the process. So the heartbeat reclaims leases nobody disposed -
without a finalizer:

- the pool's registry holds each lease **weakly**, and its connection strongly. A heartbeat pass that finds the lease
  collected **releases the slot** and counts a leak (the acquire failure message, and a warning through the configured
  logger - in DEBUG builds with the stack that took the lease);
- it **never returns the connection to the pool**: its state is unknown (a command may be mid-flight, a `SELECT` or
  `CLIENT` state may be left over), so it is closed. Nothing on the socket happens on the finalizer thread, because
  there is no finalizer.
- **The lease stays reachable from every handle**: the leased executor holds it, and every context the lease hands
  out holds the executor, so a caller who drops the lease but keeps using a context from it is not reclaimed from
  under, and the slot is released only when nothing can still send on the connection. (The flip side: a command still
  in flight keeps its executor, and so its lease, reachable - correctly, since the connection is still in use.)
- `Dispose` is idempotent. Disposing with a command still in flight releases it with `CLIENT UNBLOCK` and waits,
  bounded by `AsyncTimeout`, for its reply to drain; the connection is pooled if that worked and closed if not.
  `DisposeAsync` waits for this; `Dispose` does it in the background.

**Other edges of the count.** Multiplexer dispose faults waiting acquirers (`ObjectDisposedException`) as well as leases
in use. Closing a leased connection for any reason - a timeout, failover, a handoff - releases its slot when the lease is
disposed, not before, so the count stays "leases the caller holds", and the lease's next command fails fast as
disconnected rather than silently re-dialling.

**Failover and dispose interrupt.** The connection manager keeps a registry of leased connections (idle and in use),
and every place that tears down its own connections learns to include them:

| Event | Idle pooled connection | Connection in use |
| --- | --- | --- |
| multiplexer `Dispose`/`Close` | closed | closed; the command faults `RedisConnectionException(ConnectionDisposed)` |
| maintenance `MOVING` handoff (`BeginHandoffHold`, then `RecycleConnections`) | closed, at both steps | left alone - it may be blocked, and closing it could lose a popped item; closed on release (dialled before the handoff), and the server closes it when the handoff completes |
| primary demoted (`RecycleConnections`) | closed | left alone; closed on release |
| Active-Active switch (`MultiGroupMultiplexer.SetActive`) | the old member's pools closed | left alone on the old member; closed on release |
| re-authentication (`ReauthenticateAsync`, or `AUTH` via `IServer.Execute`) | re-`AUTH`ed in place, out of the pool meanwhile; closed if refused | `AUTH` pipelined on it (after the block, if blocked); closed on release unless it was accepted |

A blocking command is never re-run on another connection behind the caller's back: the first run may already have
popped an item. They are `CommandRetryNever` today, and stay so.

## The lease itself: public

The machinery above is a lease - one connection, held for a while, then returned - and it is public, for two reasons.
**Extension libraries** have to be able to write their own blocking commands exactly as the library writes `BLPOP`,
which means the lease they are built on cannot be internal. And **`WAIT`** needs a connection the caller holds across
several commands, which only an explicit lease is. So the lease is a root object the caller holds as long as they like:

```csharp
await using var lease = await muxer.LeaseConnectionAsync(key, CommandFlags.None, cancellationToken);
// or, from any keyspace context, routed and in its database: await ctx.LeaseConnectionAsync(key, flags, ct)

var db = lease.GetDatabaseContext(12);                 // the ordinary groups, all on this one socket
await db.Strings.SetAsync("order:1", payload);
long acked = await lease.WaitAsync(replicas: 1, TimeSpan.FromSeconds(1));   // WAIT: counts THIS connection's writes
var info = await lease.Server.Diagnostics.InfoAsync();                     // the server groups
```

**Why `WAIT` lives here.** `WAIT` and `WAITAOF` count replica acknowledgements of writes made on *the same
connection*. On a connection leased just for the call it has written nothing, so the answer is always immediate and
meaningless; on the shared connection it blocks everybody. Only a caller who writes *and* waits on one dedicated
connection can use it honestly, which is exactly what an explicit lease is. The rest of the motivation is the same
thing more generally: any sequence that needs one connection - a run of commands whose ordering relative to others
matters, `CLIENT` state, a long `MONITOR`-like read - has nowhere to go today.

**How the layers fit.** The lease's contexts are ordinary contexts over a lease executor, so the whole group surface
works on them - including the `Blocking*` methods, whose "lease a connection" request the lease executor answers with
*itself* rather than taking another. The public surface is:

- `LeaseConnectionAsync(key | endpoint, flags, ct)` on the multiplexer (an extension, as `GetDatabaseContext` is), and
  `LeaseConnectionAsync(key, flags, ct)` on a keyspace context, which routes as the context does, keeps its database,
  and is refused by batches and transactions - this is the one the `Blocking*` methods use;
- `RespConnectionLease` (not `Lease`: `Lease<T>` is already the public memory lease), `IAsyncDisposable`, with
  `Database` (the keyspace context it was leased for), `GetDatabaseContext(int db)`, `Server`, `EndPoint`, and
  `WaitAsync` / `WaitAofAsync`;
- **no routing** on the lease: the endpoint is chosen once, and `MOVED`/`ASK` surface as errors, because silently
  following one would break the one promise a lease makes (this socket, this server);
- concurrency on one lease is allowed and pipelined, but a blocking command holds the line for everything sent after
  it on that lease - the caller's own socket and the caller's own choice.

Everything else - handshake, pool, cap, cancellation, timeouts, failover and dispose - is shared with the blocking
methods: they are the same lease, held for one command.

## As built

The first cut differs from the sketch below in three places, all simplifications:

- **No new executor.** A lease is a `RespEndpointExecutor` in a leased mode (`Leased = true`): it adopts one connection
  and never redials it, sends no keep-alive, and raises no `ConnectionFailed`, reconfigure or loading events. Its
  database views, `SELECT` pairing, command-map and admin gates and profiling are the endpoint executor's own.
- **No executor capability.** Leasing goes through the public `LeaseConnectionAsync`, which routes with the context's
  executor (`ResolveFor`, then `IdentifyEndpointAsync`) and refuses executors that accumulate (batches, transactions).
- **No command deadlines, and a weak-reference leak sweep** on the heartbeat, as described above.

Not in the first cut: following a `MOVED`/`ASK` once (it surfaces as the error), the per-endpoint counts in
`GetCounters()` and the status text. The maintenance handoff, demotion and Active-Active passes are the handoff
generation, below.

- **Re-authentication reaches leases.** Each pool has a credential generation, and each leased connection records the
  generation it last authenticated at (stamped at dial with the generation read *before* dialling, so a refresh during
  the dial leaves it stale). A refresh bumps the generation, takes the pooled connections out of the pool, `AUTH`s them
  (awaited, counted, put back only if accepted), and pipelines `AUTH` on every connection in use - counted as issued, not
  awaited, because one may be blocked: Redis runs nothing from a blocked client until its block ends, so the `AUTH`
  lands straight after the pop and before the caller's next command. Waking the block (`CLIENT UNBLOCK`) to re-auth
  sooner would hand the caller a timeout they never asked for, so it is not done. A connection whose stamp is behind
  the pool's when its lease is disposed is closed, never pooled. The same pass runs for an `AUTH` sent through
  `IServer.Execute` (how the Azure extension refreshes an Entra token), re-sending the caller's own arguments.
- **Handoffs and demotions retire leases.** Each pool also has a handoff generation, and each leased connection
  records the one it was dialled at (read before dialling, so a dial that overlaps a handoff is treated as reaching the
  old server). A `MOVING` moves it on as the hold begins and again at the recycle, because a lease dialled during the
  drain may still have reached the old server; a demotion moves it on at the recycle. Each step closes the pooled
  connections; one in use is closed when its lease is released, not pooled. A lease never asks for maintenance
  notifications itself, and drops any push it is sent.
- **Multi-group connections lease from the active member.** A group has no multiplexer of its own, so executors
  report a `LeasingMultiplexer`: the owner, or for the group executor the active member, read when asked. A keyed
  lease uses the multiplexer of the server its key routed to, so it cannot land on a member the group has just left.
  When `SetActive` moves the group on, the old member's pools are retired as for a handoff.

## Implementation sketch

The plan as written before the implementation, kept for the reasoning; [As built](#as-built) supersedes it where they
differ (there is no `RespLeaseExecutor`, and no executor capability). The pieces mostly exist:

1. **Dial and handshake.** `RespTransportFactory.ConnectAsync` is reusable as is. `ConnectCoreAsync` is not - it is
   private and wires the connection into topology, pushes, maintenance and subscriptions - so split out a lease profile:
   transport, `RespClientConnection` with a declining redirect router, `RespHandshake.PerformAsync(topology: null,
   clientCache: null, server: null)` (AUTH, HELLO, name/info, `CLIENT ID`, `SELECT`), and none of the publishing that
   follows. The handshake already runs over a `RespDatabaseContext` around a `RespConnectionExecutor`, which is the proof
   that a context over one raw connection works.
2. **The capability on the executors.** `RespExecutorBase` gains an internal `LeaseConnectionAsync(key, flags, ct)`:
   the multiplexer executor routes it, the endpoint executor serves it from its pool, the database view adds its
   database, the retry and group executors pass it through, and the batch and transaction executors refuse it.
3. **`RespLeaseExecutor : RespExecutorBase`**, next to `RespConnectionExecutor`: one connection, cancellable, with
   `SELECT` tracking, the admin gate that today lives only in `RespEndpointExecutor`, per-command deadlines, and the
   `CLIENT UNBLOCK` path on cancellation.
4. **The registry, pool and cap** in `RespConnectionManager`: dispose, `RecycleConnections`, the Active-Active token,
   reauth and the heartbeat (idle pings, closing abandoned connections) each gain a lease pass; the
   `MaxLeasedConnections` count, its waiters (roughly in arrival order, which `SemaphoreSlim` does in practice but does not promise), the leak finalizer, the counters and the failure message.
5. **The surface**: `RespConnectionLease` and the two `LeaseConnectionAsync` entry points, `WaitAsync`/`WaitAofAsync`,
   the `Blocking*` methods and their `RedisCommand` entries (only `BLPOP`, `BRPOP`, `BRPOPLPUSH` exist today; `WAIT` and
   `WAITAOF` are new) via the `implement-resp-command` skill, the `CommandCoverage` ledger rows moving from `policy` to covered,
   `docs/exp/SER104.md`, and public-API tracking.
6. **Tests.** The in-process server has no blocking commands, so the blocking behaviour is integration-tested against the
   docker topology: block and wake, timeout, cancellation with `CLIENT UNBLOCK` (connection reused afterwards) and
   without it (connection discarded), `MOVED` followed once, batch and transaction refusal, dispose and handoff
   faulting a command in flight, the cap (acquire timeout and its message, `0` disabled, a dial failure releasing its
   slot, a leaked lease releasing its slot without its connection returning to the pool). Lifecycle and pooling are unit-testable over the in-process server with
   ordinary commands.

Nothing in it touches the shared path.

## 4.0 or 4.1?

4.0, experimental. The feature is purely additive and does not change a byte on the shared path, so the risk to an RC
is a new code path nobody has to call. Being experimental removes the usual reason to wait - getting the shape right
first - because the shape may still change after GA. And the cost of waiting is concrete: NRedisStack's 4.0 port either
leaves its blocking commands on the old surface or puts them somewhere they do not belong. If it is not ready and tested
by the GA cut, it slips to 4.1 at no cost, for the same reason.

## Open questions

- **Re-authentication of a block that outlives the token.** Settled for everything else (see As built); what remains is
  a block longer than the time between the refresh and the token's expiry, which only the server can end. Whether Azure
  Managed Redis closes such a connection, or lets the blocked command finish, decides whether this needs more.
- **Does `CLIENT UNBLOCK` exist everywhere we care about?** Redis 5+ has it; Valkey inherits it; Garnet and the proxies
  (Envoy, twemproxy - where blocking commands are disabled anyway) need checking. The discard fallback covers the rest,
  so this decides only how often a cancelled call costs a reconnect.
- **A process-wide ceiling as well?** The cap is per endpoint (above), so a large cluster multiplies it. A second,
  multiplexer-wide limit would bound the total, at the cost of a second number to explain; leave it until someone needs
  it.
- **Cluster: one connection per shard per waiting call.** `BLMPOP` over keys in one slot is one connection; a caller
  watching queues on several shards needs several calls, each with its own connection. Honest, but worth an example.
- **The names**: `BlockingLeftPopAsync` and friends (settled: keep the prefix); `LeaseConnectionAsync` /
  `RespConnectionLease`.
- ~~**The lease's contexts and `Blocking()`.**~~ Settled: allowed, as on any context. Sync-over-async on a lease works
  and holds the calling thread for the whole wait, which the docs say.
