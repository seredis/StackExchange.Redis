# Generated server-side code: scripts and functions

**Exploratory notes: ideas, not decisions.** Nothing here is agreed or committed to. It sets out a shape,
the facts it rests on (checked against a real server where marked), and the questions still open. Scripts
(§4, §5 and the lexer and resolver of §8) are implemented on branch `marc/lua-free-names-spike` (#3574), as an
experimental API behind `SER105`; §11 records what that settled. Functions (§7) have no code yet.

The idea comes from the discussion on #3364. Rather than give callers lower-level knobs for scripts (a
caller-built request frame, a caller-held hash), let them *declare* a server-side operation as a C#
method, and have a source generator write the other half:

```csharp
[RedisScript("""
    local i = count
    local res
    math.randomseed(seed)
    while (i > 0) do
        res = redis.call('LPUSH', key, math.random())
        i = i-1
    end
    return res
    """)]
public static partial ValueTask<long> RandomPushAsync(this SomeContext ctx,
    RedisKey key, int count, int seed, CancellationToken cancellationToken = default);
```

The caller never sees `EVAL`, `EVALSHA`, `SCRIPT LOAD`, `NOSCRIPT`, `KEYS[n]` or `ARGV[n]`, and the
generated code can do things a hand-written call can't, such as hashing at build time.

The body is **plain Lua**: `count`, `seed` and `key` are ordinary free variables that the generator binds to the
method's parameters. There is no `@` syntax; the script can be pasted into `redis-cli` or a Lua linter as it is,
given the bindings.

---

## 1. Goals and non-goals

**Goals**

- One declaration gives a strongly-typed method that is correct by construction: argument order, key/arg
  split, `numkeys`, routing, read-only command choice and reply parsing are all derived, not hand-written.
- Script parameters bound **by name, in plain Lua**, checked at build time: a parameter the body never reads, or
  one the body redeclares, is a build error, and a free name that is neither a parameter nor a known global is a
  warning.
- The send path does no more work than a hand-written `EVALSHA`: no argument arrays, hash computed at build
  time, no per-call allocation beyond what the frame itself needs.
- Keys always go through the same path as every other command (`AppendFormatted(RedisKey)`), so the
  key prefix, cluster slot and **client-side-cache key marks** are right automatically. That last one is
  the reason not to allow caller-built frames (see #3364): a frame whose key marks are wrong doesn't fail,
  it silently leaves stale cache entries.
- **The same declaration model for every kind of server-side code.** Scripts and functions differ only in
  how the code gets onto the server and what the call is named; the binding and calling half should be
  shared, so that anything else of the same shape later (see §10) is a new kind, not a
  new feature.

**Non-goals**

- Understanding Lua beyond its grammar (§4): a walk of the Lua 5.1 grammar that finds scopes and free names, with no
  expression tree and no type checking. Because the walk follows the grammar, it reports syntax errors too, and
  matches `luac5.1` on them (§8); the server still compiles the body, and its errors are reported as now.
- Replacing the string-based `Scripts.EvaluateAsync`. That stays for dynamic scripts.
- Managing server-side code outside the generated methods (a "functions admin" API is a separate topic).

## 2. Two halves: the call, and provisioning

Every variant has the same **call shape**:

> a named callable · its keys (which route the command) · its other arguments · whether it is read-only
> · how to read the reply

What differs is **who provisions the code**, and what the call command is:

| | Provisioned by | Called by | Missing on the server | Persistence |
|---|---|---|---|---|
| Script | **the client**, on demand: `SCRIPT LOAD <body>` (or `EVAL <body>`) | `EVALSHA <sha> numkeys keys... args...` / `EVALSHA_RO` | `NOSCRIPT ...`, repaired by the client | none: lost on restart, `SCRIPT FLUSH` |
| Function | **whoever deploys the server**: `FUNCTION LOAD`, outside the execution pipeline | `FCALL <name> numkeys keys... args...` / `FCALL_RO` | `ERR Function not found`, reported, not repaired | persisted (AOF), replicated to replicas, **not** propagated across cluster shards |

So the generator has two layers:

1. **Binding** (shared): read the method signature, bind parameters to keys and arguments, pick the reply
   handler, and emit the method body that renders `<call> <id> numkeys keys... args...`.
2. **Kind** (per kind): what `<call>` and `<id>` are, and what happens when the server doesn't have the code.
   For a script the client can always repair that, because it holds the body. For a function it can't and
   shouldn't (§7), so the function is an **opaque name**.

That makes "an opaque named callable with keys and arguments" the general case, and scripts the one kind the
client also provisions. Anything else of the same shape (function libraries already name their engine,
`#!lua name=mylib`, and the server docs say only that "currently, `<engine name>` must be `lua`") is a new kind
at most, and needs nothing from the binding layer.

## 3. Declaration

```csharp
// a script: provisioned by its body, called by its hash
[RedisScript("<lua>", Retry = CommandFlags.CommandRetryReadOnly)]
public static partial ValueTask<long> CountAsync(this SomeContext ctx, RedisKey key, CancellationToken cancellationToken = default);

// a function: an opaque name, deployed by someone else; no body
[RedisFunction("count", Retry = CommandFlags.CommandRetryReadOnly)]
public static partial ValueTask<long> CountFnAsync(this SomeContext ctx, RedisKey key, long max, CancellationToken cancellationToken = default);
```

- **The target type is specific, not generic** (`SomeContext`, not `<T> where T : IRespKeyspaceTarget`): an
  `IRespKeyspaceTarget`, or something convertible to one. The aim is for the method to show up in one
  chosen place, not on every target.
- **`ValueTask` / `ValueTask<T>`**, matching the rest of the v4 surface. Sync callers use the existing
  blocking-context mechanism rather than a generated twin.
- **`CancellationToken` is optional on the generated public method**, following the public surface's
  convention, but always passed through internally.
- **`CommandFlags` and `CancellationToken` parameters are recognised by type, not bound.** At most one of each, last,
  in the usual order. They never become `KEYS`/`ARGV` entries and are exempt from the "unused parameter" check (§4).
  Replica flags (`PreferReplica`, `DemandReplica`) need a read-only declaration (below): a non-read-only script
  can't go to a replica, and is refused as usual.
- **The reply handler is chosen by the return type** (§5), or named on the attribute,
  `[RedisScript("<lua>", Handler = typeof(MyHandler))]`, where `MyHandler` implements `IRespHandler<T>` for the
  method's `ValueTask<T>`. A mismatched `T` is a build error. The handler is not a parameter: it is fixed by the
  declaration, like the body.
- **What it does is a retry category** on the attribute (`Retry = CommandFlags.CommandRetry...`), rather than a
  `ReadOnly` flag. Read-only is one rung of it: `CommandRetryReadOnly` selects `EVALSHA_RO` / `FCALL_RO`, exactly
  as `Scripts.EvaluateReadOnlyAsync` does today (including the command-map fallback in `ForReadOnlyScript`). The
  write rungs say what a retry policy may replay: `WriteChecked`, `WriteLastWins`, `WriteAccumulating` (the default,
  as for `EVAL`) or `Never`. The generated method applies it with `flags.WithRetryCategory(...)`, so a caller's own
  category still wins. The build accepts exactly one of those five, with no other flags; `Always`, `Connection`
  and `ServerAdmin` promise more than a script can. Rungs are values, not bits, so a combination that happens to
  equal a valid rung (`ReadOnly | WriteChecked` is `WriteChecked`) can't be told apart. For a function, read-only
  is a promise the server checks: `FCALL_RO` against a function deployed without `no-writes` fails with an explicit
  error (§7), so a wrong promise is caught, not acted on.

## 4. Binding

**Functions bind positionally**, because there's no body to name things in: the `RedisKey` (or `[RedisKey]`)
parameters, in declaration order, are the keys; the rest, in order, are the arguments. Nothing at build time can
check that against the deployed function; a mismatch shows up when it runs, as with any stored-procedure client.
The variable-length list rules below apply to functions too. Everything else in this section is about scripts.

**For scripts, a parameter is a free variable of the same name.** The body is plain Lua 5.1, the version both
Redis and Valkey embed. A name the body reads without declaring it (no `local`, not a function parameter, not a
loop variable) is *free*; a free name that matches a method parameter is that parameter. The generator binds it by
adding a local at the start of the body:

```lua
local key=KEYS[1]; local count=tonumber(ARGV[1]); local seed=tonumber(ARGV[2]); local i = count
```

That is, the bindings go **on the body's first line, with no newline after them**, so the line numbers in the
server's error messages (`user_script:2: ...`) still match the declaration. If the body starts with a `#!lua`
shebang, the bindings go at the start of line 2 instead: the shebang must be line 1, and anything before it is a
compile error (both checked against Redis 7.4).

**Each binding ends with `;`.** Without it, a body whose first statement starts with `(` is read as a call on the
last binding's value: `local key=KEYS[1] (f)()` calls `KEYS[1]`. Lua 5.1 only reports that ambiguity when the `(` is
on a later line, and keeping the bindings on line 1 removes the line break that would have caught it (checked on
Redis 7.4 and 8.12, and Valkey 8: without the `;` the script fails, with it it runs).

Binding at the start is safe for the replication rules. `redis.replicate_commands()` (Redis 3.2 to 4.x, where
effects replication was opt-in) must run before the script's first *write*, not on its first line: checked on 3.2
and 4.0, a read before it is fine, and only a write before it makes it return `false` (silently, with verbatim
replication). The bindings make no `redis.call` at all. On 5.0 and later effects replication is the default, and
on 7.x the call is a no-op that returns `true`.

**Why plain Lua rather than `@name`.** An earlier draft rewrote `@name` tokens, because `@` isn't Lua and a lexer
alone can find them. But a body full of `@name` isn't Lua: editors, linters and `redis-cli` can't take it as it is,
and the reader has to know a dialect. Free-name binding costs a parse (below) instead of a lexer, and
buys more than validity: a free name that is neither a parameter nor a global is almost certainly a typo, which
`@name` could never report. Since everything happens at build time, there are no runtime surprises either way: a
body that still contains `@name` is reported, with a code fix that removes the `@` (§4, diagnostics). The
runtime `LuaScript.Prepare` keeps its `@name` syntax unchanged for existing callers.

**How free names are found.** Tokens first (the lexer, §8), then a recursive-descent walk of the Lua 5.1 grammar
(as `lparser.c` has it) that keeps a stack of active locals and builds no tree. Tokens plus a scope stack aren't
enough on their own, because where a local comes into scope depends on where its statement ends, and only parsing
the expressions says that: in `local x = y z = 1` the `z = 1` is a second statement, with `x` in scope. Operator
precedence doesn't affect which names an expression contains, so expressions are parsed flat. The rules that
matter, all standard Lua 5.1 scoping:

- `local x = x`: the right-hand `x` is the outer one; a local is visible only after its statement. Likewise
  `local a, b = b, a`.
- `local function f` is visible inside its own body; `local f = function` is not.
- In `repeat ... until cond`, `cond` sees the loop body's locals.
- A `for` loop's variables are scoped to its body; its limits and iterator expressions are evaluated outside it.
- Not variables: a name after `.` or `:`, and a key in a table constructor (`{abc = 1}`). But `{[abc] = 1}`,
  `t[abc]` and `abc.x` all read `abc`.
- `...` is not a name.
- Two locals nobody writes: `self`, in a method declared `function a:b()`, and `arg`, in any function that takes
  `...` (`LUA_COMPAT_VARARG`, on in 5.1's default build and in Redis's). Outside such a function, `arg` is free.

This has an exact oracle for tests: `luac5.1 -l` lists every free-variable access as a `GETGLOBAL` / `SETGLOBAL`
instruction, so the resolver can be checked against real Lua over a corpus (§8).

**Which parameters are keys.** A `RedisKey` parameter is a key: it goes into `KEYS`, routes the command and is
marked for cache invalidation. Everything else is an argument. A parameter of another type that is really a key
(`string`, `byte[]`) is marked with an attribute, for example `[RedisKey] string name`, and converted.

**Binding target.** For a fixed parameter list the positions are constants: the *i*-th key is `KEYS[i]` and the
*j*-th argument is `ARGV[j]`. Each binding converts by the parameter's C# type, so the body sees a Lua value of the
matching kind, not a string it must remember to convert:

| C# type | Binding |
|---|---|
| `RedisKey` (or `[RedisKey]`) | `local key=KEYS[i]` |
| `string`, `RedisValue`, `byte[]` | `local v=ARGV[j]` |
| integer types, `double`, `float` | `local n=tonumber(ARGV[j])` (Lua 5.1 numbers are doubles: exact only up to 2^53) |
| `bool` | `local b=ARGV[j]=='1'` |

A body that needs the original text of a number can declare the parameter as `string`, or `RedisValue`, instead.

### Lists

Without lists this really is "simple scripts only": batch reads, multi-key checks, and "apply these N values"
all need them.

**On the C# side**, a list parameter is anything with a count known before rendering: `ReadOnlySpan<T>`, `T[]`,
`IReadOnlyList<T>` / `IReadOnlyCollection<T>`. The count is needed up front for `numkeys` and the frame header.
A bare `IEnumerable<T>` is not accepted (a diagnostic says to materialise it), because enumerating twice or
buffering silently are both wrong defaults. **Spans work even though the method returns a `ValueTask`**,
because the generated method isn't `async`: it renders the frame synchronously and returns the send's task. That
only holds because nothing captures the arguments for later; the `NOSCRIPT` repair works from the sent frame
(#3398), not from the parameters.

- `ReadOnlySpan<RedisKey>` (or a `[RedisKey]`-marked list of `string` / `byte[]`) contributes keys: each element is
  appended with `AppendFormatted(RedisKey)`, so every one is prefixed, slot-folded and marked for cache invalidation.
  In a cluster they must all hash to one slot, as for any multi-key command; the existing routing reports a
  cross-slot request before it is sent.
- Any other element type contributes arguments, each formatted as a scalar parameter of that type would be.
- **Pair types flatten**: `ReadOnlySpan<HashEntry>`, `ReadOnlySpan<SortedSetEntry>`, or a span of a 2-tuple each
  contribute two arguments per element, in declaration order (name then value, element then score). The script
  sees a flat list.
- An empty list is fine: zero elements, and `numkeys` counts only what was sent. A script with no keys at all
  routes to any primary (or any node, when read-only), as `EVAL` does today.

**On the Lua side**, the problem is that `KEYS` and `ARGV` are flat. A list has to become something the body can
iterate, without the body knowing where it starts. A list parameter binds to a local table of its own name, built
by the bindings (shown on separate lines here for reading; generated, they share the first line):

```lua
local items={} for __i=3,#ARGV do items[#items+1]=ARGV[__i] end
-- the body then reads naturally
for _, v in ipairs(items) do ... end
local n = #items
```

A loop, not `{ unpack(ARGV, 3) }`. `unpack` pushes every element onto the Lua stack, and on Redis 8.12
`return #{unpack(ARGV, 2)}` fails with `too many results to unpack` somewhere between 100 and 8,000 elements,
where the loop copied 49,999 elements without complaint (checked). The bindings are part of the rewritten body, so
it is in the hash; it costs a copy proportional to the list, in a script that is about to touch every element
anyway.

**The list rule.** At most **one key list and one value list**, and each must be the **last parameter of its kind**
(the key list after every scalar key, the value list after every scalar value). Anything else is a build error.
So with keys `a, b` and then a key list, the list is `KEYS[3..#KEYS]`, and every position, including where each
list starts, is a constant known at build time. Nothing hidden is added to the command: `KEYS` and `ARGV` hold
exactly what the method declared, which is also what `MONITOR` and the slow log show.

An earlier draft allowed any number of lists in any order, sending each list's length as an extra leading
argument. That's dropped: it put values in `ARGV` the caller never wrote, and it couldn't work for functions (below)
at all. A declaration that genuinely needs two lists of one kind can declare the lengths as ordinary parameters and
slice for itself.

**Not proposed: encoding a list into one argument** (`cjson.encode` on our side, `cjson.decode(items)` in the
script). It can't work for keys, which have to be real keys to route and to be invalidated, and for arguments it
adds an encoding step for no gain over the flat form. A caller who wants structured data can pass a JSON string
explicitly.

**Functions** follow the same list rule, which is what makes lists usable there: because each list is last of its
kind, the function knows where it starts (`for i = nFixedKeys + 1, #keys do ...`) without being told. What
functions can't have is bindings. The body isn't ours (the function is deployed separately, and we only call it
with `FCALL`), so there is no first line to add locals to: no names are checked, nothing is converted, and the
function receives strings, as it would from any client. If the library is ever generated from C# too (§7's aside),
the bindings can go inside the callback, `function(KEYS, ARGV) <bindings> <body> end`, but only for functions we
provision ourselves.

`params` on the last list parameter: probably yes, for `params ReadOnlySpan<T>` (C# 13), since it reads well at
call sites (`SumAsync(key, 1, 2, 3)`). Open.

**Diagnostics** (build errors unless noted):

| Case | Example |
|---|---|
| parameter never read as a free name | `int seed` with no free `seed`, which is an error because it almost always means a typo. A parameter that is only ever assigned (`seed = 1`) counts as never read: its value is lost |
| parameter redeclared in the body | `local seed = 1`, a function parameter or a loop variable named `seed`. Shadowing is legal Lua, but then whether a given `seed` means the parameter depends on where it sits, which nobody reading the body will see |
| parameter named after a Lua or Redis global | `redis`, `KEYS`, `ARGV`, `cjson`, `tonumber`, ... |
| free name that is neither a parameter nor a known global (warning) | `cuont`. A warning, not an error, because the set of globals varies a little by server and version (`bit`, `struct`, `cmsgpack`, Valkey additions). The list should be taken from a real server, not from Lua's standard library: on Redis 7.4 and 8.12, `print` doesn't exist, while `load` and `loadstring` do |
| assignment to a free name that isn't a parameter (warning) | `total = 1` without `local`. Redis refuses to create a global at run time, so this fails when it runs |
| `@name` in the body | the old syntax; a code fix removes the `@`. `@` isn't Lua, so the server would reject it anyway |
| a list parameter of a type without a known count | `IEnumerable<RedisKey>`: materialise it first |
| more than one list of the same kind, or a list that isn't last of its kind | the list rule: positions must be constants |
| a Lua syntax error | anything `luac5.1` would refuse, reported at the same line (§8): an unterminated string, an unbalanced block, a malformed number, `break` outside a loop, a call whose `(` starts a new line, and so on. The server would refuse the body anyway; this reports it at build time, against the declaration |
| `[RedisKey]` on a type that can't be a key | |
| body is not a constant | the attribute argument must be a compile-time string |
| a script that reads `KEYS`/`ARGV` directly *and* has bound parameters (warning) | mixing makes the positions the reader sees wrong |

An aside, in case generating function libraries is ever wanted as tooling (§7): a function's callback
receives its keys and arguments as parameters, and `KEYS`/`ARGV` are not available as globals in functions, but
declaring the callback as `function(KEYS, ARGV)` lets a script body run unchanged as a function. Checked against
Redis 8.12: such a callback sees `KEYS[1]`, `ARGV[1]`, `#KEYS` and `#ARGV` as expected.

## 5. What the generator emits

For each method:

- a **static descriptor** holding what is constant: the call id (the SHA1 hex for a script, the function name
  for a function) and the read-only flag; and, for a script only, the rewritten body and a lazily-rendered
  `SCRIPT LOAD` frame (much as `RedisScriptCache` holds one today);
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
Something like a public `RedisScript` / `RedisFunction` descriptor type plus a send method on `RedisScripts`, taking
the descriptor and a builder. It needs to be usable by hand too, rather than `EditorBrowsable(Never)` scaffolding,
and it is the main API-review surface of this work. It reuses what exists internally: the per-endpoint
`ScriptLoadGate`, the preamble pairing, `ForReadOnlyScript`, and the frame-based repair.

**Reply types.** What arrives depends on more than the script's `return`. Checked on Redis 7.4 with raw RESP
bytes; `RespProtocolTests.CheckLuaResult` already pins most of this as an integration test, and should be the
matrix the typed handlers are tested against too:

| The script returns | RESP2 connection | RESP3 connection |
|---|---|---|
| a Lua number, e.g. `1.9` | `:1`, **truncated** | `:1`, truncated |
| `true` | `:1` | `:1`; `#t` after `redis.setresp(3)` |
| `false` | **nil**; `:0` after `redis.setresp(3)` | nil; `#f` after `redis.setresp(3)` |
| `nil` | nil | nil |
| `{1, 'a', nil, 4}` | a 2-element array: a `nil` ends a Lua array | same |
| `{map={...}}`, `{set={...}}`, `{double=...}` | flat array, array, bulk string | `%`, `~`, `,` |
| `{big_number=...}`, `{verbatim_string=...}` | bulk string | `(`, `=` (with its `txt:` prefix) |
| a `redis.call` reply passed through (`HGETALL`, `ZSCORE`) | its RESP2 shape | its RESP2 shape, unless the script called `redis.setresp(3)`: then a `%` map, a `,` double |
| `{err=...}` / `{ok=...}` | error / simple string | same |

So two things decide the wire type, independently: the connection's protocol (for the `{map=}`-style annotations)
and the script's own `redis.setresp(3)` (for booleans and pass-through replies). The traps worth documenting:
doubles must be returned as strings or `{double=...}`, never as Lua numbers; `false` is nil unless `setresp(3)`;
a `nil` inside an array silently truncates it; and `{set={'a'}}` is a set containing `1`, because set members are
the table's *keys* (`{set={a=true}}`).

**The shapes the generator handles**, by `T` in `ValueTask<T>`; each handler accepts every wire form the table can
produce for it:

| Shape | `T` | Accepts |
|---|---|---|
| none | `ValueTask` | anything that isn't an error |
| primitive | `long`, `int`, `double`, `bool`, `string`, `RedisValue`, `byte[]`, `BigInteger`, nullables | `double`: integer, bulk, `,`. `bool`: `:0`/`:1`, `#t`/`#f`, nil as `false`. `string`: bulk, simple, verbatim (prefix stripped), big number. Nil to `null` for nullable and reference types |
| horizontal | a value tuple, or a type with one positional constructor | an array, read by position, each element converted as its primitive. A `nil` truncates a Lua array, so only **trailing** elements may be nullable, and a missing trailing element reads as `null`; anything else is a reply-shape error |
| vertical | `T[]`, `List<T>`, `ReadOnlyLease<T>` (and the others the library already returns) | an array or a set, each element converted as its primitive, or as a horizontal shape (a list of tuples, from an array of arrays) |
| pairs | `Dictionary<K,V>`, `KeyValuePair<K,V>[]` / lease | a flat array of pairs or a map, as the existing hash handlers already accept |
| anything else | `RedisResult`, or a named `Handler =` (§3) | |

Possible later, but not the default because it only works on RESP3: binding a record's properties **by name**
from a `{map=...}` reply.

**The shape handlers should be usable without the generator.** A hand-written `SendAsync<(long, string)>(...)`
benefits from them exactly as much as a script does, so they belong somewhere a caller can name them, not inside
the script generator only (see §9).

**Build-time return checks** stay to what the build can see: a method returning `double`, `float` or `decimal`
whose body has a `return` followed directly by a numeric literal or arithmetic is a warning (it will arrive
truncated). Anything more would be guessing at runtime values.

## 6. Provisioning: scripts

As today, with the hash now known at build time:

- First call per endpoint: `SCRIPT LOAD` paired ahead of `EVALSHA`. After that, the endpoint's belief
  (`IsScriptLoaded`, reset when the server's `RunId` changes) skips it.
- `NOSCRIPT` (flush, restart, failover to a node that never saw the load): the belief is dropped and the call is
  re-sent as `EVAL <body>` built from the sent frame (#3398).
- Inside a transaction or batch, the body is sent as `EVAL`, exactly as now, because a paired preamble would
  shift the `EXEC` results.
- `CommandFlags.NoScriptCache`, or a command map without `SCRIPT`, means `EVAL` every time.

## 7. Functions: two ways to use them

1. **Managed outside the application; we only call it.** The default, and everything below until "Provisioned
   by us" describes it.
2. **Provisioned by us, for its lifetime, like a script.** An opt-in, discussed at the end of this section.

**By default the execution pipeline never loads a function.** A function is an opaque name: the generated method
sends `FCALL` / `FCALL_RO`, and if the server doesn't have it, that's reported, not repaired. Deploying functions
is for whoever runs the server. Binding is positional (§4), and the function receives plain strings, as from any
client; the reply shapes of §5 apply unchanged.

Why:

- **Functions are deployment artefacts, not client state.** They persist, replicate, and are shared by every
  client of the server. The server docs already treat loading as an operational step: `redis-cli --cluster call
  ... FUNCTION LOAD` across primaries, `--functions-rdb` for fresh nodes. It's the stored-procedure model: the
  application calls procedures; it doesn't deploy them.
- **Application credentials often can't load them.** `FUNCTION LOAD` is an administrative command that a
  locked-down ACL denies to application users, so a client-side loader would fail exactly where it matters.
- **Client-owned loading has no good answer to versioning.** Libraries are replaced as a whole and function
  names are global, so two deployed versions of an application would either fight over `FUNCTION LOAD REPLACE`
  during a rolling deploy, or need content-hashed names that persist until someone deletes them. A read-only call
  served by a replica can't be repaired at all (a replica can't take a load), and neither can a call inside
  `MULTI`.

**What the client does:**

- recognise `ERR Function not found` (a plain `ERR`, so by message) as a new `RedisErrorKind`, say
  `FunctionNotFound`, with a message that says the function has to be deployed, rather than the server's bare
  text;
- send `FCALL_RO` for a read-only declaration and let the server enforce `no-writes`.

**Administration goes on `IServer`**, outside the execution pipeline and alongside `ScriptLoad` / `ScriptFlush`,
behind the same admin-mode guard: `FUNCTION LOAD [REPLACE]`, `DELETE`, `LIST`, `FLUSH`, `DUMP` / `RESTORE`,
`STATS`, `KILL`. Each is a single server's operation, by design (functions don't propagate across shards, and
`IServer` is per node), so deploying to a cluster is a loop over primaries in the caller's code, explicitly.
This also settles the `FUNCTION *` rows in `docs/CommandCoverage.md`, currently deferred pending exactly this
design (tracked from #2055).

**Provisioned by us (opt-in).** If the declaration carries the function's body, we own the library text, and
two things become possible:

- **The same binding as scripts.** The generator emits the library, with the bindings (§4) inside each callback:
  `redis.register_function{function_name=..., callback=function(KEYS, ARGV) <bindings> <body> end, flags=...}`.
  Named parameters, conversions and every diagnostic then work as for scripts, and `no-writes` follows from
  `ReadOnly = true`.
- **Loading on demand**: on `FunctionNotFound`, `FUNCTION LOAD` on that primary, then retry, much like the
  `NOSCRIPT` repair (§6).

The costs are the reasons above, which don't go away:

- **Function names are global across libraries** (checked again on 7.4: a second library registering `f` fails with
  `ERR Function f already exists`). For two versions of an application to run side by side, as they do during a
  rolling deploy, the content hash has to be in the **function** names as well as the library name, not just the
  library's.
- **Functions persist and replicate**, unlike the script cache. That's the attraction (no reload storm after a
  restart or failover, and replicas get them from their primary), but it also means every old version stays on
  the server until something removes it. This mode needs a clean-up operation from the start, for example an admin
  call that deletes libraries carrying our prefix that the current build doesn't declare.
- **`FUNCTION LOAD` needs permissions** that application users often don't have, so a failed load has to be
  reported as clearly as `FunctionNotFound` is.
- Loads go to primaries only (a replica can't take one, and gets it by replication), one per shard in a cluster.
  A read-only call served by a replica that lacks the library can't be repaired on that replica; it is retried
  against the primary, or reported.

Suggestion: build mode 1 first. Mode 2 is worth doing only if there's demand that scripts don't meet, since scripts
already give "the client manages the lifetime" without the persistence and clean-up costs.

Server facts this rests on (from the server docs, and checked against Redis 8.12 where marked):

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

**Transactions.** `FCALL` inside `MULTI` is just another command; with no repair to run, there is nothing that
can't happen inside a transaction (unlike scripts, which send `EVAL` there for that reason).

## 8. Lexer and rewriting: where it lives

The generator already ships to consumers (`eng/StackExchange.Redis.Build` is packed into `analyzers/dotnet/cs`),
and `RespFragmentGenerator` is the precedent for a consumer-facing generator that emits code against public
protocol types. The Lua lexer and the scope pass are small and self-contained, so they belong in that project with
their own unit tests:

- **Lexer:** short strings with escapes, long brackets of every level as strings and as comments, `..` / `...` /
  `.5`, hex numbers and exponents, and the unterminated forms. Line breaks in all four of Lua's forms (`\n`, `\r`,
  `\r\n`, `\n\r`), including after a `\` in a string: C# source, and so a raw-string body, is often CRLF.
- **Scopes:** each rule in §4's list, positive and negative, plus a corpus of real-world scripts. For the corpus
  the expected free names come from `luac5.1 -l` (its `GETGLOBAL` / `SETGLOBAL` lines), produced once in a lua5.1
  container and checked in, so the tests need no Lua at build time and the resolver is graded against Lua itself
  rather than against tests written alongside it.

**What the spike found** (`marc/lua-free-names-spike`; about 400 lines for the lexer and resolver together):

- The oracle is `eng/lua-oracle.cs`, a .NET file-based app that runs `luac5.1` in a container over a directory
  and writes a `.globals` file next to each script.
- The resolver's free names, with line numbers, match `luac5.1` on 182 scripts: hand-written cases for each rule
  above, BullMQ's 136 production Redis scripts, and 41 general Lua files (Penlight and two small libraries). Two
  planted scoping bugs fail 40 of them, so the comparison isn't vacuous.
- **Syntax errors come almost free, and match.** On 4,914 mutated copies of that corpus (tokens deleted, inserted
  or swapped; `luac5.1` refuses 2,871), we accept and refuse exactly the same scripts and report the same line.
  Getting there took the checks a grammar walk doesn't give by itself: malformed numbers, `\ddd` escapes over 255,
  `[[` nested in a level-0 long bracket (`LUA_COMPAT_LSTR`), `break` outside a loop, `...` outside a vararg
  function, a call whose `(` is on a later line, assigning to `(a)`, and reporting a lexical error only when the
  parser reaches it (Lua lexes on demand, so an earlier syntax error wins). Two differences are deliberate: an
  unfinished long string is reported where it starts rather than at the end of the file, and an assignment's line
  is its target's rather than its last expression's.
- **Not checked:** the compiler's limits (200 locals or 60 upvalues in one function, nesting deeper than about 200
  levels). A body that hits one fails on the server, not at build time.
- One thing `luac` does that `EVAL` doesn't: it skips any first line starting with `#`. Only a `#!` line is accepted
  by the server (Redis 7.0 and later), so the lexer follows the server.
- Rewritten bodies run on Redis 7.4, Redis 8.12 and Valkey 8: every conversion, error line numbers with and without
  a shebang, empty lists, a 50,000-element list, and the rounding above 2^53.

## 9. Considered, not proposed: general declared commands

The `marc/respite` spike (the v3 work that became v4) had a generator for **every** command
(`eng/StackExchange.Redis.Build/RespCommandGenerator.cs` on that branch): `[RespCommand]` partial methods, with
attributes for keyword clauses (`[RespPrefix("WEIGHTS")]`, a count before a collection, `[RespIgnore(value)]` to
omit an optional clause). An earlier draft of this note proposed bringing it over, public for consumers, with
`[RedisScript]` and `[RedisFunction]` as specialisations of it.

**Not proposed.** For an ordinary command, a declaration adds little over a hand-written method using the
interpolated `SendAsync`, which is one line and already gets the key prefix, slot, client-side-cache marks, command
map and a typed reply:

```csharp
public static ValueTask<long> FooAsync(this RespDatabaseContext ctx, RedisKey key, long n, CancellationToken ct = default)
    => ctx.SendAsync<long>($"FOO {key} {n}", cancellationToken: ct);
```

Scripts and functions are different, because there the generator does real work the caller can't do inline:
build-time hashing, binding and rewriting the Lua, provisioning, and the `NOSCRIPT` repair. So `[RedisScript]` and
`[RedisFunction]` are built directly, sharing code internally where it helps, and there is no public
`[RespCommand]`.

What survives from the idea is the reply side: the shape handlers of §5 (tuples, lists, lists of tuples, pairs)
are as useful to a hand-written `SendAsync` as to a script, so they should be reachable from it.

## 10. Further engines

Separating binding from the kind (§2), with functions as opaque names, means other server-side code of the same
shape ("call named code with keys and arguments") needs at most a new kind: the binding, keys, routing, reply
handling and generated method stay as they are. That's the main argument for doing the split now, while there
are two cases to generalise from, rather than adding a second case to code written for one.

## 11. Open questions

1. *(Scripts done in #3574: `RedisScript`, `Scripts.EvaluateAsync<T>(RedisScript, ..., IRespHandler<T>)` and `ExecuteAsync`, all public and experimental.)* The public runtime surface (§5): shape and naming of the descriptor types and the send method. Should
   `RedisScript` also be a supported way to call a script by hand, and is there a hand-callable `FCALL` too?
2. Lists (§4): `params` on a final list parameter?
3. `RedisResult` as a supported reply type, or `RespResult` only?
4. *(Unused parameter settled by #3574: an error, SER353; `long` still binds as a number.)* Unused script parameter as error vs warning. And whether `long` / `ulong` parameters should bind as numbers at
   all, given doubles are exact only to 2^53, or as strings unless asked (§4, binding target).
5. Should `Scripts.EvaluateAsync(string, ...)` move onto the same descriptor internally, so there is one path?
6. The `IServer` function-administration surface (§7): method names and return shapes (`FUNCTION LIST` and
   `STATS` replies want types of their own), and the v4 context-surface equivalent.
7. Functions provisioned by us (§7, mode 2): wanted at all, and if so, the naming scheme and the clean-up call.
8. Where the reply-shape handlers (§5) live so that a hand-written `SendAsync` can name them: generated per type in
   the caller's assembly, or a small set of generic ones in the library.
9. *(Settled by #3574: errors, SER312.)* Lua syntax errors as build errors or warnings. They agree with `luac5.1` on everything tested (§8), and the
   server would refuse the body anyway, so an error seems right: by the rule in `Diagnostics.cs`, an error has to be
   certain, and this is about as certain as a build check gets.
10. *(Settled by #3574: yes, `LuaScriptAnalyzer`, SER312-SER314.)* The same check for scripts that aren't generated: a constant string passed to `Scripts.EvaluateAsync`,
    `ScriptEvaluateAsync` or `LuaScript.Prepare` (after its `@name` tokens are blanked out) could get syntax errors,
    and the typo warning for free names, from an analyzer, with no new API. Worth having on its own, and cheap once
    §4 exists.

## 12. Suggested spike order

1. The Lua lexer, the scope pass and the bindings, with tests and the `luac` corpus. No runtime dependency, and it
   settles §4. **Spiked** (§8): it works, with the corrections now in §4 (a grammar walk rather than tokens and a
   scope stack, and a `;` after each binding).
2. *(Partly: #3574 uses the library's `RespHandlers` for `long`, `long?`, `double`, `bool`, `string?`, `RedisValue` and `RespResult`, with `Handler = typeof(...)` for anything else; the composite shapes are not done.)* The reply-shape handlers (§5), tested against the `CheckLuaResult` matrix on both protocols, usable from a
   hand-written `SendAsync`.
3. The runtime descriptor and send path for scripts, reusing the existing gate and #3398's repair, called by hand.
   **Done** (#3574).
4. `[RedisScript]`: the generator, against steps 1 to 3. **Done** (#3574), with the diagnostics SER352-SER356, an
   end-to-end test against a server, and the docs (`docs/Scripting.md` now leads with it).
5. `[RedisFunction]`, mode 1 (§7): positional binding, `FCALL` / `FCALL_RO`, `FunctionNotFound` classification. Small
   once step 4 exists.
6. Independently of the rest: the `IServer` function-administration commands, as ordinary commands (the
   `implement-resp-command` skill), and the coverage-ledger update.
