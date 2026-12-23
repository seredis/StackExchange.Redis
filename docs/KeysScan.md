Where are `KEYS`, `SCAN`, `FLUSHDB` etc?
===

Some very common recurring questions are:

> There doesn't seem to be a `Keys(...)` or `Scan(...)` method? How can I query which keys exist in the database?

or

> There doesn't seem to be a `Flush(...)` method? How can I remove all the keys in the database?

The key word here, oddly enough, is the last one: database. Because StackExchange.Redis aims to target scenarios such as cluster, it is important to know which commands target the *database* (the logical database that could be distributed over multiple nodes), and which commands target the *server*. The following commands all target a single server:

- `KEYS` / `SCAN`
- `FLUSHDB` / `FLUSHALL`
- `RANDOMKEY`
- `CLIENT`
- `CLUSTER`
- `CONFIG` / `INFO` / `TIME`
- `REPLICAOF`
- `SAVE` / `BGSAVE` / `LASTSAVE`
- `SCRIPT` (not to be confused with `EVAL` / `EVALSHA`)
- `SHUTDOWN`
- `SLOWLOG`
- `PUBSUB` (not to be confused with `PUBLISH` / `SUBSCRIBE` / etc)
- some `DEBUG` operations

(I've probably missed at least one) Most of these will seem pretty obvious, but the first 3 rows are not so obvious:

- `KEYS` / `SCAN` only list keys that are on the current server; not the wider logical database
- `FLUSHDB` / `FLUSHALL` only remove keys that are on the current server; not the wider logical database
- `RANDOMKEY` only selects a key that is on the current server; not the wider logical database

Actually, StackExchange.Redis spoofs the `RANDOMKEY` one on the `IDatabase` API by simply selecting a target server at random, but this is not possible for the others.

The whole database: `db.Keys`
---

From 4.0, the database's `Keys` group can count, empty and list the whole logical database, so for the common case you do not need to find the servers yourself:

```csharp
var db = conn.GetDatabase();

long count = await db.Keys.CountAsync();                  // DBSIZE
await foreach (var key in db.Keys.ScanAsync("*foo*"))     // SCAN, driving the cursor for you
{
    Console.WriteLine(key);
}
await db.Keys.FlushAsync();                               // FLUSHDB; needs AllowAdmin
```

On a single server (or a sentinel-managed primary and its replicas) each of these is one command. In a cluster, each is sent to **one node per shard** and the answers are combined: the counts are added up, the scans are run one shard after another, and the flush is sent to every primary. Which node of a shard is asked follows the usual flags, so `CommandFlags.PreferReplica` counts and scans from replicas; a flush always goes to the primaries. Nodes that serve no slots (for example, a node being added or drained for maintenance) are not asked, as they hold no keys.

Things to know:

- **In a cluster this is not one atomic operation.** Each shard answers separately, so a count is not a snapshot, and a key that moves between shards during the call (resharding, or a slot migrating between nodes) may be counted or listed twice, or not at all, and may survive a flush on the node receiving it. If any shard cannot be reached, the call fails rather than giving a partial answer - except that a flush cannot un-empty the shards that already succeeded.
- **Not in a batch or transaction.** These are several commands to several nodes, which neither can hold, so they are refused there (on every deployment, so code does not work in development and then fail against a cluster).
- **With a key prefix** (`WithKeyPrefix`), `ScanAsync` lists only the keys under the prefix, and returns them without it; any glob characters in the prefix are matched literally. If the prefix (or the pattern) starts with a whole hash tag, such as `{tenant1}:`, every matching key is in one slot, so only that shard is scanned. `CountAsync` and `FlushAsync` are refused under a prefix, because `DBSIZE` and `FLUSHDB` act on the whole database, not just the prefixed keys.
- **No page-at-a-time form or resume cursor.** A scan cursor belongs to one node, so a cross-shard scan cannot be resumed. To page through one server with a cursor you can keep, use `server.Keyspace.ScanPageAsync` below.
- `FlushAsync(lazy: true)` sends `FLUSHDB ASYNC` (free the memory in the background), `lazy: false` sends `FLUSHDB SYNC`; by default neither is sent, and the server's `lazyfree-lazy-user-flush` setting decides (Redis defaults to `SYNC`, Valkey from 8.0 to `ASYNC`).

To work with one particular server instead - a single node's keys, `FLUSHALL`, or a scan you can resume - start from the server, as below.

So how do I use them on one server?
---

Start from a server, not a database.

```csharp
// get the target server
var server = conn.GetServer(someServer);

// show all keys in database 0 that include "foo" in their name
foreach(var key in server.Keys(pattern: "*foo*")) {
    Console.WriteLine(key);
}

// completely wipe ALL keys from database 0
server.FlushDatabase();
```

Note that unlike the `IDatabase` API (where the target database has already been selected in the `GetDatabase()` call), these methods take an optional parameter for the database, or it defaults to `0`.

From 4.0 the server-scoped keyspace commands also have a command group, `server.Keyspace`, in the same async-only style as the database groups - so the wipe above can be written `await server.Keyspace.FlushAsync(0)` (there, the database is required rather than defaulted). The group can list keys too, as `server.Keyspace.ScanAsync(0, pattern: "*foo*")`, or a page at a time:

```csharp
// one page at a time, resumable: keep the cursor, and come back to the same server with it later
long cursor = 0;
do
{
    using var page = await server.Keyspace.ScanPageAsync(0, cursor, pattern: "user:*", pageSize: 1000);
    foreach (var key in page.Items.Span)
    {
        Process(key);
    }
    cursor = page.Cursor; // zero when the scan is complete; an empty page does not mean that
}
while (cursor != 0);
```

Both take an optional `type` (`TYPE`, Redis 6.0 or later), such as `"hash"`, to list only keys of that type.

The `Keys(...)` method deserves special mention: it is unusual in that it does not have an `*Async` counterpart. The reason for this is that behind the scenes, the system will determine the most appropriate method to use (`KEYS` vs `SCAN`, based on the server version), and if possible will use the `SCAN` approach to hand you back an `IEnumerable<RedisKey>` that does all the paging internally - so you never need to see the implementation details of the cursor operations. If `SCAN` is not available, it will use `KEYS`, which can cause blockages at the server. Either way, both `SCAN` and `KEYS` will need to sweep the entire keyspace, so should be avoided on production servers - or at least, targeted at replicas.

So I need to remember which server I connected to? That sucks!
---

No, not quite. You can use `conn.GetEndPoints()` to list the endpoints (either all known, or the ones specified in the original configuration - these are not necessarily the same thing), and iterate with `GetServer()` to find the server you want (for example, selecting a replica).
