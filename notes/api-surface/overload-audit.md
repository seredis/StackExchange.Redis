# v4 group-surface overload audit

An audit of the new (context/group) API surface for the overload-minimalism goal: one method with
richer optional operands (`Expiration`, `ValueCondition`) rather than a stack of overloads
accumulated per nuance, as the legacy surface has. The legacy `IDatabase`/`IServer` surface is out of scope:
its overloads mirror v3 deliberately, for migration, and it is frozen anyway. `IDatabase`,
`IDatabaseAsync` and `IServer` have no lines in `PublicAPI.Unshipped.txt`, so every member is
already shipped.

First pass 2026-11-13 (acted on in #3356). Refreshed 2026-12-18 against `v4` at `1e1f375c`.

## The groups

Every `public static` extension method in `Groups/*.cs`, clustered by name within a group, each cluster classified.
A group is a `readonly struct` reached through a C# 14 extension property, and the property is
offered on one of two kinds of target:

- **keyspace targets** (`IRespKeyspaceTarget`): `RespDatabaseContext`, `RespBatch`,
  `RespTransaction`, and `IDatabase`/`IDatabaseAsync` (so `IBatch`/`ITransaction` too). The
  properties are declared in `RespDatabaseExtensions`.
- **server targets** (`IRespServerTarget`): `RespServerContext` and `IServer`. The properties are
  declared in `RespServerExtensions`.

| Group type | Member | Reached from | Methods | Overloaded names |
|---|---|---|---|---|
| `RedisArrays` | `.Arrays` | keyspace | 23 | `SetAsync`×3, `GetAsync`, `DeleteAsync`, `DeleteRangeAsync`, `RingAsync`, `InsertAsync` |
| `RedisBitmaps` | `.Bitmaps` | keyspace | 8 | `FieldAsync` |
| `RedisGeospatial` | `.Geospatial` | keyspace | 10 | `AddAsync`, `HashAsync`, `PositionAsync` |
| `RedisHashes` | `.Hashes` | keyspace | 35 | `GetAsync`, `SetAsync`, `DeleteAsync`, `IncrementAsync`, `GetDeleteAsync`, `GetSetExpiryAsync`, `SetWithExpiryAsync` |
| `RedisHyperLogLog` | `.HyperLogLog` | keyspace | 5 | `AddAsync`, `LengthAsync` |
| `RedisKeys` | `.Keys` | keyspace | 30 | `DeleteAsync`, `UnlinkAsync`, `ExistsAsync`, `TouchAsync` |
| `RedisLists` | `.Lists` | keyspace | 22 | `LeftPushAsync`, `RightPushAsync`, `LeftPopAsync`×3, `RightPopAsync`×3, `MoveAsync` |
| `RedisSets` | `.Sets` | keyspace | 24 | `AddAsync`, `RemoveAsync`, `ContainsAsync`, `PopAsync`, `AddWithExpiryAsync` |
| `RedisSortedSets` | `.SortedSets` | keyspace | 29 | `AddAsync`, `RemoveAsync`, `PopAsync`×3 |
| `RedisStreams` | `.Streams` | keyspace | 31 | `AcknowledgeAsync`, `DeleteAsync`, `AddAsync`, `ReadAsync`, `ReadGroupAsync`, `NegativeAcknowledgeAsync` |
| `RedisStrings` | `.Strings` | keyspace | 21 | `GetAsync`, `SetAsync`, `IncrementAsync`×4 |
| `RedisVectorSets` | `.VectorSets` | keyspace | 16 | - |
| `RedisPubSub` | `.PubSub` | keyspace **and** server | 4 | - |
| `RedisScripts` | `.Scripts` | keyspace **and** server | 5 | - |
| `RedisConfig` | `.Config` | server | 3 | - |
| `RedisDiagnostics` | `.Diagnostics` | server | 16 | - |
| `RedisKeyspace` | `.Keyspace` | server | 4 | - |

That is 17 group types and 286 methods. An unmarked overloaded name has two overloads. The first pass
counted 247; the same extractor finds 273 at #3356, so the difference is in how that pass counted,
not in the surface. The 13 methods added since (the Redis 8.12 set, below) make up the rest.
`Keys` includes `Keys.Sort.cs`. Sentinel has a `Groups/Sentinel.Methods.cs`, but it is internal
(`this RespContext`), so it has no public group.

## The surface is already mostly minimal

Nearly every overload pair is one of four deliberate shapes, none of which is the cumulative
pattern:

- **Single vs many** (`AddAsync(key, value)` / `AddAsync(key, span)`): different reply types
  (`bool` vs `long`, value vs lease), so they cannot be one method. Most clusters in the table.
- **Single as a convenience, same reply**: `HyperLogLog.AddAsync`, `Streams.AcknowledgeAsync`/
  `NegativeAcknowledgeAsync`, `Arrays.RingAsync`/`InsertAsync`/`DeleteRangeAsync`,
  `Sets.AddWithExpiryAsync` and `Hashes.SetWithExpiryAsync`. The many form alone would do, but the single saves a
  `[value]` at every call site and costs nothing. Keep them. The one asymmetry is that `Streams.DeleteAsync` has no
  single form while `AcknowledgeAsync` does; harmless, but worth knowing about.
- **`long` vs `double`** (`IncrementAsync`): typed returns; folding would box or lose inference.
- **Different command, different reply** (`DeleteAsync` → `XDEL` vs `XDELEX`;
  `IncrementAsync` → `INCRBY` vs `INCREX`, whose reply carries the applied delta): the reply shape
  forces the split, and each is documented at the method.

`Strings.SetAsync(key, value, Expiration = default, ValueCondition = default)` is the model to follow, and it
is already in place. `VectorSets` already uses request objects (`VectorSetAddRequest`) where the
clause space is large, as does `Arrays.GrepAsync` (`ArrayGrepRequest`). `Streams` expresses its large option spaces as optional parameters and
`StreamAddOptions`, not overloads.

## Since the first pass

Thirteen methods were added, all the Redis 8.12 set that main shipped as SER011 and v4 has since made
non-experimental:

- `Bitmaps.PositionsAsync`: bit enumeration. It sits beside `PositionAsync` (`BITPOS`) with a
  lease reply and a `limit`. The reply differs, so it is not a fold.
- `Keys.BlessAsync` / `UnblessAsync` / `BlessFlagsAsync`: three operations, three replies.
- `Sets.AddWithExpiryAsync` ×2 (`SADDEX`), plus the span-only member-TTL family
  `ExpireAsync` / `PersistAsync` / `GetTimeToLiveAsync` / `GetExpireDateTimeAsync`. This follows the
  hash field-TTL precedent exactly: a separate `...WithExpiry` method because it is a different
  command, and span-only TTL methods. See below for why `AddWithExpiryAsync` is not folded into `AddAsync`.
- `SortedSets.MoveAsync` / `MoveByScoreAsync` / `MoveMembersAsync`: see below. The shape looks
  like finding A's, but it is not that cluster.

No method was removed. `Arrays` was already present at the first pass but was not discussed; it is
reviewed here, and has no cumulative cluster. Its overloads are single-vs-many or same-reply
conveniences, and `SetAsync`'s third form (`ReadOnlySpan<RedisArrayEntry>`) is a different shape
(scattered indices), not a different nuance.

## Findings from the first pass

### A. SortedSets: the range family is still the v3 per-command split (the one real cluster)

Eleven methods say "a range of a sorted set", split by axis exactly as the pre-6.2 commands were:

| axis | read | read+scores | remove | length |
|---|---|---|---|---|
| rank | `RangeByRankAsync` | `RangeByRankWithScoresAsync` | `RemoveRangeByRankAsync` | - |
| score | `RangeByScoreAsync` | `RangeByScoreWithScoresAsync` | `RemoveRangeByScoreAsync` | `LengthAsync(min,max,exclude)` |
| value | `RangeByValueAsync` | - | `RemoveRangeByValueAsync` | `LengthByValueAsync` |

plus `RangeAndStoreAsync(... SortedSetOrder sortedSetOrder ...)`, which already smuggles the axis
in as an enum. The implementations still compose `ZRANGEBYSCORE`/`ZREVRANGEBYLEX`/etc. per cell.

**Proposal**: a `SortedSetRange` operand type in the `Expiration`/`ValueCondition` mould - a
readonly struct with factories `SortedSetRange.ByRank(start, stop)`,
`.ByScore(min, max, Exclude = None)`, `.ByValue(min, max, Exclude = None)` - and five methods:

```
RangeAsync(key, SortedSetRange range, Order order = Ascending, long skip = 0, long take = -1)
RangeWithScoresAsync(key, SortedSetRange range, Order order = Ascending, long skip = 0, long take = -1)
RangeAndStoreAsync(source, destination, SortedSetRange range, Order order = ..., long skip = 0, long? take = null)
RemoveRangeAsync(key, SortedSetRange range)
RangeLengthAsync(key, SortedSetRange range)
```

Order/skip/take stay on the methods, not the operand, because the remove/length commands have no
spelling for them (and a by-rank length is `(stop-start+1)` clamped, which the operand can refuse
or the method can compute). The operand picks the wire command (modern `ZRANGE`/`ZRANGESTORE`
where the axis needs it, the per-axis command where it doesn't or the server is old).

Eleven methods become five, and the axis enum on `RangeAndStoreAsync` disappears. All alpha, so
the old names can just go. This is the one change in the audit I'd call clearly worth making.

**Correction found while implementing**: the by-value `WithScores` cell is not "arbitrarily
lacking" - the server has no `WITHSCORES` for `ZRANGEBYLEX` (every member of a lex-ordered set
shares one score by definition), so `RangeWithScoresAsync` *rejects* a by-value range rather than
filling the cell. Likewise there is no server command counting a rank range, so
`RangeLengthAsync` rejects by-rank (the answer is arithmetic over `LengthAsync`). The by-value
*store* cell is real, though, and the operand surface did gain it - including open (`-`/`+`)
lexical bounds and descending bound-swapping, which the `SortedSetOrder`-shaped legacy method
left to the caller to spell.

### B. Keys.RestoreAsync takes `TimeSpan?` where `Expiration` fits better

`RestoreAsync(key, value, TimeSpan? expiry = null)` - but `RESTORE` has `ABSTTL`, so an
`Expiration` (which already spells relative, absolute, and none, and `KEEPTTL` is simply invalid
here) is the natural operand: `RestoreAsync(key, value, Expiration expiry = default)`. Small,
mechanical, and exactly the pattern the rest of the surface uses. The `TimeSpan.MaxValue`
means-none special case goes away too.

### C. Geospatial: four methods carrying the same four-knob tail

`SearchAsync` ×2 and `SearchAndStoreAsync` ×2 differ only in how the centre is spelled (member vs
longitude/latitude), and each repeats `int count = -1, bool demandClosest = true, Order? order =
null, ...`. Two options, independent of each other:

1. A `GeoCenter` struct with implicit conversions from `RedisValue` and `(double, double)` folds
   each pair into one method (4 → 2).
2. A small `GeoSearchOptions` record for the shared tail (count/demandClosest/order + the
   radius-options/store-distances leg) if the knob count grows again.

(1) is cheap and real; (2) is only worth it if the server grows more clauses - four optional
parameters is still readable. Suggest doing (1), skipping (2) for now.

### Outcome

All three findings implemented in #3356:

- **A**: `SortedSetRange` (`ByRank`/`ByScore`/`ByValue` factories; `default` = whole set by rank)
  with `RangeAsync`, `RangeWithScoresAsync`, `RangeAndStoreAsync`, `RemoveRangeAsync`,
  `RangeLengthAsync`; `LengthAsync` slimmed to bare `ZCARD` (`ZCOUNT`/`ZLEXCOUNT` live under
  `RangeLengthAsync`). The per-axis methods were demoted to internal, still carrying the wire
  spelling and the legacy `IDatabase` adapter. A by-rank exclusivity is now unrepresentable
  rather than rejected at runtime; by-rank skip/take and the no-server-command cells throw.
- **B**: `RestoreAsync(key, value, Expiration expiry = default)` - relative stays positional
  milliseconds, absolute adds `ABSTTL`, and `KEEPTTL`/`PERSIST`/ENX are rejected; the
  `TimeSpan.MaxValue`-means-none wart survives only in the internal legacy sibling.
- **C(1)**: `GeoCenter` (implicit from `RedisValue`/`string`/`GeoPosition`; *not* from a tuple -
  `SanityChecks.ValueTupleNotReferenced` pins that this library never references
  `System.ValueTuple`, which net461 only gets from an extra package) folds `SearchAsync` and
  `SearchAndStoreAsync` 4 → 2; a `default` center is rejected. C(2) (`GeoSearchOptions`)
  deliberately skipped, as proposed.

Incidental fix en route: `RangeByScoreCore` and `CombineCore` accepted a `CancellationToken` from
their public callers and silently dropped it before `SendAsync`; both now forward it. The same
drop in geo's `SearchCore` has since been fixed. The public `SearchAsync`/`SearchAndStoreAsync`
forward the token. Only the internal legacy `IDatabase` adapters pass `CancellationToken.None`,
because that surface has no token to give.

## Considered and deliberately left alone

- **`SortedSets.MoveAsync` / `MoveByScoreAsync` / `MoveMembersAsync`** (`ZMOVE ... MIN|MAX`,
  `ZMOVE ... BYSCORE`, `ZMOVEMEMBER`). This looks like finding A, but the server does not have the
  grid: `ZMOVE` takes an end or a score range, with no by-rank or by-value range, and
  `ZMOVEMEMBER` is a different command. A `SortedSetRange` operand would accept two axes the
  command cannot run and reject them at runtime, which is the opposite of what A bought (a range
  that is valid when it is constructed). `MIN|MAX` is not a rank range either: no `COUNT` means one,
  where a range means all of it. Three methods for three command shapes; keep.
- **`Streams.TrimAsync` vs `TrimByMinIdAsync`** (`XTRIM MAXLEN|MINID`). This is one command with one
  reply, and the two methods share the `approximate`/`limit`/`mode` tail, so a `StreamTrimThreshold`
  operand (`MaxLength(n)` / `MinId(id)`) would fold 2 → 1. Two things argue against it. It is two
  methods, not eleven. And the shipped `StreamAddOptions` spells the same choice as two properties
  (`MaxLength`, `MinId`), so an operand here would make the two halves of the streams surface say
  the same thing differently. It is still open until 4.0 GA if the threshold space grows.
- **`Sets.AddAsync` vs `AddWithExpiryAsync`** (`SADD` vs `SADDEX`), like **`Hashes.SetAsync` vs
  `SetWithExpiryAsync`** (`HSET` vs `HSETEX`): folding to one method with
  `Expiration expiry = default` would make the expiry argument silently switch the wire command.
  That means a different server gate (`HSETEX` 8.0, `SADDEX` 8.12), different condition semantics
  (`HSETEX`'s FNX/FXX are per-call over all fields, and one `SADDEX` member that fails the condition
  vetoes the batch; the plain commands' `When` is not like that), and a different reply. The name
  is the honest signal; keep.
  Same reasoning for `GetSetExpiryAsync` (HGETEX) beside `GetAsync`.
- **`Lists.InsertBeforeAsync` / `InsertAfterAsync`** (`LINSERT BEFORE|AFTER`): one command and one
  reply, so a side operand would fold 2 → 1. But it is two short methods whose names say exactly what
  they do, and the fold would trade that for a parameter. Keep.
- **`...LeaseAsync` variants** (`GetLeaseAsync`, `GetLeaseDeleteAsync`, ...) and the
  `...IdsOnlyAsync` stream claims: a return-form axis, documented in Groups.md; not an overload stack.
- **Pop families ×3** (`LeftPopAsync` etc.): single → value, count → lease, multi-key → `LMPOP`
  result type. Three shapes, three replies.
- **`Lists.MoveAsync` ×2**: `LMOVE` (one value) vs the counted form (lease); reply split again.
- **`Strings.IncrementAsync` ×4**: `{long,double}` × `{INCRBY,INCREX}`; both axes forced.
- **Field- and member-TTL families are span-only** (`Hashes.ExpireAsync(key, fields, ...)`,
  `Sets.ExpireAsync(key, members, ...)`, no single convenience): the minimal choice already;
  don't add singles.
- **Context withers**: public surface is `WithDatabase`/`WithCachePolicy`/`WithServices` +
  `AppendKeyPrefix` - already policy-shaped (the cache withers were folded into `CachePolicy` in
  #3350/#3354).

## The server-scoped surface

The first pass did not examine the server side. On v4 that is the groups reached from server targets:
`Config` (3), `Diagnostics` (16) and `Keyspace` (4), plus the shared `PubSub` (4) and `Scripts` (5).
None of them has an overloaded name; each method is one command. `Keyspace` takes the database
as an argument where a command needs one (`CountAsync`, `FlushAsync`, `SwapAsync`), because a
server context has no database of its own. `IServer` itself is the frozen legacy mirror, out of scope like `IDatabase`.

**One open question before GA: `PubSub` and `Scripts` are one type behind two doors.** The two
properties return the same `RedisPubSub` / `RedisScripts`, so both doors offer every method.
`db.Scripts.FlushAsync()` empties whichever node keyless routing sends it to, and
`server.PubSub.PublishAsync(...)` publishes through a server. The group remarks argue for this
("one group with two doors keeps a caller from having to know which of those two shapes a given
command has"). The remarks on `IRespServerTarget` in `RespSurface.cs` argue the other way: a
group name on both targets should have *different members*, so that the line is drawn
deliberately. The code follows the first view. Before GA, either split the server half into its
own types or rewrite the `RespSurface.cs` remark to match. Splitting is the only one of those two
that cannot be done after 4.0 without a break.

## Not examined

The legacy `IDatabase`/`IDatabaseAsync`/`IServer` mirror (out of scope by design, and fully shipped).
