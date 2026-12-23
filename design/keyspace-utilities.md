# Keyspace utilities on the database: count, flush and scan (draft)

Status: agreed; implemented in the same PR. The open questions at the end are resolved.

## Goal

`DBSIZE`, `FLUSHDB` and `SCAN` are, to most callers, questions about *a database*: "how many keys are
in it", "empty it", "list its keys". Today they are only reachable from a server (`server.Keyspace`,
`IServer.DatabaseSize` / `FlushDatabase` / `Keys`), because on the wire each one is answered by a single
node. On a standalone server that is the whole database; in a cluster it is one shard's share of it, and
the caller has to find every primary, ask each, and add up the answers themselves.

This adds them to the database's `Keys` group, where people look for them:

```csharp
var db = muxer.GetDatabase();
long count = await db.Keys.CountAsync();
await db.Keys.FlushAsync(); // or FlushAsync(lazy: true) for FLUSHDB ASYNC
await foreach (var key in db.Keys.ScanAsync(pattern: "user:*"))
{
    // ...
}
```

In a cluster each call goes to one node per shard and combines the answers. The server-scoped
`server.Keyspace` methods stay exactly as they are, for the "this one node" question.

## Decisions, and why

1. **On `Keys`, not a new group.** The `Keys` group already carries `RANDOMKEY`, the other
   whole-database read, and its remarks already say `DBSIZE` "lands in that context when it exists".
   `Keyspace` stays the server group's name (see its remarks for why it could not be `Keys`). None of the
   names collide: `Keys` has no `CountAsync`, `FlushAsync` or `ScanAsync`.
2. **No database parameter.** The context already carries one (`GetDatabase(n)`), which is the whole
   point of moving these off the server, where the database is a required argument because a server
   context has none.
3. **Not atomic in a cluster, and the IntelliSense says so.** Each shard answers separately, at slightly
   different moments, over different connections. A count is a sum of per-shard counts, not a snapshot;
   a flush empties the shards one by one; a scan concatenates per-shard scans. Standalone and sentinel
   deployments are a single shard, so there each call is one command as today.
4. **Refused in batches and transactions.** A fan-out cannot be queued as one command:
   - in a transaction it would have to be one `MULTI` across several nodes, which cannot exist;
   - in a batch it would either leave the batch (sent now, not when the batch runs) or have to become a
     batch-level fan-out with its own ordering rules.

   Both are refused with `NotSupportedException` before anything is queued, on standalone too, so that
   code does not work in development and fail against a cluster. Detected with the executor's existing
   `Accumulates` capability, the same test `WithServerFor` uses.
5. **One node per shard, chosen by the routing flags.** Replicas hold the same keys as their primary, so
   asking every node would double-count (measured on the Valkey cluster below: each replica's `DBSIZE`
   equals its primary's). Per shard, the node is chosen exactly as a keyed command in that shard would
   be: `PreferReplica`, `DemandReplica`, `PreferPrimary`/`DemandPrimary` and `PreferAny` all apply to
   `CountAsync` and `ScanAsync`. `FlushAsync` is a write, so it goes to each primary; `DemandReplica` on
   it is refused, as for any primary-only command.
6. **All or nothing on failure, as far as that is possible.**
   - `CountAsync`: if any shard fails, the call fails. A partial sum presented as the total is the worst
     outcome here, because nothing about it looks wrong.
   - `FlushAsync`: every shard is sent its `FLUSHDB` together, and every part is awaited; if any fails,
     the call fails with the first error. The shards that succeeded are already empty, and the
     exception cannot undo that; the remarks say so.
   - `ScanAsync`: a failure on any shard ends the enumeration with that exception. Keys already yielded
     stay yielded.

   This is the model `MGET`'s cross-slot split already uses (`RespSlotSplit.GatherAsync`): every part
   awaited, first error wins.
7. **Every slot must have an owner.** If the slot map has a gap (a failed shard, or a cluster in a fail
   state), the call fails rather than answering for the shards it can see. Same reasoning as 6.
8. **The key prefix.**
   - `ScanAsync` applies it: the `MATCH` pattern becomes *the escaped prefix* followed by the caller's
     pattern (or `*` when none is given), and each key is yielded with the prefix removed. Escaping
     puts a `\` before each of `\ * ? [ ]` in the prefix, byte by byte; only the caller's pattern keeps
     its glob meaning. Without it, a prefix of `tenant[1]:` is a character class that matches
     `tenant1:...`, another tenant's keys, and a prefix ending in `\` escapes the caller's first
     character. Both were confirmed against Redis 8.12 (`SCAN 0 MATCH`), and Valkey uses the same matcher.
     A returned key that does not start with the prefix is a bug, so it throws rather than being
     skipped.
   - `CountAsync` and `FlushAsync` refuse under a prefix with `NotSupportedException`, as `RANDOMKEY`
     already does. `DBSIZE` and `FLUSHDB` act on the whole database, so a prefixed context cannot limit
     them to its own keys. Counting or deleting by scanning instead would be a different operation
     (slower, not atomic even on one node, and for delete, racing every writer), so it is not hidden
     behind these names.
9. **Scan: one shard after another, concatenated at the yield.** The sequence scans shard 1 to the end
   of its cursor, then shard 2, and so on, in slot order. No page method and no resume cursor: there is
   no single cursor for a scan across several nodes, so `cursor`/`pageOffset` are not offered and the
   enumerable is not an `IScanningCursor`. `pattern`, `pageSize` and `type` are offered as on the
   server method. Cancellation is honoured between pages, as for every other scan.
   - **Each shard's scan stays on the node it started on.** A `SCAN` cursor means nothing to any other
     node, so the node is resolved once per shard and the shard's pages are pinned to it (the same way
     `WithServerFor` pins). If that node goes away mid-scan, the enumeration fails rather than moving.
   - **Resharding during a scan** can make keys appear twice or not at all, because they move between
     nodes that are scanned at different times. `SCAN`'s own guarantee (every key present for the whole
     scan is returned at least once) holds per node, not across a reshard. Nothing the client can do
     makes this exact, so it is documented rather than handled: the remarks on all three methods, and
     `docs/KeysScan.md`, say so.
   - **One shard when the pattern allows it.** When the `MATCH` pattern, *prefix included*, can only
     match keys in one slot, only that slot's shard is scanned. The rule: take the pattern's literal
     start (everything before the first unescaped `*`, `?` or `[`, escapes undone); if it contains a `{`
     followed by a `}` with something between, every match has that tag's slot. A pattern with no
     wildcard at all matches one key, so its slot is fixed too. An empty `{}` does not count, and nor
     does a tag whose `}` would come after a wildcard. The common case this catches is a hash-tag key
     prefix (`{tenant1}:`), which is how keys under one prefix are kept in one slot so that multi-key
     commands work. It changes which shards are asked, never which keys are returned; and a gap
     elsewhere in the slot map no longer blocks a scan that only needs one shard.
10. **`FLUSHDB` keeps its admin gate.** It is an admin command, and the gate is enforced per endpoint
    (`RespEndpointExecutor`), so it applies to every part of the fan-out with no new code: without
    `AllowAdmin` the call fails before anything is sent.
11. **The command map and proxies need nothing new.** A renamed command is renamed on every part, and a
    disabled one fails the call. Both proxy command maps already exclude `DBSIZE`, `FLUSHDB` and `SCAN`
    (`CommandMap.Twemproxy` is an include list without them; `CommandMap.Envoyproxy` excludes them),
    which is right: a proxy would send each to one backend and answer for that backend alone.
12. **`FireAndForget`** is honoured per part: `CountAsync` returns the default (0) and `FlushAsync`
    returns at once, as any fire-and-forget command does.
13. **No `FLUSHALL`.** It is not a database command: it empties every database on the server. It stays
    on `server.Keyspace`.
14. **`bool? lazy` on `FlushAsync`.** `null` (the default) sends no argument, so the server's
    `lazyfree-lazy-user-flush` setting decides; `true` sends `ASYNC` (Redis 4.0+), `false` sends `SYNC`
    (Redis 6.2+). A nullable bool covers the three states without a new enum, and is named after Redis's
    lazyfree because `async` would read as being about the `Task`. The servers' defaults differ, which
    is why "leave it to the server" stays the default rather than either mode:

    | Server | `lazyfree-lazy-user-flush` default | Plain `FLUSHDB` runs as |
    |---|---|---|
    | Redis 8.12 | `no` | `SYNC` |
    | Valkey 7.2 | `no` | `SYNC` |
    | Valkey 8.0, 8.1, 9.0 | `yes` | `ASYNC` |

    The same parameter is added to the server group's `FlushAsync` and `FlushAllAsync` (still
    unshipped; a binary change against the release candidates, which is accepted). An older server
    rejects the argument with its own error; the client does not check versions.
15. **Group methods only.** No new `IDatabase`/`IDatabaseAsync` members; sync callers use `Blocking()`.

## Several replicas, and nodes with no slots

- **Several replicas in one shard.** Shards are grouped by primary, so a shard is asked once however many
  replicas it has; the flags choose one of them, as for any keyed command.
- **Nodes that serve no slots** (a node being added, or drained for maintenance) are not shards: the
  list comes from the slot map, so they are never asked. They hold no keys of their own. The exception
  is a slot mid-migration, whose already-moved keys sit on the importing node; that is the reshard
  caveat above, and documented rather than handled.

Checked on the Valkey cluster below, extended with a second replica on one shard and an empty primary:
every count (primary, `DemandReplica`, `PreferReplica`) was exact; that shard's replica reads alternated
between its two replicas (6 `DBSIZE` calls each of 12); and the slotless primary received no `DBSIZE`,
`SCAN` or `FLUSHDB` at all (`INFO commandstats`).

## Databases other than 0 in a cluster

An earlier note on this work said a cluster only has database 0. That is true of Redis, but not of
Valkey: from Valkey 9.0, `cluster-databases` (default 1) enables more. The core already knows this
(`ServerEndPoint.SupportsDatabases` is true for a Valkey cluster, and the memo is cleared when the
product variant is learned), so nothing here assumes database 0, and the fan-out sends to each shard's
executor *for the context's database*.

Checked against a six-node Valkey 9.0.8 cluster (three primaries, three replicas,
`cluster-databases 16`), with `GetDatabase(3)`:

- `SET`/`GET` on keys in all three shards: correct, and in database 3 (`DBSIZE(3)` per primary 4/2/1,
  `DBSIZE(0)` zero everywhere);
- `PreferReplica` and `DemandReplica` reads: correct (the replica connection selects database 3);
- a transaction, a batch, and a cross-slot `MGET`: correct;
- `IServer.DatabaseCount`: 16.

Against the Redis 8.10 cluster, the same `GetDatabase(3)` fails with "Multiple databases are not
supported on this server; cannot switch to database: 3", as before.

The only other "database 0 only" statement found (`docs/Configuration.md`) is about twemproxy, and is
correct. So the sense-check finds nothing to change outside this work.

## Shape of the change

### Public API (all additions, `PublicAPI.Unshipped.txt`)

```csharp
public static partial class Keys
{
    public static ValueTask<long> CountAsync(this RedisKeys keys, CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default);
    public static ValueTask FlushAsync(this RedisKeys keys, CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default);
    public static IAsyncEnumerable<RedisKey> ScanAsync(this RedisKeys keys, RedisValue pattern = default, int? pageSize = null, string? type = null, CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default);
}
```

### Internals

- **Finding the shards** (`RespShards.Resolve`). No new executor capability was needed: a database
  context already carries the topology and its executor already resolves a slot.
  - `RespTopology.ShardSlots()` walks the slot map once (`SlotOwners` instances are shared per range,
    so consecutive repeats are skipped), groups by primary, and returns the first slot of each; null if
    any slot has no owner (decision 7).
  - Each slot is resolved with the context's existing `ResolveForSlot(slot, command, flags)`, which
    applies the routing flags and lands on that endpoint's executor; the database is put back as
    `WithServerFor` does, and the shard's context is pinned to it with `WithExecutor`.
  - A topology known not to be a cluster (or no topology) is one shard: the command is sent as usual.
    A cluster whose slot map is not yet known must not fall through to a single node, which would answer
    for one shard and look complete; that case throws.
- **Count and flush** send one request per shard, then gather with `RespSlotSplit.GatherAsync`, so a
  failure on any part fails the call after every part has been observed.
- **Scan** is an async iterator over the shards, driving each shard's cursor to zero on its pinned
  context, with the prefix applied to the pattern and stripped from each key.
- **Prefix escaping and slot pinning** are small internal helpers (`RespShards.PrefixPattern`,
  `RespShards.SlotOfPattern`), unit-tested directly.

### Docs

- `docs/KeysScan.md`: say that `db.Keys` now offers count, flush and scan for the whole database, and
  when to use those versus `server.Keyspace` (one node).
- `Keys.cs` remarks: drop "`DBSIZE` is not here".

## Tests

- **Round-trip (no server):** the frames sent for each method, standalone; the prefix applied to
  `MATCH` with each of `\ * ? [ ]` and a trailing `\`; keys stripped of the prefix; refusal under a
  prefix for count and flush; refusal in a batch and in a transaction with nothing sent; the command
  map renaming and disabling.
- **Cluster (docker topology, 7000–7005):** count equals the sum of per-primary `DBSIZE`; scan returns
  every key once across all shards; flush empties every shard; `PreferReplica`/`DemandReplica` counts
  land on replicas; `DemandReplica` flush refused; `AllowAdmin` off refuses flush.
- **Standalone:** each method is one command, as today.
- **Valkey cluster, database 3, with a two-replica shard and a slotless primary:** checked by hand (see
  above). Not in CI's topology today, so there is no committed test for it.

## Out of scope, noted separately

`SORT ... BY/GET` prepends the key prefix to its patterns (`Keys.Sort.cs`, `PrefixPattern`). `SORT`
patterns have no escape syntax, and the server substitutes the first `*`, so a prefix containing `*`
breaks `BY`/`GET` and can read keys outside the prefix. The fix is to refuse those patterns when the
prefix contains `*`; it belongs in its own change.

## Resolved questions

1. **Scan order:** sequential, shards in slot order.
2. **Scanning one shard when the pattern pins a slot:** done in this change, generalised to the key
   prefix (decision 9).
3. **`ASYNC`/`SYNC` for flush:** `bool? lazy` (decision 14).
