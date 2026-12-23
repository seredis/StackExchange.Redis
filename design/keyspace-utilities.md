# Keyspace utilities on the database: count, flush and scan (draft)

Status: draft spec, for discussion. Implementation follows in the same PR once the design is agreed.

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
await db.Keys.FlushAsync();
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
     scan is returned at least once) holds per node, not across a reshard. The remarks say so.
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
14. **No `ASYNC`/`SYNC` option on `FlushAsync`, for now.** The server method has none either, and adding
    one means a new public enum. Without it the server's `lazyfree-lazy-user-flush` setting decides.
    If wanted, it should be added to both methods together, as an optional parameter while unshipped.
15. **Group methods only.** No new `IDatabase`/`IDatabaseAsync` members; sync callers use `Blocking()`.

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

- **Finding the shards.** A new internal executor capability, roughly
  `RespExecutorBase[]? ResolveShards(RedisCommand command, CommandFlags flags)`:
  - the base returns `null`, meaning "one shard: send as usual";
  - `RespMultiplexerExecutor` returns `null` when the topology does not route by slot, and otherwise
    walks the slot map once (`SlotOwners` instances are shared per range, so consecutive repeats are
    skipped), groups by primary, takes the first slot of each group, and resolves it with the existing
    `_forSlot(slot, command, flags)`, which applies the routing flags and the database;
  - the retry, database and group executors forward it, as they do `ResolveForSlot`;
  - an unowned slot throws (decision 7).

  A cluster whose slot map is not yet known (`State` is `Yes` but no map) must not fall through to a
  single node, which would answer for one shard and look complete; that case throws too.
- **Count and flush** send one request per shard through `context.WithExecutor(shard)` (database put
  back as in `WithServerFor`), then gather with `RespSlotSplit.GatherAsync`.
- **Scan** is a small async iterator over the shards, each one a `RespScanEnumerable<RedisKey>` pinned
  to that shard, with the prefix applied to the pattern and stripped from each key.
- **Prefix escaping** is a small internal helper (`\ * ? [ ]`, byte-wise), unit-tested directly.

### Docs

- `docs/KeysScan.md`: say that `db.Keys` now offers count, flush and scan for the whole database, and
  when to use those versus `server.Keyspace` (one node).
- `docs/CommandCoverage.md`: note the database-scoped forms.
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
- **Valkey cluster, database 3:** run where a Valkey 9 cluster with `cluster-databases` is configured;
  skipped otherwise. Not in CI's topology today.

## Out of scope, noted separately

`SORT ... BY/GET` prepends the key prefix to its patterns (`Keys.Sort.cs`, `PrefixPattern`). `SORT`
patterns have no escape syntax, and the server substitutes the first `*`, so a prefix containing `*`
breaks `BY`/`GET` and can read keys outside the prefix. The fix is to refuse those patterns when the
prefix contains `*`; it belongs in its own change.

## Open questions

1. **Scan order.** Shards in slot order, sequentially, as asked. An alternative is to scan shards
   concurrently and interleave pages; it is faster on large clusters, but the order of keys becomes
   arbitrary and the work harder to reason about. Proposed: sequential.
2. **A single-slot shortcut for scan.** When the pattern pins a hash tag before any glob character
   (`{user:1}:*`), every match is in one slot, so only one shard needs scanning. Proposed: not in this change; easy to add later.
3. **`ASYNC`/`SYNC` for flush** (decision 14).
