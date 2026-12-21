# Leased connections: a home for blocking commands

Status: **proposal**, nothing implemented. Target: 4.0, with the whole feature behind one experimental ID (`SER104`), so
that its shape can still move after GA.

## The problem

Blocking commands - `BLPOP`, `BRPOP`, `BLMOVE`, `BLMPOP`, `BZPOPMIN`/`BZPOPMAX`, `BZMPOP`, `XREAD`/`XREADGROUP` with
`BLOCK`, `WAIT`, `WAITAOF` - park the *connection* on the server until they are satisfied or time out. On a multiplexed
connection that is fatal: every command behind the blocked one waits too, the heartbeat times the blocker out at
`AsyncTimeout` while the server is still holding it, and the dead-socket rule can then drop the connection for everyone.
So the library has always refused them as policy (`docs/CommandCoverage.md`, `docs/PipelinesMultiplexers.md`), and the
only escape has been a raw `Execute("BLPOP", ...)` that hurts exactly as described.

That policy was right for a shared connection, and it is not going away. What is missing is a connection that is *not*
shared: one caller, one socket, for as long as the caller wants it. Extension libraries hit this first - NRedisStack's
blocking commands have nowhere honest to go on the 4.0 surface - and 4.0 is the release where adding a new root to the
surface costs least.

## Shape

```csharp
await using var lease = await muxer.LeaseConnectionAsync(key, CommandFlags.None, cancellationToken);

var db = lease.GetDatabaseContext(12);           // RespLeasedDatabaseContext: every keyspace group, plus...
var item = await db.ListsBlocking.LeftPopAsync(["q:1", "q:2"], TimeSpan.FromSeconds(30), cancellationToken);
await db.Strings.SetAsync("last", item.Value);  // ordinary groups work as usual, on the same socket

var info = await lease.Server.Diagnostics.InfoAsync();   // RespLeasedServerContext: the server groups
```

- **`LeaseConnectionAsync(in RedisKey key, CommandFlags flags = None, CancellationToken ct = default)`** chooses the
  endpoint the way routing would for that key and flags (primary unless the flags prefer a replica), once, at lease time.
  Overloads: `LeaseConnectionAsync(EndPoint endpoint, ...)` for an explicit server, and a keyless form that takes "any
  primary". An extension on `IConnectionMultiplexer`, as `GetDatabaseContext` is, since the interface cannot grow
  members across our TFMs.
- **Asynchronous acquisition**, unlike the `LeaseConnectionFor` sketch: acquiring may have to dial and handshake, which
  is a network round trip or several. From an idle pool it completes synchronously, so the `ValueTask` costs nothing
  in the common case.
- **`RespConnectionLease`** (not `Lease`: `Lease<T>` is already the public memory lease) is `IAsyncDisposable` and
  `IDisposable`; disposing returns the connection to the pool or closes it (below). It exposes `EndPoint`, the server's
  `ClientId` (from the handshake's `CLIENT ID`, which cancellation uses), `GetDatabaseContext(int db = -1)` and `Server`.
- **Two new context types**, `RespLeasedDatabaseContext : IRespKeyspaceTarget` and `RespLeasedServerContext :
  IRespServerTarget`. The groups are declared as generic extensions over those interfaces
  (`extension<TTarget>(TTarget target) where TTarget : IRespKeyspaceTarget`), so **every existing group works on a lease
  with no change**, and the blocking groups are declared for the leased types only - they cannot appear on an ordinary
  context, which is the whole safety story. The struct wrappers stay as they are; nothing appears alongside `.Lists`.
- **The blocking groups**: `ListsBlocking` (`BLPOP`, `BRPOP`, `BLMOVE`, `BLMPOP`, `BRPOPLPUSH`), `SortedSetsBlocking`
  (`BZPOPMIN`, `BZPOPMAX`, `BZMPOP`), `StreamsBlocking` (`XREAD BLOCK`, `XREADGROUP BLOCK`), and `WAIT`/`WAITAOF` on a
  `Replication` group of the leased context. Async only.
- **Extension libraries** declare their own `extension(RespLeasedDatabaseContext ...)` groups the same way, which is
  where NRedisStack's blocking commands land.

### Naming: "Blocking" is taken

`RespContext.Blocking()` (and the same on both context structs) shipped in rc1, and means *sync-over-async*: a context
whose sends block the calling thread. `ctx.Blocking().ListsBlocking.LeftPop(...)` reads as nonsense, and a reader cannot
tell which "blocking" is which. Options, in my order of preference:

1. **`ListsBlocking`** as sketched - the suffix keeps it next to `Lists` in completion lists, and "blocking command" is
   Redis's own term - and accept the clash, documenting that the leased contexts do not support `Blocking()` at all
   (they are async only; see below), so the two never meet in one expression.
2. A different word for the server side: `ListsWaiting`, `ListsAwaiting`. Avoids the clash, at the price of not being
   the term anyone will search for.
3. Rename `Blocking()` before GA (it is still unshipped API). The cleanest end state, but churn on an rc1 surface for a
   feature that is experimental.

## The rules, one by one

**Asynchronous, without jamming the multiplexer.** A lease is its own socket, dialled with the multiplexer's
configuration (`RespTransportFactory.ConnectAsync`: tunnel, proxy, TLS) and its own handshake, so nothing it does can
hold up a shared connection. The leased contexts are async only: `Blocking()` on one throws `NotSupportedException`.
Holding a thread for a 30 second `BLPOP` is exactly the starvation this library spends a whole page warning about.

**No pub/sub, at all.** No `SUBSCRIBE` surface exists on the leased types, the handshake never subscribes (the RESP3
shared-subscription step in `ConnectCoreAsync` is the one to skip), and no push handler is attached; a push frame on a
lease is a protocol fault and closes it. `PUBLISH` still works, because the `PubSub` group's commands (`PUBLISH`,
`PUBSUB CHANNELS/NUMSUB/NUMPAT`) are ordinary request/reply.

**No routing.** The endpoint is chosen once. The lease's connection is built with a redirect router that declines, so a
`MOVED` or `ASK` surfaces as the `RedisServerException` it is - asking a lease about somebody else's slot is a caller
error, and silently following it to a different server would break the one promise a lease makes (this socket, this
server). No cross-slot checks either: a node owns many slots, and the server is the authority.

**Client-side caching: no.** Tracking invalidations arrive as pushes on the tracked connection itself, so a lease would
have to enrol on dial, consume pushes, and be reset between holders - pub/sub-adjacent machinery for no benefit. Leased
contexts are built `WithoutCache()` and handshake with no tracking. This is still *coherent*: the multiplexer's cache is
invalidated by the server whoever writes, so a write through a lease invalidates the shared cache like any other write,
and reads through a lease simply go to the server.

**Failover and dispose interrupt.** The connection manager keeps a registry of leases (idle and held), and every place
that tears down registered connections learns to include them:

| Event | Idle pooled connection | Held lease |
| --- | --- | --- |
| multiplexer `Dispose`/`Close` | closed | closed; in-flight commands fault `RedisConnectionException(ConnectionDisposed)`; later calls throw `ObjectDisposedException` |
| maintenance `MOVING` handoff (`RecycleConnections`) | closed | closed after the drain cap; faults `RedisConnectionException(MaintenanceHandoff)` - the caller re-leases, and lands on the new endpoint |
| Active-Active switch (`MultiGroupMultiplexer.SetActive`) | closed | closed; faults `RedisConnectionException` - a lease is pinned to a member, and the member is no longer the one in use |
| re-authentication (token refresh) | closed (re-dialled on demand) | see open questions |

A lease does not survive any of these; it is a socket, not a session. Reconnecting under the caller would re-run a
blocking command whose first run may already have popped an item.

**Cancellation does not have to doom the connection.** A token that fires while a blocking command is in flight is
answered at once (`OperationCanceledException`, as everywhere else), and the lease then sends
`CLIENT UNBLOCK <client-id> TIMEOUT` **from the multiplexer's ordinary connection** to that server. The server ends the
blocked command as if it had timed out (a null reply), the lease's pending slot absorbs it, and the connection is clean
again. Only if that fails - an older server, a server that does not implement it, a timeout on the unblock - is the
connection marked poisoned and closed on return rather than pooled. An item that a racing `BLPOP` did pop before the
unblock landed is lost to the caller who cancelled, which is the same contract cancellation already has
("one already written still runs on the server, and its reply is discarded").

**Timeouts are per command.** A lease is not swept by the multiplexer's heartbeat (it is not in `_endpoints`), and
`RespConnectionExecutor` waits for ever, so the lease executor sets a deadline per operation: `AsyncTimeout` for an
ordinary command, and the command's own timeout plus `AsyncTimeout` for a blocking one. A blocking command with no
timeout (`0`, block for ever) has no client deadline: the caller's token is the only way out, which is what they asked
for. A command that hits its deadline poisons the lease, because the server may still be blocked.

**A pool, small and boring.** Dialling plus handshake is several round trips; a worker that leases per message would
pay it every time. So: an idle pool per endpoint, filled on demand (no pre-dial), returned to on dispose when the
connection is clean - no command in flight, not poisoned, its database put back lazily by the next holder's first
command (the lease executor tracks its current database and emits `SELECT` only when a context asks for a different
one, as `RespDatabaseExecutor` does; `RESET` is not an option, since it also drops authentication). Idle connections
are pinged by the heartbeat and closed after an idle timeout; held ones are not touched - while it is leased, the
caller owns it. A cap on leases per endpoint protects the server from a leak turning into thousands of sockets; at the
cap, `LeaseConnectionAsync` waits (honouring its token) rather than failing. Defaults hard-coded while experimental;
configuration only once usage says what needs configuring.

**Concurrency on one lease.** Allowed, and pipelined, because the connection supports it anyway - but a blocking command
holds the line for everything sent after it on that lease. That is the caller's own socket and the caller's own choice;
the docs say so plainly.

## Implementation sketch

The pieces mostly exist:

1. **Dial and handshake.** `RespTransportFactory.ConnectAsync` is reusable as is. `ConnectCoreAsync` is not - it is
   private and wires the connection into topology, pushes, maintenance and subscriptions - so split out a lease profile:
   transport, `RespClientConnection` with a declining router, `RespHandshake.PerformAsync(topology: null,
   clientCache: null, server: null)` (AUTH, HELLO, name/info, `CLIENT ID`, `SELECT`), and none of the publishing that
   follows. The handshake already runs over a `RespDatabaseContext` around a `RespConnectionExecutor`, which is the
   proof that a context over one raw connection works.
2. **`RespLeaseExecutor : RespExecutorBase`**, next to `RespConnectionExecutor`: one connection, cancellable, plus
   `WithDatabase` (a `SELECT`-tracking view), the admin gate that today lives only in `RespEndpointExecutor`, and the
   per-command deadlines above.
3. **The registry and pool** in `RespConnectionManager`: dispose, `RecycleConnections`, the Active-Active token, reauth
   and the heartbeat (idle pings) each gain a lease pass.
4. **The surface**: the lease type, the two context types, the blocking groups and their `RedisCommand` entries (only
   `BLPOP`, `BRPOP`, `BRPOPLPUSH` exist today) via the `implement-resp-command` skill, the `CommandCoverage` ledger rows
   moving from `policy` to covered, `docs/exp/SER104.md`, and public-API tracking.
5. **Tests.** The in-process server has no blocking commands, so the blocking behaviour is integration-tested against the
   docker topology: block and wake, timeout, cancellation with `CLIENT UNBLOCK` (connection reused afterwards),
   cancellation without it (connection discarded), `MOVED` surfaced, dispose and handoff faulting a held lease, the pool
   cap. Lifecycle and pooling are unit-testable over the in-process server with ordinary commands.

Rough size: a week to a fortnight, most of it in step 3 and the tests. Nothing in it touches the shared path.

## 4.0 or 4.1?

4.0, experimental. The feature is purely additive and does not change a byte on the shared path, so the risk to an
RC is a new code path nobody has to call. Being experimental removes the usual reason to wait - getting the shape right
first - because the shape may still change after GA. And the cost of waiting is concrete: NRedisStack's 4.0 port either
leaves its blocking commands on the old surface or puts them somewhere they do not belong. If it is not ready and tested
by the GA cut, it slips to 4.1 at no cost, for the same reason.

## Open questions

- **Re-authentication.** Entra tokens expire, and some services close a connection whose token has expired. A held lease
  cannot be re-`AUTH`ed while it is blocked. Options: re-`AUTH` between commands when a refresh is due (the lease knows
  when it is idle), or treat expiry like failover and close it. Needs a look at what Azure Managed Redis actually does.
- **Does `CLIENT UNBLOCK` exist everywhere we care about?** Redis 5+ has it; Valkey inherits it; Garnet and the proxies
  (Envoy, twemproxy - where blocking commands are disabled anyway) need checking. The poisoned-connection fallback covers
  the rest, so this decides only how often a cancelled lease is reused.
- **Replica leases.** `XREAD BLOCK` on a replica is legitimate; `BLPOP` is primary-only (it writes). The lease honours the
  flags for choosing the endpoint; the commands keep their own primary-only rules and fault on a replica.
- **Cluster: one lease per shard.** A caller blocking across keys on several shards needs several leases. That is honest,
  but worth an example in the docs.
- **The name.** `LeaseConnectionAsync`/`RespConnectionLease` versus `DedicatedConnection`; and `ListsBlocking` versus the
  alternatives above.
