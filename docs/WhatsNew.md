What's new in 4.0
===

StackExchange.Redis 4.0 is the biggest change to the library since it was written. If you are on 2.x, you are skipping the whole of 3.x as well: 3.x was a short line, released over the six months before 4.0, and most of what it added carries straight into 4.0. This page covers both, and says which release each change arrived in. Since **2.13**, the last 2.x release, there has been:

- **a new IO core**, built in two halves: 3.0 rewrote how replies are read, and 4.0 finishes the job with how requests are written;
- **a new way to call commands**: the command groups, alongside the `IDatabase` API you already have;
- **client-side caching**;
- **client-side geographic failover** across several independent Redis deployments;
- **cluster changes that remove work you used to do yourself**;
- **connections that ride out server maintenance**;
- **connecting on demand**: open connections to the servers you use, not to every node of a large cluster;
- **analyzers** in the package that catch common mistakes at build time;
- **declared Lua scripts** *(experimental)*: write the script on a method, with its parameters as the script's variables, and the build implements it and checks the Lua;
- **configuration strings that can carry any value**, commas and edge spaces included, with `encode=%`;
- **a lot of new server features**, from Redis 8.2 to 8.12, and Valkey.

**Upgrading needs no code changes.** Update the package reference and rebuild. `IDatabase`, `IServer`, `ISubscriber`, `IBatch` and `ITransaction` all work as before, none of them is deprecated, and they run on the new core. The few behaviour differences worth checking are in [Upgrading to 4.0](Upgrading#what-to-check-when-you-upgrade), and in the [upgrade notes](#what-to-check-when-you-upgrade) at the end of this page.

The releases, in order
---

| Release | Date | Headline |
|---|---|---|
| 3.0 | June 2026 | The read half of the new IO core, with no API changes; RESP3 by default |
| 3.1 | July 2026 | Client-side geographic failover; retry categories; the transaction analyzers; tunnel transports |
| 3.2 | September 2026 | Cluster routing from `CLUSTER SLOTS`; `ExecuteResp`; `BITFIELD`; .NET 6 dropped from the targets |
| 3.3 | September 2026 | Server maintenance notifications ("smart client handoffs"), opt-in |
| 3.4 | October 2026 | Maintenance notifications on by default for Redis Enterprise and Azure Managed Redis; a dedicated pub/sub connection under RESP3 |
| 3.5 | December 2026 | Redis 8.12; `ReauthenticateAsync`; sentinel follows its replicas; many pub/sub fixes |
| 3.6 | December 2026 | `CommandFlags.PreferAny`; high integrity with sentinel; a fix for a connection that could stop sending |
| 4.0 | | The write half of the new IO core; command groups; client-side caching; blocking commands; declared scripts; connecting on demand; cluster quality of life |

The per-release notes are on [GitHub](https://github.com/seredis/StackExchange.Redis/releases).

The IO core, in two halves
---

Rewriting the IO core was planned as one piece of work, delivered in two releases: 3.0 did the read (reply) half, and 4.0 does the write (request) half. 3.0's own release notes said so at the time: it was "the first part of a wave of planned IO work".

### 3.0: reading replies *(3.0)*

2.x read and wrote through System.IO.Pipelines, and parsed replies into a tree of objects held in a custom arena. 3.0 took IO and buffer control back into the library, and replaced the parser with a reader that walks the reply in place. It deliberately changed no API: 3.0.0 was 2.13.17's API on the new read path.

The difference shows most on large, nested replies. Running `redis-benchmark`'s `LRANGE_600` test (600-element list reads) against both:

| | requests per second |
|---|---|
| 2.13.17 | about 7,300 |
| 3.0.0 | about 17,000 |

Simple commands such as `INCR` reach over a million requests per second.

### 4.0: writing requests, and finishing the job *(4.0)*

4.0 completes the work on **RESPite**, the lower-level RESP library that has shipped as [its own package](https://www.nuget.org/packages/RESPite) since 3.0. In 3.x it supplied the reply reader and the buffers; in 4.0 the whole path, from formatting a command to parsing its reply, is built on it. With both halves in place, the work moves off the shared IO loop:

- **Commands are formatted on your thread**, straight into pooled buffers, rather than queued as message objects for the writer to format.
- **Replies are parsed on your continuation**, rather than by the reader.
- **The IO loop only moves bytes.** Filling from the socket and parsing are separate, so one large or slow reply no longer holds up everyone else's on the same connection.

The 2.x-era machinery that 3.x still wrote through (`Message`, `ResultProcessor`, `PhysicalBridge`, `PhysicalConnection`) is gone. Reconnects, the backlog, resubscription, redirects, maintenance events, sentinel and logging were ported, and checked against the previous implementation before it was deleted. Logging keeps its event ids.

Smaller things in the same area:
- **Windows:** plain TCP connections get a fixed 1MiB receive buffer by default, which avoids a stall of about 15ms at a time under many large concurrent replies. See [Feature flags](FeatureFlags#largereceivebuffer). *(4.0)*
- **`DedicatedThreads`** gives the client threads of its own, so it doesn't depend on the thread pool *(3.1)*. In 4.0, such connections also connect and run TLS synchronously, so on Linux their sockets never need a pool thread. See [Sync over async](SyncOverAsync).
- **Feature flags** can be set from the environment (`SEREDIS_*`), and can take a number as well as on/off. See [Feature flags](FeatureFlags). *(4.0)*

The API: command groups *(4.0)*
---

4.0 adds a second way to call every command. The old `IDatabase` is one interface of more than 600 members, named `db.<Type><Verb>`; the new surface splits it into **groups**, one per part of Redis, hung off the `IDatabase` you already have:

```csharp
IDatabase db = conn.GetDatabase();

await db.Strings.SetAsync("greeting", "hello");
RedisValue value = await db.Strings.GetAsync("greeting");
using var tags = await db.Sets.MembersAsync("user:1:tags"); // a lease over the reply buffer
```

There are three reasons to use them, and none of them is style:

- **Performance.** A collection reply can be a `ReadOnlyLease<T>`: a window over the pooled buffer the reply arrived in, which you dispose when you are done, instead of a fresh array. On a thousand-entry `XRANGE` that is about **2,100x less memory**. Group methods return `ValueTask`, so a reply served from the client-side cache completes synchronously and allocates nothing.
- **Discoverability.** Type `db.Hashes.` and you see the twenty or so hash commands, not six hundred members. Some names improved on the way, where the old ones described the implementation rather than the operation.
- **Cancellation.** Every group method takes a `CancellationToken`. A request not yet written is never sent; one already written still runs on the server, and its reply is discarded.

The old and new spellings share the same connection and mix freely, so you can move one call at a time, or not at all. [The original `IDatabase` API](LegacyApi) maps every member to its group, and [Command groups](Groups) lists them.

Along with the groups:
- **Batches and transactions** on the same surface: `db.BeginBatch()` and `db.BeginTransaction()`, with an explicit `ExecuteAsync`, cancellation, and discard-on-dispose if you leave a `using` scope without executing. See [Transactions](Transactions).
- **Synchronous calls without the thread pool:** a `Blocking()` context sends and waits on the calling thread, so a group method returns an already-completed `ValueTask`. The synchronous `IDatabase` methods are built on it. See [Sync over async](SyncOverAsync).
- **Server groups:** `IServer` gets groups too, such as `server.Keyspace`, `server.Config` and `server.Diagnostics`.
- **New commands go on the groups.** Server features added from 4.0 appear as group methods; they are not added to `IDatabase`. Everything already on `IDatabase` stays there, and keeps working.

Blocking commands and leased connections *(4.0, experimental)*
---

`BLPOP`, `BRPOP`, `BLMPOP`, `BLMOVE`, `BZPOPMIN`/`BZPOPMAX`, `BZMPOP`, and `XREAD`/`XREADGROUP ... BLOCK` are available at last, as `Blocking*` methods on the groups:

```csharp
var popped = await db.Lists.BlockingLeftPopAsync(["jobs"], TimeSpan.FromSeconds(5), cancellationToken: token);
```

These could never be offered on a multiplexed connection, because a blocked command would hold up every other caller. Each call now runs on a dedicated connection taken from a small pool per server, so the shared connection never waits on one. A server-side timeout is a null or empty result rather than an exception, and the `CancellationToken` is the way out early.

Use them sparingly: from a dedicated worker loop, not once per HTTP request, since every waiting call holds a connection of its own. One worker can wait on several queues at once: the pops take several keys, and the result says which one answered.

`LeaseConnectionAsync` gives you such a connection for as long as you hold it, with `WAIT` and `WAITAOF`, and every group method working through it. `ConfigurationOptions.MaxLeasedConnections` (`maxLeased=`) caps the pool; the default is 5 per server. These are behind [SER104](exp/SER104) while the shape settles. See [Blocking commands](Groups#blocking-commands).

Client-side caching *(4.0)*
---

Repeated reads can be served from memory, kept current by the server telling the client when a key changes (`CLIENT TRACKING`). It is opt-in, through `ConfigurationOptions.ClientCache`, and needs RESP3.

The library drives tracking itself. Entries are keyed by the request actually sent, so two commands that read the same key differently are cached separately, and invalidation cannot race the send that filled the entry. It works for the old API as well as the new: `db.StringGet` is cached just as `db.Strings.GetAsync` is. In a [connection group](#client-side-geographic-failover), a write through the group reaches every member's cache.

See [Client-side caching](ClientSideCaching) for enabling it, the policies, and what it does and does not guarantee.

### `HybridCache` on top of it

[StackExchange.Redis.HybridCache](https://github.com/seredis/StackExchange.Redis.HybridCache) is a companion package that ships alongside 4.0. It implements .NET's [`HybridCache`](https://learn.microsoft.com/aspnet/core/performance/caching/hybrid) abstraction directly on the client-side cache, rather than layering the stock implementation over `IDistributedCache`. That gives one near cache instead of two uncoordinated in-memory tiers. Removing a key or a tag also reaches every server's near cache, through Redis's own invalidation; `IDistributedCache` has no way to say that something changed. It keeps the parts of the stock implementation worth keeping, such as stampede protection and the serialization pipeline, and swapping it in is a one-line change to your service registration:

```csharp
services.AddSingleton<IConnectionMultiplexer>(muxer); // with ClientCache enabled, over RESP3
services.AddRedisHybridCache();
```

Extending the client *(3.2 and 4.0)*
---

Libraries built on this one (NRedisStack, for example) used to add commands through `Execute(string, object[])` and pick through a `RedisResult`. That works, but every call boxes its arguments into an array and every reply is a tree of objects.

- **3.2 added `ExecuteResp` and `ScriptEvaluateResp`**, which build the request in one pooled buffer and hand you the raw reply. See [Ad-hoc commands](Execute).
- **4.0 lets a library add commands, or whole groups, as extension members**, with the same formatting, cluster routing, key prefixing and client-side caching as the built-in commands:

  ```csharp
  var result = await ctx.SendAsync<SearchResult>($"FT.SEARCH {index} {query}", flags, SearchHandler.Instance, cancellationToken);
  ```

  The interpolated string is not a string: it is formatted straight into the request buffer, and keys are recognised as keys, so they are prefixed and routed. Commands and tokens can be declared once with `[Resp]`, and a source generator does the rest. `WithServerFor(key)` pins a context to one server, for commands that must follow each other there, and `LeaseConnectionAsync` lets a library add its own blocking commands.
- **Library identity** *(4.0)*: a library built on this one can report itself beside it in `CLIENT SETINFO`, as `lib-name SE.Redis/NRedisStack` and `lib-ver 4.0.0/1.2.0`, through `ClientLibrary`/`TryAddLibrary`.

See [Extending the client](Extending).

Declared scripts *(4.0, experimental)*
---

A Lua script can be declared as a method, and the build implements it. The method's parameters are the script's variables, with no `KEYS[1]` or `@name`:

```csharp
[RedisScript("""
    local count = redis.call('INCR', key)
    if count == 1 then redis.call('EXPIRE', key, windowSeconds) end
    return count <= limit
    """)]
public static partial ValueTask<bool> TryAcquireAsync(this IDatabase db, RedisKey key, int windowSeconds, long limit);
```

It is called like any other method. The script is loaded once, and after that it runs by its hash:

```csharp
if (!await db.TryAcquireAsync($"rate:{userId}", windowSeconds: 60, limit: 100))
{
    return TooManyRequests();
}
```

The script is checked when you compile: Lua syntax errors, parameters the script never reads, and names that are neither declared nor provided by the server. Syntax errors and unknown names are also reported for scripts passed as constant text to `ScriptEvaluate`, `ScriptLoad` and `LuaScript.Prepare`. This is behind [SER105](exp/SER105) in 4.0; once it settles (planned for 4.1), `LuaScript` and `LoadedLuaScript` are expected to become `[Obsolete]`. See [Declared scripts](Scripting#declared-scripts).

Connecting on demand *(4.0)*
---

By default, connecting opens a connection to every server: in a cluster, every primary and every replica. An application that only touches a small part of a large cluster then holds connections to nodes it never uses. `ConfigurationOptions.ConnectMode` (`connectMode=`) changes that:

- **`onDemand`** opens **one** connection, which still proves that the deployment is reachable and the credentials work, and describes the whole topology. Every other server is connected to the first time a command needs it. With keys partitioned by hash tag (`{tenant1}:orders`), an application working with one tenant connects only to that tenant's shard, however large the cluster.
- **`replicasOnDemand`** connects to every primary, as the default does, and leaves the replicas until a read wants one. It suits an application that mostly writes, or reads from primaries: connecting still checks every server it will write to, but holds no connections to replicas it never reads from. A replica that is promoted is connected to as soon as that is known.

Replica reads work shard by shard: the first `PreferReplica` or `PreferAny` read in a shard connects to all of its replicas in the background, and the primary serves it meanwhile if it is connected (always, under `replicasOnDemand`), so it doesn't wait. A server that hasn't been connected to yet hasn't failed: it raises no `ConnectionFailed` event, and health checks skip it. See [Connecting on demand](Configuration#connecting-on-demand).

Client-side geographic failover *(3.1)*
---

A **connection group** is one logical connection over several independent Redis deployments: separate servers, clusters, or regions. One member is active at a time. Health checks probe each member on a timer, circuit breakers watch the traffic already flowing, and retries carry simple operations across a failover with no change to your code. It is designed for Active-Active (geo-distributed, replicated) Redis, and works across deployments that are not replicated to each other too, if you accept that a failover then moves you to a different dataset.

It arrived in 3.1, and has grown since:
- **Lag-aware failback** *(3.4)*: before moving back to a recovered member, the group can check that it has caught up.
- **A member answering `LOADING`** is re-probed and re-selected at once *(3.4)*.
- **Attributing events** *(3.6)*: `ConnectionGroupMember.IsSenderOf` and `FindMember` tell you which member a forwarded event came from.
- **The client-side cache spans the group** *(4.0)*: writes through the group invalidate every member's cache.

The shape will be familiar from other Redis clients' "multi-DB client". See [Client-side geographic failover](Failover).

Riding out failures
---

### Retries *(3.1)*

`WithRetry` wraps a database in a retry policy. 3.1.11 gave it **retry categories**: each command declares whether it is safe to replay after a lost connection (a read, a write where the last one wins, a write that accumulates, and so on), down to the arguments that change the answer, so the policy can retry what is safe and leave the rest. 3.6 retries a cluster transaction refused with `EXECABORT` because a slot moved, since none of it was applied. Extension libraries declare the same categories for their own commands (see [Extending the client](Extending#say-whether-your-command-can-be-retried)).

### Server maintenance notifications *(3.3, on by default from 3.4)*

Redis Enterprise, Redis Cloud and Azure Managed Redis can tell a client before they move or restart a node. The client acts on it: it holds new work briefly, lets the commands in flight finish, and moves to the named successor, so a planned maintenance is a pause rather than a burst of errors. This is known elsewhere as *smart client handoffs* or *hitless upgrades*. It was opt-in in 3.3, and is on by default for the hosted providers from 3.4. See [Server maintenance events](ServerMaintenanceEvent).

### Slow or failing DNS *(4.0)*

An endpoint given by host name is looked up again on every reconnect, and a resolver that stalls used to use up the whole connect timeout, so the client never reconnected however healthy the server was. The client now remembers the address each host name last connected to, and falls back to it when a lookup fails or hasn't answered by half of `ConnectTimeout`. A lookup that answers in time always wins, so a server that has moved is still followed. See [Host names and slow DNS](Configuration#host-names-and-slow-dns).

### Authentication *(3.5)*

`ReauthenticateAsync` refreshes credentials on every live connection, dedicated subscription connections included, without reconnecting: what short-lived tokens need. 3.1.13 added separate passwords for sentinel and the servers it manages.

Cluster: quality of life
---

A cluster spreads your data over several shards, and a lot of the client's job is hiding that. Much of what used to be your problem is now the library's.

- **Routing from `CLUSTER SLOTS`** *(3.2)*, rather than parsing `CLUSTER NODES`, with endpoints that have a lifecycle: nodes that leave are retired, not kept forever. Discovery and keep-alive probes are slot-aware *(3.2)*, and the client only routes as a cluster once it has a slot map *(3.4)*.
- **TLS to cluster shards** *(3.3)*: an explicit `SslHost` is always used for SNI; otherwise each discovered node gets its own host name.
- **Replica reads are served by replicas** *(4.0)*. A cluster replica bounces reads back to its primary unless the connection has said `READONLY`. The client now says it on every connection to a replica, so `PreferReplica` and `DemandReplica` reads actually land on replicas, rather than costing a redirect and landing on the primary anyway.
- **`CommandFlags.PreferAny`** *(3.6)* spreads reads across the primary and its replicas.
- **`MGET` across slots** *(4.0)*. An `MGET` whose keys hash to different slots used to fail with `CROSSSLOT`. It is now sent as one `MGET` per slot, together, and the values come back in the order you asked for them. Keys in one slot are still one `MGET`.
- **Batches honour replica preferences** *(4.0)*. A batch used to send every command to the primary, whatever its flags; `PreferReplica`, `DemandReplica` and `PreferAny` now route each batched command as they would route it alone.
- **The whole database from `db.Keys`** *(4.0)*. `DBSIZE`, `FLUSHDB` and `SCAN` answer for one node, so in a cluster you had to find every primary, ask each and combine the answers. `db.Keys.CountAsync()`, `db.Keys.FlushAsync()` and `db.Keys.ScanAsync()` do that for you: one node per shard, chosen by the usual flags, with the answers combined. A scan under a hash-tag key prefix such as `{tenant1}:` goes to just the one shard that can hold those keys. See [Where are KEYS / SCAN / FLUSH*?](KeysScan).
- **Transactions and slot moves** *(3.6)*: a transaction refused with `EXECABORT` because a slot moved says so (its inner exception is the `MOVED`), and the built-in retry policy retries it.
- **Connecting on demand** *(4.0)*: connect only to the shards you use. See [below](#connecting-on-demand-40).
- **Per-slot statistics** *(3.4)*: `CLUSTER SLOT-STATS` (Redis 8.2) on `IServer`, experimental until 4.0. See [Cluster slot statistics](ClusterSlotStats).
- **Pub/sub channels have slots** *(3.5)*: `HashSlot(RedisChannel)`, for sharded pub/sub.

Sentinel and replicas
---

- **Sentinel follows its replicas** *(3.5)*: the connection adds the replicas sentinel lists and retires the ones it drops, not only when the primary changes. Discovery and recovery no longer block thread-pool threads.
- **A primary demoted on a healthy connection** is re-resolved *(3.4)*, and a failover between already-known nodes re-elects the primary *(3.0)*.
- **Replicas answering `LOADING`** are taken out of selection until they are ready, and the command is sent elsewhere *(3.5)*.
- **Without sentinel**, a primary answering `READONLY` triggers an immediate re-read of the roles *(3.5)*.
- **Primary-only work goes to the primary** when the caller prefers a replica, including inside transactions *(3.4, 3.5)*.
- **High integrity mode works with sentinel** *(3.6)*.
- **A [Sentinel](Sentinel) page** *(4.0)*: connecting, failover, reading from replicas, and the ACL permissions a client needs.

Pub/sub
---

- **A dedicated pub/sub connection under RESP3** *(3.4)*. RESP3 can carry subscriptions on the ordinary connection, but a busy subscription then shares a socket with your commands; separate is the default again, and `SharedSubscriptionConnection` opts back in. See [Using RESP3](Resp3#pubsub-connections).
- **Garnet and Dragonfly 1.15+ share it by default** *(4.0)*. Those servers don't apply pub/sub output-buffer limits to replies, so sharing is safe there, and the client decides per server from its `HELLO`. Other servers still get a dedicated connection unless you set `SharedSubscriptionConnection`. See [Which servers share by default](Resp3#which-servers-share-by-default).
- **Subscriptions survive more** *(3.5)*: a failed subscribe on a connection that stays up is retried from the heartbeat; overlapping restores can't register a channel on two servers; a subscribe racing the last unsubscribe of the same channel isn't orphaned; retiring subscriptions are tracked to completion.
- **Publishing goes to the primary by default** *(4.0)*, even when a subscription to the same channel is on a server that has since become a replica.

New server features
---

The library tracks the server closely. Since 2.13:

| Server | What | Where |
|---|---|---|
| Redis 8.2 | `CLUSTER SLOT-STATS` | `IServer`; [Cluster slot statistics](ClusterSlotStats) *(3.4)* |
| Redis 8.10 | `HIMPORT` | [Hash import](HImport) *(3.0)* |
| Redis 8.10 | `LMOVEM`, `SDIFFCARD`, `SUNIONCARD`, `XREAD`/`XREADGROUP` additions | `IDatabase` *(3.0)* |
| Redis 8.12 | bit enumeration, set-member expiration, `BLESS`, `ZMOVE` | `IDatabase`, experimental in 3.5; stable from 4.0 |
| any | `BITFIELD`, and an open-ended `BITPOS` | *(3.2)* |
| any | `EVAL_RO`/`EVALSHA_RO` | *(3.2)* |
| any | `XADD NOMKSTREAM`/`MINID` | *(3.1)* |
| any | blocking commands | [above](#blocking-commands-and-leased-connections-40-experimental) *(4.0)* |
| Dragonfly | recognised as a server variant | *(3.2)* |

Vector sets, `HOTKEYS`, arrays, compare-and-swap and keyspace notifications arrived during 2.x, and are on the groups in 4.0.

[Command coverage](CommandCoverage) lists the server commands the library does not expose, and why: it is the record of what is deliberately missing, rather than forgotten.

Analyzers in the package
---

The package ships a Roslyn analyzer, so some mistakes are caught when you build rather than in production. See [Analyzer rules](rules/).

- **Transactions that are one command** *(3.1)*: SER300-SER304 spot a `MULTI`/`WATCH` transaction, or a run of queued commands, that a newer single command does atomically (`SET ... GET`, `GETDEL`, `LMOVE`, a variadic form), and suggest it. Declare `<RedisMinServerVersion>` to hear only about commands your servers have.
- **Waiting on things that cannot complete** *(3.1)*: SER305 (awaiting a queued transaction or batch result before executing it) and SER306 (reading a fire-and-forget result).
- **Sync over async** *(3.1)*: SER307 and SER308 flag blocking waits on redis calls, the commonest cause of thread-pool starvation. See [Sync over async](SyncOverAsync).
- **Passwords in logs** *(3.6)*: SER309 warns when configuration text, which can include the password, is logged or printed.
- **Cancellation** *(4.0)*: SER310 flags a redis call that cannot honour the cancellation token in scope.
- **For extension authors** *(4.0)*: SER311 (literal text in a RESP command that is discarded rather than sent) and SER351 (a `[Resp]` declaration that cannot be implemented).

Security
---

- **Bounded replies** *(3.5.15, [GHSA-xwcw-j975-4rq6](https://github.com/seredis/StackExchange.Redis/security/advisories/GHSA-xwcw-j975-4rq6))*: the size and shape of what a server sends are checked, and `MaxReplySize` (2 GiB by default) caps a single reply.
- **Passwords kept out of structured logs** *(3.5.15, [GHSA-jjm8-4h9p-fx33](https://github.com/seredis/StackExchange.Redis/security/advisories/GHSA-jjm8-4h9p-fx33))*, and SER309 above.
- **Admin commands through `Execute`** *(3.0)*: `db.Execute("FLUSHALL")` now needs `AllowAdmin`, as the dedicated methods always did.
- **`CheckCertificateRevocation`** is honoured when you set it *(4.0)*.
- **TLS failures say what failed** *(4.0)*: a connection dropped during the TLS handshake is a connection failure, not an authentication one, and a handshake the two ends can't agree on is described as a TLS problem rather than a password one.
- **Post-quantum TLS** *(4.0)*: [Post-quantum TLS](PostQuantumTls) covers protection against "capture now, decrypt later", what decides whether a connection gets it (the OS and TLS library, and the server; not this library), and how to check.
- **What `MaxReplySize` bounds**: the bytes received, not the memory a reply takes once read. A reply read as a `RedisResult` tree can take several times its size; the `RespResult`/`RespReader` forms don't build one. See [Configuration](Configuration#configuration-options).

Transports and proxies
---

- **Tunnels** *(3.1, experimental)*: bring your own network transport, such as an HTTP proxy, out of the package. Tunnels are told where a maintenance handoff is moving to. See [SER009](exp/SER009).
- **Linux abstract sockets** *(3.1)*: `!@name` in a configuration string.
- **Twemproxy** *(3.5.15, 4.0)*: `Proxy.Twemproxy` refuses what twemproxy doesn't support before sending it (twemproxy closes the connection otherwise), and is tested against a real twemproxy.

Diagnostics
---

- **Connection attempts are reported** *(3.4)*: the outcome of every physical connection attempt, including which client certificate was used.
- **Batched commands are profiled** *(3.4)*.
- **OpenTelemetry spans** from the contrib instrumentation carry the command, key and script *(4.0)*.
- **Profiled commands** *(4.0)*: `TryGetCommandAndKey`, `TryGetKey` and `TryGetScript` on `IProfiledCommand`. See [Profiling](Profiling_v2).
- **Error messages that group well** *(4.0)*: exception messages give a fixed description first and everything that varies (timings, counters, endpoints) in one pair of parentheses, so tools that group errors by message see one problem as one issue. See [Timeouts](Timeouts).
- **[RESP logging](RespLogging)** captures and validates the raw protocol stream.

Values and configuration
---

- **`decimal` in `RedisValue`** *(4.0)*: `decimal` converts implicitly, keeping its scale (`1.50m` is stored as `1.50`), and reads back exactly rather than by way of a `double`. See [Keys, values and channels](KeysValues).
- **Configuration values with commas or edge spaces** *(4.0)*: start a configuration string with `encode=%` and every value after it is percent-encoded, so a password can contain a comma, a `%` or a trailing space. `ToString()` writes it only when a value needs it. See [Values containing commas](Configuration#values-containing-commas--or-spaces-at-either-end).

Platforms
---

- **Targets:** .NET Framework 4.6.1 and 4.7.2, .NET Standard 2.0, .NET 8 and .NET 10. .NET 6 was dropped as a target in 3.2; .NET 6 applications still run on the .NET Standard build, without Unix domain sockets.
- **RESPite**, the package underneath, can be used directly by code that wants to read or write RESP itself; see [SER004](exp/SER004) for the parts that are still experimental.

What to check when you upgrade
---

These are behaviour changes, not code changes, and most code meets none of them. 

**Coming from 2.x**, the ones most likely to matter:
- **RESP3 is the default** *(3.0)*. Replies that RESP3 shapes differently, such as maps, can look different in a raw `RedisResult`. See [Using RESP3](Resp3).
- **`RedisValue` comparison** *(3.6)*: numeric text compares as a number however it is stored, so `"5."` equals `5`, while text such as `"1,000"` now compares as text.
- **`HashSlot("key")` can be ambiguous** *(3.5)* on C# 12 and earlier, now that there is a `HashSlot(RedisChannel)`. Pass `(RedisKey)"key"`, or use a newer language version.
- **Code that implements the interfaces itself** (decorators, hand-written fakes) needs the members added since 2.13.

**Coming from 3.x**, see [Upgrading to 4.0](Upgrading#what-to-check-when-you-upgrade). In short:
- some deprecated commands are sent in their modern spelling where the server supports it (`GETSET` as `SET ... GET`, `RPOPLPUSH` as `LMOVE`), so an ACL that allows only the old command will refuse;
- fire-and-forget is no longer implicitly ordered ahead of a later command sent another way;
- connections open when they are needed;
- exception messages carry different fields;
- keys named in replies through a key prefix come back without it;
- doubles are sent as the shortest text that reads back exactly;
- `RedisKey` and `RedisValue` hash codes changed.

Experimental APIs
---

A few surfaces are behind `[Experimental]` diagnostics while their shape settles. Each has its own page: [SER004](exp/SER004) (RESPite buffer pooling and frame scanning), [SER005](exp/SER005) (the unit-test harness), [SER009](exp/SER009) (tunnel transports), [SER101](exp/SER101) (hand-written RESP fragments), [SER102](exp/SER102) (borrowed values), [SER104](exp/SER104) (leased connections and blocking commands) and [SER105](exp/SER105) (declared scripts). Anything else in 4.0 is supported as released.
