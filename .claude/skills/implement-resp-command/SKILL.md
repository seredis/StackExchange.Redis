---
name: implement-resp-command
description: Add a new Redis/RESP command (or a new option on one) to StackExchange.Redis end-to-end — the RedisCommand enum and its routing/retry tables, a v4 command-group method with its reply handler, public-API tracking, the reply-handler and round-trip unit tests, and TransactionAnalyzer coverage where the command replaces a transaction. Use when asked to "add/implement/support a Redis command", wire up a new RESP command, expose a server feature, or write a reply handler.
---

# Implement a new RESP command

This walks through adding a command to **StackExchange.Redis** (`src/StackExchange.Redis`). Read `AGENTS.md` first, especially **Architecture** and **Public API tracking → Backwards compatibility is paramount**. Do every step: the build and the API analyzer fail loudly if the wiring is missing, but the *tests* are what prove the command works.

Commands are **command-group methods**: extension methods on a `readonly struct` group (`RedisStrings`, `RedisHashes`, `RedisSortedSets`, …) in `src/StackExchange.Redis/Groups/<Group>.Methods.cs`. Callers reach them as `ctx.Hashes.FooAsync(...)` from a `RespDatabaseContext`, a batch, a transaction, or an `IDatabase`. Server-scoped commands go on the server groups (`Config`, `Diagnostics`, `Keyspace`, `PubSub`, `Scripts`). `design/command-flow.md` maps what happens after the call.

> **Do not add new commands to `IDatabase`, `IDatabaseAsync`, `IServer`, `IBatch` or `ITransaction`** (or their implementations) unless the request explicitly asks for that. Those are the shipped v3-shaped surface, kept for compatibility. New capability goes on the group methods, which every one of those interfaces can already reach (`db.Hashes.FooAsync(...)`). If you are asked to add an `IDatabase` member as well, mirror a sibling that delegates to its group method (`RedisDatabase.*.cs`); this skill does not cover it further.

Use an existing, similarly shaped group method as your template and mirror it: `Strings.GetAsync` for a simple keyed read, `Sets.AddWithExpiryAsync` for option tokens and a variable argument list, `Keys.BlessFlagsAsync` for a reply that needs its own handler, `SortedSets.MoveAsync` for a structured reply.

## Source the command's spec first

Before writing anything, get the command's exact argument order and reply shape. You need it to render the request and to parse the reply, and the round-trip test asserts both byte for byte.

- **Existing / released commands** are described in two authoritative places (substitute the command name, lower-case):
  - **Server source, JSON spec** — e.g. `https://github.com/redis/redis/blob/unstable/src/commands/xdelex.json`. This is the most precise: argument tokens, order and optionality, `arity`, key specs, the **`write`/`readonly` command flags** (which give the `IsPrimaryOnly` classification), and often a `reply_schema`.
  - **HTML docs** — e.g. `https://redis.io/docs/latest/commands/xdelex/`. More readable, with reply examples.
  - (For non-Redis targets the equivalents are the Valkey/Garnet/etc. source and docs, but the wire command is usually identical.)
- **Module commands** (RediSearch `FT.*`, RedisJSON `JSON.*`, RedisTimeSeries `TS.*`, RedisBloom, …) belong to companion libraries such as [NRedisStack](https://github.com/redis/NRedisStack), not to this one. Those libraries build on the same group surface from outside: their own group types, commands declared with `[Resp("FT.SEARCH")] partial RespCommand`, and the generator that ships in the package. `docs/Extending.md` is that guide. Confirm that a first-class binding *in this library* is really intended before adding a module command here.
- **New / unreleased commands** may not be in either yet. In that case **ask the user for the spec**: the exact argument order and a concrete sample request and reply (RESP bytes if possible). Don't guess; the tests are only as correct as that sample.
- **RESP2 vs RESP3:** the reply (and occasionally argument handling) can differ between protocols: a map `%` vs a flat `*` array, a double `,` vs a bulk-string number, a set `~` vs an array, or added attributes. The JSON `reply_schema` sometimes distinguishes them. Capture **both** forms, handle them in the handler, and cover both in the unit tests.

## Steps

1. **Add the command to the `RedisCommand` enum** — `src/StackExchange.Redis/Enums/RedisCommand.cs`. The member name *is* the wire token (the command map serializes it), so spell it exactly as Redis does (`GETEX`, `XAUTOCLAIM`), in the existing alphabetical grouping. A token that is not a C# identifier gets an `[AsciiHash("...")]` override; see `eng/StackExchange.Redis.Build/AsciiHash.md`.
   - **Classify it in `IsPrimaryOnly`** (the switch in the same file). The switch is **exhaustive**: its `default` throws `ArgumentOutOfRangeException` at runtime for an unlisted command. Writes go in the primary-only list; pure reads fall through to the replica-eligible branch. Getting it wrong sends a write to a replica. A command whose subcommands differ (`BLESS SET` vs `BLESS GET`) is classified by its safest form, and the group method raises the rest (see step 3).
   - **Give it a retry category** in `GetDefaultCategory` (`Enums/CommandFlags.Category.cs`): can it be replayed safely after a reconnect, and may its reply be cached? The categories are the `CommandFlags.CommandRetry*` values (`ReadOnly`, `WriteLastWins`, `WriteChecked`, `WriteAccumulating`, `ServerAdmin`, `Never`, …); comment any non-obvious choice. A command missing from the table is never retried or cached, which nobody notices, so `CommandCategoryTests.EveryCommandDeclaresARetryCategory` fails the build instead.
   - **An admin command** also goes in the admin lists in `CommandMap.cs` (follow `BLESS`).

2. **Add option tokens** as `[Resp]` fragments in `src/StackExchange.Redis/Protocol/RespLiterals.cs` (`[Resp] internal static partial RespFragment Members { get; }`). The generator pre-frames them at build time. Don't hand-build `RespFragment`s (SER101 exists to stop that).

3. **Write the group method** in `Groups/<Group>.Methods.cs`, beside its family:
   ```csharp
   /// <summary>GET.</summary>
   /// <param name="strings">The string command group.</param>
   /// <param name="key">The key to read.</param>
   /// <param name="flags">Command flags.</param>
   /// <param name="cancellationToken">Cancels the request: one not yet written is never sent; one already written still runs on the server, and its reply is discarded.</param>
   public static ValueTask<RedisValue> GetAsync(this RedisStrings strings, RedisKey key, CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default)
       => strings.Context.SendAsync<RedisValue>($"{RedisCommand.GET}{key}", flags, cancellationToken: cancellationToken);
   ```
   - **Async only.** Group methods return `ValueTask<T>` (or `ValueTask`); there are no sync twins. Synchronous callers go through `Blocking()`.
   - **Render with the interpolated string.** Pass keys as `RedisKey` holes: that is what applies the context's key prefix (keyspace isolation) and computes the cluster slot. A key passed as a `string` or `RedisValue` is silently neither prefixed nor routed. Values are `RedisValue`, spans of them write as consecutive arguments, and numbers format themselves.
   - **Variable argument lists** use `Compose(...)` + `AppendFormatted` + `Render(ref cmd)`, then `SendAsync(ref frame, ...)`. Put the composition in one private method when two public methods share it (see `Lists.MoveManyCommand`).
   - **Routing and retry raised by the arguments.** When a subcommand or option makes the command a write, or changes its replay safety, raise it on the flags: `flags.WithRetryCategory(when.AsRetryCategory())`, as `Sets.AddWithExpiryAsync` does. Validate arguments *before* rendering, and throw `ArgumentException` naming the parameter, so nothing is sent.
   - **Parameter conventions:** keys first, then values, then options with defaults, then `CommandFlags flags = CommandFlags.None`, then `CancellationToken cancellationToken = default`, last. Full XML docs (the `cancellationToken` wording above is used verbatim everywhere); put rationale in `<remarks>`.
   - **A new option on a command that already has a group method:** while the method's line is still in `PublicAPI.Unshipped.txt`, add an **optional parameter** to it, and don't add an overload. The group API deliberately avoids v3's overload maze. Once its line is in `PublicAPI.Shipped.txt`, add the new overload with the extra parameter, and turn the old one into a plain static method by removing its `this`. Already-compiled callers still bind to the old one, and new code sees only one extension method.

4. **Pick or write the reply handler.** `SendAsync<T>` with no handler uses the built-in one for `T` (`RespHandlers.Inbuilt<T>`). That covers the common types (`RedisValue`, `bool`, `long`, `double`, …); it throws for a type it has no handler for. Pass an explicit `IRespHandler<T>` for anything else:
   - a shared one from `Protocol/RespHandlers.cs`, when the shape is general (`RespHandlers.Int64OrMinusOne`, `RespHandlers.ValueWindowHandler.NullableLease`);
   - a nested `internal sealed class FooHandler : IRespHandler<T>` with a static `Instance`, beside the group (`Keys.BlessFlagsHandler`), when the shape belongs to one command.

   A handler is `T Parse(ref RespReader reader)`. Handle RESP2 and RESP3 and older-server shapes there, and throw on a reply that is not one of them. Array replies are usually leases (`ReadOnlyLease<T>`), which the caller disposes, rather than arrays.

5. **New result or option types** go in `src/StackExchange.Redis/APITypes/`, or in `Groups/<Group>.Types.cs` when they only make sense for one group. Use get-only properties and `internal` constructors. Put a type's own reply-reading logic on the type (`SortedSetEntry.Resp.cs`), not in each handler.

6. **Update public-API tracking**: every new public member goes in `PublicAPI.Unshipped.txt` (and the `net6.0/` subfolder if the API only exists on newer TFMs). The build error gives the exact line. See `AGENTS.md`.

7. **Write the unit tests** (below). They need **no server**, so they're the fast, reliable proof. Write them even if you also add live tests.

8. **Gate a pre-release server feature** behind a new `[Experimental(Experiments.X, UrlFormat = Experiments.UrlFormat)]` id when the feature is not yet in a released server. `src/RESPite/Shared/Experiments.cs` explains the numbering and lists the retired ids, which are never reused. The id also needs a `docs/exp/SERxxx.md` page and a root `Directory.Build.props` `NoWarn` entry. Add a `RedisFeatures` version constant (and a bool property if callers need one) for the server version that introduced the command.

9. **Record it in `docs/CommandCoverage.md`** (the coverage ledger), and in the feature's `docs/*.md` page when it is user-visible.

10. **Ask whether the command is an *atomic composition*.** Does it do in one round-trip what callers currently write a `MULTI`/`WATCH` transaction (or several queued commands) to achieve? A surprising number of new commands are exactly that: `GETDEL`, `GETEX`, `HGETDEL`, `SMOVE`, `SET ... NX/GET/IFEQ`, `SMISMEMBER`, every `M*`/variadic form. If yes, teach `TransactionAnalyzer` about it, or the people who would benefit most never find out it exists. See the section below.

## If the command replaces a transaction

`eng/StackExchange.Redis.Build/TransactionAnalyzer.cs` ships inside the package and tells consumers when a transaction they wrote is now one command. A new atomic command that isn't added there is invisible: the analyzer keeps quiet about exactly the code your command was written to replace. This is cheap to do at the time and nobody comes back for it later.

Work out which shape the command replaces, and add a row to the matching table in that file:

| The transaction it replaces | Table | Rule |
|---|---|---|
| one `AddCondition` + one write, where the command now takes that condition as an argument | `Map`, family A | SER300 |
| one `AddCondition` + one write, where a *newer* command subsumes both | `Map`, family B | SER301 |
| one `AddCondition` + one write, where the write's own return value already answers the condition | `Map`, family C | SER302 |
| two different queued commands | `MapPair` | SER303 |
| the same command queued N times, now a variadic overload | `MapVariadic` | SER304 |

The suggestion names what a caller should write instead. For a command with no `IDatabase` member that is the group method, reachable from the same database: `db.Sets.AddWithExpiryAsync(...)`.

Beyond the suggestion text, a row states as much of the following as its table has columns for:

- **The server version the *suggestion* needs** — not the one the flagged code needs. Use the same `RedisFeatures` constant the live integration test gates on, and `ServerVersion.Any` where the form predates anything realistically in service (saying "requires 2.6 or later" is noise). This is what lets a project declaring `<RedisMinServerVersion>` see only what it can act on.
- **A coverage set** — the parameter names the suggestion still carries. Anything the caller wrote that isn't in it makes the rule stay quiet, because a rewrite that silently drops an argument is worse than no suggestion: N x `StringSet(key, value, expiry)` is not `MSET`, and "helpfully" collapsing it makes the keys permanent. State names *kept*, never names dropped, so that a parameter added to an overload later fails safe. `CommandFlags` is exempt globally. Family C passes `null` meaning "everything", because it keeps the command as written and deletes only the condition.
- **Whether the same member or field has to match**, not just the same key (`Map`'s `SameMember`, `MapVariadic`'s `RequiresMember`). A condition about member `"a"` says nothing about a write to member `"b"`, and collapsing the two drops a real guard.
- **Order, where the commands are not commutative** (`MapPair`). `SET ... GET` returns the value from *before* the write; `SET` clears any TTL, so `StringSet` + `KeyExpire` is `SET ... EX` while the reverse is not. Map one direction and pin the other with a negative test.
- **Which way the keys go** (`MapVariadic`'s `ManyKeys`). `SADD` takes one key and many values, so N calls must be on the *same* key; `MSET`/`DEL` take many keys, so those must be on *different* ones. A mapping in the wrong direction suggests a command that does something else entirely.

**Write down what you decided *not* to map, and why.** The near-misses are the dangerous part and the comments in those tables are load-bearing: `ListRightPop` + `ListLeftPush` is not `LMOVE` (inside a transaction the pop's result is an unresolved `Task`, so the pushed value is a different one), N x `ListLeftPop` is not `LMPOP` (which pops from the first non-empty key, not from each). If you talk yourself out of a mapping, leave the reasoning where the next person will hit it.

Then:

- **Tests** in `tests/StackExchange.Redis.Build.Tests/` — a positive in `SER30x.cs`, and the negatives that matter in `DetectionShape.cs`. The negatives are the point: they are correct code a keener analyzer would suggest breaking, in a diagnostic shipped to every consumer. If your mapping needs the same key, the same member, a particular order, or the absence of an argument, there is a test for each, or the constraint isn't real.
- **A row in `docs/rules/SER30x.md`**, since every message links to that page for the caveats it can't carry itself.
- **A new rule ID** (rather than a row in an existing table) additionally needs a descriptor in `Diagnostics.cs` and an entry in `AnalyzerReleases.Unshipped.md`; IDs are a public contract once released, because consumers put them in `NoWarn`.

## Tests — the two layers that matter

### Reply-handler unit test (parsing in isolation)

Proves your handler turns raw RESP bytes into the right value. Add a class under `tests/StackExchange.Redis.Tests/ResultProcessorUnitTests/` (the folder keeps its v3 name) deriving `ResultProcessorUnitTest`. Feed it handcrafted RESP with `Execute(resp, handler)`, and use `ExecuteUnexpected(resp, handler)` for replies that must fail. Model it on `ResultProcessorUnitTests/Bless.cs`:

```csharp
public class Bless(ITestOutputHelper log) : ResultProcessorUnitTest(log)
{
    [Theory]
    [InlineData("*1\r\n$8\r\nNO-EVICT\r\n", BlessFlags.NoEvict)]
    [InlineData("~1\r\n$8\r\nNO-EVICT\r\n", BlessFlags.NoEvict)] // RESP3 set
    public void BlessFlags_Valid(string resp, BlessFlags expected)
        => Assert.Equal(expected, Execute(resp, Keys.BlessFlagsHandler.Instance));

    [Theory]
    [InlineData("$-1\r\n")]
    [InlineData(":1\r\n")]
    public void BlessFlags_Invalid(string resp) => ExecuteUnexpected(resp, Keys.BlessFlagsHandler.Instance);
}
```
Cover the cases that actually bite: RESP2 **and** RESP3 forms, empty aggregates, nil (`$-1`/`*-1`/`_`), older-server reply shapes, and at least one malformed reply.

### Round-trip unit test (the bytes written, and the reply parsed back; still no server)

Proves the group method **renders exactly the bytes Redis expects**, including length prefixes, option tokens and their order, and that the reply comes back as the right value. Add to `tests/StackExchange.Redis.Tests/RoundTripUnitTests/`, using the `RoundTrip` helper over a `RoundTripExecutor`, which captures each frame and answers with canned replies. Model it on `Server812GroupRoundTrip.cs`:

```csharp
[Fact]
public async Task Sets_AddWithExpiry_Single()
{
    var executor = new RoundTripExecutor(":1\r\n");
    var ctx = RoundTrip.Context(executor);

    Assert.True(await ctx.Sets.AddWithExpiryAsync("k", "m", TimeSpan.FromSeconds(15), When.NotExists));
    RoundTrip.AssertSent(executor, log, "*8\r\n$6\r\nSADDEX\r\n$1\r\nk\r\n$3\r\nMNX\r\n$2\r\nEX\r\n$2\r\n15\r\n$7\r\nMEMBERS\r\n$1\r\n1\r\n$1\r\nm\r\n");
}
```
Also check:
- every option and its absence;
- argument validation (assert it throws and that `executor.Frames` is empty, so nothing was sent);
- the command map, by passing `RoundTrip.Context(executor, commandMap)` with the command renamed or disabled;
- for keyed commands, a prefixed context, to show that keys and only keys are prefixed.

### Optional: live integration test

Only if you need to prove behaviour against a real server. These need the docker Redis topology (see `AGENTS.md → Testing topology`). An **absent** server is skipped automatically, so you don't write code for that.

What you *do* handle is **server version**: most new commands are new server features, and the test must skip as inconclusive on servers too old for them. Use `require:` when creating the connection:

```csharp
await using var conn = Create(require: RedisFeatures.v8_12_0);
var db = conn.GetDatabase();
await db.Sets.AddWithExpiryAsync(key, "m", TimeSpan.FromMinutes(1));
```
Pick the `RedisFeatures.vX_Y_Z` constant for the version that introduced the command (add one if it is new). Mark the class `[RunPerProtocol]` when the reply differs between RESP2 and RESP3.

The in-process managed server (`toys/StackExchange.Redis.Server`) only needs a handler if integration tests are meant to run against it.

## Before finishing

- `dotnet build Build.csproj -c Release /p:CI=true` — analyzers + `TreatWarningsAsErrors` must pass (this catches a missing `PublicAPI.Unshipped.txt` line).
- `dotnet test --project tests/StackExchange.Redis.Tests/StackExchange.Redis.Tests.csproj -f net10.0 --filter-class "*MyCommand*"` — your new unit tests, without any server (Microsoft.Testing.Platform filters take fully qualified names, `*` at either end).
- `dotnet test --project tests/StackExchange.Redis.Tests/StackExchange.Redis.Tests.csproj -f net10.0 --filter-class StackExchange.Redis.Tests.CommandCategoryTests` and `--filter-class StackExchange.Redis.Tests.SanityChecks` — the retry-category sweep and the repo's sanity rules.
- `dotnet test --project tests/StackExchange.Redis.Build.Tests/StackExchange.Redis.Build.Tests.csproj` — if you touched `TransactionAnalyzer`. Also needs no server, and takes seconds.
- No `IDatabase`/`IServer` member was added unless it was asked for, and no shipped signature changed.
