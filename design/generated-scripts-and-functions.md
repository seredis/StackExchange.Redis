# Generated server-side code: scripts and functions

**Exploratory notes: ideas, not decisions.** Nothing here is agreed or committed to. It sets out a shape,
the facts it rests on (checked against a real server where marked), and the questions still open. No code
yet; a spike would follow once the shape is agreed.

The idea comes from the discussion on #3364. Rather than give callers lower-level knobs for scripts (a
caller-built request frame, a caller-held hash), let them *declare* a server-side operation as a C#
method, and have a source generator write the other half:

```csharp
[RedisScript("""
    local i = tonumber(@count)
    local res
    math.randomseed(tonumber(@seed))
    while (i > 0) do
        res = redis.call('LPUSH', @key, math.random())
        i = i-1
    end
    return res
    """)]
public static partial ValueTask<long> RandomPushAsync(this SomeContext ctx,
    RedisKey key, int count, int seed, CancellationToken cancellationToken = default);
```

The caller never sees `EVAL`, `EVALSHA`, `SCRIPT LOAD`, `NOSCRIPT`, `KEYS[n]` or `ARGV[n]`, and the
generated code can do things a hand-written call can't, such as hashing at build time.

---

## 1. Goals and non-goals

**Goals**

- One declaration gives a strongly-typed method that is correct by construction: argument order, key/arg
  split, `numkeys`, routing, read-only command choice and reply parsing are all derived, not hand-written.
- Parameters bound **by name**, checked at build time: an unknown or unused name is a build error.
- The send path does no more work than a hand-written `EVALSHA`: no argument arrays, hash computed at build
  time, no per-call allocation beyond what the frame itself needs.
- Keys always go through the same path as every other command (`AppendFormatted(RedisKey)`), so the
  key prefix, cluster slot and **client-side-cache key marks** are right automatically. That last one is
  the reason not to allow caller-built frames (see #3364): a frame whose key marks are wrong doesn't fail,
  it silently leaves stale cache entries.
- **The same declaration model for every kind of server-side code.** Scripts and functions differ only in
  how the code gets onto the server and what the call is named; the binding and calling half should be
  shared, so that anything else of the same shape later (see §9) is a new provisioning strategy, not a
  new feature.

**Non-goals**

- Parsing or validating Lua beyond what binding needs (§4). The server compiles it; we report its errors.
- Replacing the string-based `Scripts.EvaluateAsync`. That stays for dynamic scripts.
- Managing server-side code outside the generated methods (a "functions admin" API is a separate topic).

## 2. Two halves: the call, and provisioning

Every variant has the same **call shape**:

> a named callable · its keys (which route the command) · its other arguments · whether it is read-only
> · how to read the reply

What differs is **provisioning**, i.e. how the code comes to exist on the server, and what the call command
is:

| | Provisioned by | Called by | Missing on the server | Persistence |
|---|---|---|---|---|
| Script | `SCRIPT LOAD <body>` (or `EVAL <body>`) | `EVALSHA <sha> numkeys keys... args...` / `EVALSHA_RO` | `NOSCRIPT ...` | none: lost on restart, `SCRIPT FLUSH` |
| Function | `FUNCTION LOAD [REPLACE] <library>` | `FCALL <name> numkeys keys... args...` / `FCALL_RO` | `ERR Function not found` | persisted (AOF), replicated to replicas, **not** propagated across cluster shards |

So the generator should be two layers:

1. **Binding** (shared): read the method signature, bind parameters to keys/args by name, rewrite the body,
   pick the reply handler, emit the method body that renders `<call> <id> numkeys keys... args...`.
2. **Provisioning** (per kind): what `<call>` and `<id>` are, what the provisioning payload is, and how a
   "missing" error is recognised and repaired.

Function libraries already name their engine in the payload (`#!lua name=mylib`); the server docs say only
that "currently, `<engine name>` must be `lua`". So the provisioning layer is keyed by kind and engine, not
hard-wired to Lua.

## 3. Declaration

```csharp
// a script: provisioned by its body, called by its hash
[RedisScript("<lua>", ReadOnly = true)]
public static partial ValueTask<long> CountAsync(this SomeContext ctx, RedisKey key, CancellationToken cancellationToken = default);

// a function: provisioned by its library, called by its name
[RedisFunction("mylib", "<lua>", Flags = RedisFunctionFlags.NoWrites)]
public static partial ValueTask<long> CountFnAsync(this SomeContext ctx, RedisKey key, CancellationToken cancellationToken = default);
```

- **The target type is specific, not generic** (`SomeContext`, not `<T> where T : IRespKeyspaceTarget`): an
  `IRespKeyspaceTarget`, or something convertible to one. The aim is for the method to show up in one
  chosen place, not on every target.
- **`ValueTask` / `ValueTask<T>`**, matching the rest of the v4 surface. Sync callers use the existing
  blocking-context mechanism rather than a generated twin.
- **`CancellationToken` is optional on the generated public method**, following the public surface's
  convention, but always passed through internally.
- **Read-only** is a named argument on the attribute (`ReadOnly = true` for scripts; `NoWrites` among the
  function flags), not `System.ComponentModel.ReadOnlyAttribute`, which is about designers and property
  grids. It selects `EVALSHA_RO` / `FCALL_RO`, and the read-only retry category, exactly as
  `Scripts.EvaluateReadOnlyAsync` does today (including the command-map fallback in `ForReadOnlyScript`).

## 4. Binding by name

**`@name` in the body refers to the parameter `name`.** `@` is not a token in Lua, so outside string literals
and comments an `@identifier` can't be anything else. The generator needs a minimal lexer, not a parser: it must
skip

- short strings `'...'` and `"..."`, with backslash escapes;
- long strings `[[...]]`, `[==[...]==]` (any level);
- comments `--...` and long comments `--[[...]]` / `--[==[...]==]`.

Everything else is copied through; `@name` is rewritten. The rewrite is done at build time, so the hash of the
rewritten body is a compile-time constant.

**Which parameters are keys.** A `RedisKey` parameter is a key: it goes into `KEYS`, routes the command and is
marked for cache invalidation. Everything else is an argument. A parameter of another type that is really a key
(`string`, `byte[]`) is marked with an attribute, for example `[RedisKey] string name`, and converted.

**Rewrite target.** For a fixed parameter list the positions are constants: the *i*-th key is `KEYS[i]` and the
*j*-th argument is `ARGV[j]`, so `@key` becomes `KEYS[1]`, and so on.

**Variable-length lists**, which is the main thing that keeps this from being "simple scripts only": allow at most
one key list (`ReadOnlySpan<RedisKey>` / `RedisKey[]`) and one argument list, each **after** the fixed parameters of
its kind. Fixed positions then stay constant, and the list starts at a known offset. In the body, `@keys` (a list)
would need to be a Lua value, not an index expression, so the generator adds a prologue line,
`local __keys = { unpack(KEYS, 2) }` (`table.unpack` vs `unpack`: the server's Lua is 5.1, so `unpack`), and
rewrites `@keys` to `__keys`. Fixed parameters don't need a prologue. Open: whether list parameters should allow
`params`.

**Diagnostics** (build errors unless noted):

| Case | Example |
|---|---|
| `@name` with no such parameter | `@cuont` |
| parameter never referenced | `int seed` with no `@seed`, which is an error because it almost always means a typo |
| more than one key list, or a list before a fixed parameter of the same kind | |
| unterminated string or long bracket | the lexer can't tell code from text, so it refuses rather than guesses |
| `[RedisKey]` on a type that can't be a key | |
| body is not a constant | the attribute argument must be a compile-time string |
| a script that references `KEYS`/`ARGV` directly *and* uses `@names` (warning) | mixing makes the positions the reader sees wrong |

**Functions use the same body text.** A function's callback receives its keys and arguments as parameters, and
`KEYS`/`ARGV` are not available as globals in functions. But naming the callback's parameters `KEYS` and `ARGV`
makes the same body text work unchanged:

```lua
#!lua name=mylib
redis.register_function{function_name='count', callback=function(KEYS, ARGV) <rewritten body> end, flags={'no-writes'}}
```

Checked against Redis 8.12: a callback declared `function(KEYS, ARGV)` sees `KEYS[1]`, `ARGV[1]`, `#KEYS` and
`#ARGV` as expected. So binding and rewriting are identical for both kinds; only the wrapping differs.

## 5. What the generator emits

For each method:

- a **static descriptor** holding what is constant: the rewritten body or library payload, the call id (the SHA1
  hex for a script, the function name for a function), the read-only flag, and a lazily-rendered provisioning
  frame (the cached `SCRIPT LOAD` frame, much as `RespScriptCache` holds one today);
- the **method body**: build `<call> <id> numkeys`, append each key with `AppendFormatted(RedisKey)` and each
  argument with the matching `AppendFormatted` overload, then hand the frame and descriptor to a runtime entry
  point that sends it.

```csharp
public static partial ValueTask<long> RandomPushAsync(this SomeContext ctx, RedisKey key, int count, int seed, CancellationToken cancellationToken)
{
    var context = ctx.Context;
    var frame = __RandomPush.Begin(context, keyCount: 1, argCount: 2); // EVALSHA <sha> 1
    frame.AppendFormatted(key);
    frame.AppendFormatted(count);
    frame.AppendFormatted(seed);
    return __RandomPush.SendAsync(context, ref frame, RespHandlers.Int64, cancellationToken);
}
```

No argument arrays at any point. That depends on the repair being able to work from the rendered frame rather
than from the caller's arguments, which is what #3398 does for `Scripts.EvaluateAsync`: on `NOSCRIPT`, the
`EVAL` is re-rendered from the arguments of the `EVALSHA` frame already sent. The same mechanism serves generated
calls, so the generated method never captures its parameters.

**The runtime entry point is new public API**, because generated code lives in the consumer's assembly.
Something like a public `RespScript` / `RespFunction` descriptor type plus a send method on `RespScripts`, taking
the descriptor and a builder. It needs to be usable by hand too, rather than `EditorBrowsable(Never)` scaffolding,
and it is the main API-review surface of this work. It reuses what exists internally: the per-endpoint
`ScriptLoadGate`, the preamble pairing, `ForReadOnlyScript`, and the frame-based repair.

**Reply type to handler**, by `T` in `ValueTask<T>`:

| `T` | Handler |
|---|---|
| (none, `ValueTask`) | `RespHandlers.Success` |
| `long`, `long?` | `Int64`, `NullableInt64` |
| `double` | `Double` |
| `bool` | `Boolean` |
| `string?` | `String` |
| `RedisValue` | `Value` |
| `RespResult` | `Result` (the caller reads it, and owns disposal) |
| `RedisResult` | the internal `RedisResultHandler`, which would need exposing; or don't support it |

Anything else is a build error that lists the supported types, unless and until there's a way to name a
user-supplied `IRespHandler<T>` on the attribute.

## 6. Provisioning: scripts

As today, with the hash now known at build time:

- First call per endpoint: `SCRIPT LOAD` paired ahead of `EVALSHA`. After that, the endpoint's belief
  (`IsScriptLoaded`, reset when the server's `RunId` changes) skips it.
- `NOSCRIPT` (flush, restart, failover to a node that never saw the load): the belief is dropped and the call is
  re-sent as `EVAL <body>` built from the sent frame (#3398).
- Inside a transaction or batch, the body is sent as `EVAL`, exactly as now, because a paired preamble would
  shift the `EXEC` results.
- `CommandFlags.NoScriptCache`, or a command map without `SCRIPT`, means `EVAL` every time.

## 7. Provisioning: functions

Facts (from the server docs, and checked against Redis 8.12 where marked):

- `FUNCTION LOAD [REPLACE] <payload>`; the payload starts `#!lua name=<library>`. A library is loaded and replaced
  **as a whole**: selective updates of its functions aren't allowed.
- Loading a library that already exists without `REPLACE` fails: `ERR Library 'probe' already exists` (8.12).
- **Function names are global across libraries**: loading a second library that defines an existing name fails,
  even with `REPLACE`, with `ERR Function probe_get already exists` (8.12).
- Calling a function that isn't loaded: `ERR Function not found` (8.12). This is a plain `ERR`, so it needs
  recognising by message, and a new `RedisErrorKind` (say `FunctionNotFound`) if we want to classify it.
- `FCALL_RO` on a function without `no-writes`: `ERR Can not execute a script with write flag using *_ro
  command.` (8.12).
- Functions are persisted (AOF) and replicated to replicas, but **not propagated across cluster shards**: each
  primary needs its own load.
- Redis 7.0 or later.

**Grouping.** Every `[RedisFunction]` in a compilation with the same library name is generated into **one**
library payload, since that's the unit the server loads. Each method contributes one `register_function`
entry. Diagnostics: two methods with the same function name; a library split across inconsistent attributes.

**Flags.** A `[Flags] enum RedisFunctionFlags { None, NoWrites, AllowOom, AllowStale, NoCluster, AllowCrossSlotKeys }`,
mapped to the server's flag names. `NoWrites` also selects `FCALL_RO`.

**Loading strategy.** Lazy, like scripts: send `FCALL`, and on `ERR Function not found`, load the library on
the node that answered, then retry. The difference from scripts: a function call can't be repaired by sending the
body inline (there's no `EVAL` equivalent), so the repair is load-then-retry, two round trips, once per primary.

- Cluster: the call already went to the right shard's primary, so loading there is exactly the per-shard load
  the docs ask for.
- `FCALL_RO` served by a **replica**: a replica can't take `FUNCTION LOAD`. The load has to go to its primary and
  replicate down, so the retry may race replication. Options: retry the call against the primary; or wait for
  replication (`WAIT`); or treat "not found on a replica" as "go to the primary this once". Open.
- A per-endpoint belief, as for scripts, so a known-loaded library skips nothing at all (there's no preamble to
  skip; the belief only matters for deciding whether a "not found" is surprising).
- An explicit, eager "provision now" entry point (load on every primary) is worth having for deployment
  scripts, but isn't the default.

**Versioning: the hard part.** Functions persist and are shared by every client of the server, so two
deployed versions of an application can disagree about a library's contents.

- *Replace in place* (`FUNCTION LOAD REPLACE`, library and function names as declared): simple, and the names are
  readable in `FUNCTION LIST`. But during a rolling deploy, old and new instances keep replacing each other's
  library, and an old instance can call a new function with old arguments.
- *Content-addressed* (library and function names suffixed with a short hash of the library payload, such as
  `mylib_3f2a9c1e` and `count_3f2a9c1e`): versions coexist safely, and the generated code only ever calls its
  own. But every version persists until somebody deletes it, and `FUNCTION LIST` fills up.
- Possibly both, chosen on the attribute (`Versioning = Replace | ContentHash`), with content hash as the default
  and an explicit cleanup call that deletes `mylib_*` libraries other than the current one, opt-in only, since
  it is a destructive server-wide operation.

This needs a decision before any code.

**Transactions.** `FCALL` inside `MULTI` works if the function exists; the load-and-retry repair can't run inside
a transaction (the same constraint that makes scripts send `EVAL` there). So inside a transaction a missing
function is an error, unless the library is provisioned first. Document it, or have the transaction pre-check.

## 8. Lexer and rewriting: where it lives

The generator already ships to consumers (`eng/StackExchange.Redis.Build` is packed into `analyzers/dotnet/cs`),
and `RespFragmentGenerator` is the precedent for a consumer-facing generator that emits code against public
protocol types. The Lua lexer is small and self-contained, so it belongs in that project with its own unit tests
(strings, long brackets of every level, comments, `@` inside each, unterminated forms).

## 9. Further engines

Keeping provisioning separate from binding (§2) means another engine of the same shape ("load named code, call
it by name with keys and arguments") is a new provisioning strategy plus whatever the payload header needs. The
binding, keys, routing, reply handling and generated method shape stay as they are. That's the main argument
for doing the split now, while there are two cases to generalise from, rather than adding a second case to code
written for one.

## 10. Open questions

1. Versioning for functions: replace, content-hash, or both (§7)?
2. Read-only function calls served by replicas: how to provision (§7)?
3. The public runtime surface (§5): shape and naming of the descriptor types and the send method. Should
   `RespScript` also be a supported way to call a script by hand?
4. Variable-length lists (§4): is one key list plus one argument list enough? `params`?
5. `RedisResult` as a supported reply type, or `RespResult` only?
6. Unused parameter as error vs warning.
7. Should `Scripts.EvaluateAsync(string, ...)` move onto the same descriptor internally, so there is one path?

## 11. Suggested spike order

1. The Lua lexer and `@name` rewrite, with tests. No runtime dependency, and it settles §4.
2. The runtime descriptor and send path for scripts, reusing the existing gate and #3398's repair, called by hand.
3. The generator for `[RedisScript]`, against step 2.
4. Functions: descriptor, `FunctionNotFound` classification, load-and-retry, grouping into libraries. After §7's
   versioning decision.
