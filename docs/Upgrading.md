Upgrading to 4.0
===

**Nothing has to change.** Update the package reference and rebuild: `IDatabase`, `IServer`, `ISubscriber`, `ITransaction` and `IBatch` all work as they did. None of them is obsolete or deprecated, and the target frameworks are the same as 3.x.

Your existing code also runs on the new core, so it gets the core's improvements without a rewrite. Commands are formatted on your thread and replies are parsed on your continuation, so one large reply no longer holds up everyone else's. [Client-side caching](ClientSideCaching) serves `db.StringGet` just as well as the newer spelling.

Everything below is optional.

Why move to the command groups anyway
---

4.0 adds a second way to call every command: **command groups**, such as `db.Strings`, `db.Hashes` and `db.SortedSets`, hung off the `IDatabase` you already have. See [Command groups](Groups). There are three reasons to use them, and none of them is style.

**Performance.** Where the old API returns a fresh `RedisValue[]` or `HashEntry[]` for every call, a group method can return a `ReadOnlyLease<T>`: a window over the pooled buffer the reply arrived in, which you dispose when you are done. On a thousand-entry `XRANGE` that is about **2,100x less memory**. Group methods return `ValueTask`, so a reply served from the client-side cache completes synchronously and allocates nothing.

**Discoverability.** The old `IDatabase` is one interface of more than 600 members, spelled `db.<Type><Verb>`. A group lists only its own commands: type `db.Hashes.` and you see the twenty or so hash commands, not four hundred. Some names were improved on the way, because the old ones described the implementation rather than the operation; see [the mapping](LegacyApi#the-mapping).

**Cancellation.** Every group method takes a `CancellationToken`. A request that hasn't been written yet is never sent. One that has still runs on the server, and its reply is discarded. The `IDatabaseAsync` methods take no token, and won't get one.

There's more on the same surface:
- **Batches and transactions with explicit execution:** `db.BeginBatch()` and `db.BeginTransaction()` queue through the same groups, accept cancellation, and discard rather than send when you leave a `using` scope without executing. See [Transactions](Transactions).
- **Synchronous forms without the thread pool:** `db.Context.Blocking()`. See [Sync over async](SyncOverAsync).
- **Commands this client doesn't have:** add them yourself, as extension methods on a group, without waiting for a release. See [Extending the client](Extending).

How to move: one call at a time
---

There is no switch to throw. The groups hang off the same `IDatabase`, share its connection, and work inside the same batch, so the old and new spellings mix freely and cost nothing to combine:

```csharp
IDatabase db = conn.GetDatabase();

string? name = db.StringGet("user:1:name");                     // unchanged
using var tags = await db.Sets.MembersAsync("user:1:tags"); // a lease, on the same connection
```

A reasonable order:
1. **Hot paths that return collections**, where leases pay for themselves.
2. **Anything that needs cancellation**, such as request-scoped work with a caller's token.
3. **New code.**

The [full mapping](LegacyApi#every-member), generated from the code, gives the group spelling of every `IDatabase` member.

What to check when you upgrade
---

These are behaviour differences, not code changes. Most code meets none of them, so each says who would notice.

- **ACLs that allow a deprecated command but not its replacement.** Where the server supports it, some old commands are sent in their modern spelling:
  - `GETSET` as `SET ... GET`;
  - `RPOPLPUSH` as `LMOVE`;
  - a read-only `BITFIELD` as `BITFIELD_RO`.

  The periodic role check sends `ROLE` rather than `INFO replication`, and script evaluation pairs `SCRIPT LOAD` with `EVALSHA` rather than starting with `EVAL`. A user whose ACL (or command map) permits the old command but not the new one now gets an error.
- **Fire-and-forget followed by a read on a different route.** Fire-and-forget still promises that the command is sent. It is no longer implicitly ordered ahead of a later command that travels another way, for example on another database or through an `IServer` command such as `SCAN`. A later command on the same route is ordered as before.
- **Connections are opened when they are needed.** After connecting you may see fewer connections in `CLIENT LIST`, and `IsConnected` can be false for an endpoint that nothing has used yet. The RESP2 subscription connection is opened in the background, or at the first subscribe.
- **Pub/sub on Garnet and Dragonfly.** Under RESP3, Garnet and Dragonfly 1.15+ now carry subscriptions on the ordinary connection by default, so `CLIENT LIST` shows one connection per client rather than two. Those servers don't apply pub/sub output-buffer limits to replies, which is what makes sharing unsafe elsewhere. Set `sharedSubscriptionConnection=false` to keep a dedicated connection. Other servers are unchanged. See [Which servers share by default](Resp3#which-servers-share-by-default).
- **Failed connects.** A wrong password fails the connect when the server requires one, as before. When the server has *no* password, a refused `AUTH` keeps the connection, and commands fail one by one with the server's error. A first connect that fails for another reason, a refused port for example, waits out `ConnectTimeout` rather than returning early.
- **Code that inspects exceptions.**
  - Timeout messages open with a fixed prefix (`Timeout awaiting response, command=GET`), and everything that varies follows in one pair of parentheses, so that log tools group identical timeouts together. The thread-pool figures use square brackets (`IOCP: [Busy=0,...]`) so that nothing is nested. Inside the group, `timeout:`, `elapsed:`, `outbound:` and `inbound:` replace the pipe counters; the `inst: qu: qs: aw: bw:` run is unchanged.
  - Connect failures follow the same shape: the endpoint, the connect timeout and the connection name are in parentheses (`It was not possible to connect to the redis server(s) (endpoint: host:6379). ...`, `The connection attempt did not complete in time (endpoint: host:6379, timeout: 5000ms).`), where 3.x wrote them as plain text.
  - With `IncludeDetailInExceptions` off, timeout messages leave out the counters, client name, key slot, thread-pool state and version, keeping the timings, the bytes moved and the endpoint. 3.x included those whatever the setting.
  - A malformed reply faults the command rather than raising a `RedisConnectionException`.
  - A connection dropped during the TLS handshake (by a load balancer, or a server restarting) is `ConnectionFailureType.UnableToConnect`, not `AuthenticationFailure`, and its message no longer mentions passwords. A handshake that fails outright (a rejected certificate, or no TLS version, cipher suite or key-exchange group in common) is still `AuthenticationFailure`, but its message says `The TLS handshake failed` rather than suggesting the password is wrong.
  - A connection closed by the server (`CLIENT KILL`, idle timeout) reports `ConnectionFailureType.SocketClosed`.
  - "Command cannot be issued to a replica" during a failover, when the client routed a write to a node that has just become a replica, is a `RedisConnectionException` (`UnableToResolvePhysicalConnection`, never sent) rather than a `RedisCommandException`, so retry policies treat it as transient. The message is unchanged. Sending a write to a replica yourself (through `IServer`, say) is still a `RedisCommandException`.
- **Keys named in replies through a key prefix.** On a database with a key prefix (`WithKeyPrefix`), a reply that says which key answered now gives the key as you named it, without the prefix: the `Key` of `ListLeftPop`/`ListRightPop` with several keys (`LMPOP`), of `SortedSetPop` with several keys (`ZMPOP`), and of each stream from a multi-stream `StreamRead`/`StreamReadGroup`. 3.x returned them with the prefix, so code that strips it itself, or compares against the prefixed key, needs to stop.
- **Publishing through a key prefix.** `WithKeyPrefix` now prefixes keys only. In 3.x and earlier it also prefixed the channel when you published through that database (`Publish`/`PublishAsync`, and a `RedisChannel` passed to `Execute` or a script), though never when subscribing. If your subscribers listen on the prefixed name (`tenant:news` for a database made with `WithKeyPrefix("tenant:")`), they will stop receiving messages, and nothing reports an error. To keep the old behaviour, ask for it explicitly with `db.Context.AppendKeyPrefix("tenant:", applyToChannels: true)`. To restore it everywhere while you upgrade, set the `KeyPrefixChannels` feature flag: `SEREDIS_KEYPREFIXCHANNELS=1` in the environment, or `ConnectionMultiplexer.SetFeatureFlag("KeyPrefixChannels", true)` at startup. The flag is for compatibility only and is planned for removal in 5.0. `ConfigurationOptions.ChannelPrefix` is unchanged.
- **Doubles stored as text.** A `double` argument is sent as the shortest text that reads back as exactly the same `double`, rather than as G17: `0.7` goes out as `0.7`, not `0.69999999999999996`. The server sees the same number either way, so scores, ranges and `INCRBYFLOAT` behave as before. What changes is the stored text of a double written as a string value (`StringSet(key, 0.7)`), which anything comparing that text byte for byte would notice. Whole numbers up to `1E+17` are still written without an exponent, so `INCR` on them still works.
- **`lib-name` with suffixes.** Library-name suffixes (`AddLibraryNameSuffix`, ASP.NET Core's `aspnet` and `DC`, for example) are sorted ordinally rather than by the current culture, so the `lib-name` in `CLIENT LIST` is the same on every machine: `SE.Redis-DC-aspnet`, where an en-US machine used to send `SE.Redis-aspnet-DC`. Only something matching on the exact name would notice.
- **Stored hash codes.** `RedisKey` and `RedisValue` hash differently. Hash codes were never a persistence contract, but anything that saved them will no longer match.
- **Non-conformant servers and proxies.** A nil array reply now reads as an empty array, which is what the methods' non-nullable return types always promised; Redis itself answers these commands with empty arrays. `Execute` sends an unknown command name as given, rather than upper-cased.
- **Profiling** reports the command actually sent: a cached script shows as `EVALSHA`, not `EVAL`.

The release notes for each 4.x release list anything that changes after this.

For library authors
---

If your library adds commands, [Extending the client](Extending) shows how to give them a group of their own, with the same formatting, routing, key prefixing and caching as the built-in commands. It also shows how to move off `Execute(string, object[])` and `RedisResult`.
