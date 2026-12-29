Scripting
===

[Lua scripting](https://redis.io/commands/EVAL) lets you run a script server-side, atomically, in one round trip. There are two ways to do it:

- **Declare the script as a method** with `[RedisScript]`, and the build implements it: the method's parameters become the script's variables, the script is checked when you compile, and the call is typed. This is the recommended way for scripts written in your code; it is new in 4.0 and experimental ([SER105](exp/SER105)).
- **Pass the script as text**: `db.Scripts.EvaluateAsync(script, keys, args)` (and the read-only `EvaluateReadOnlyAsync` twin), plus the `IServer.ScriptLoad(Async)`/`ScriptExists(Async)`/`ScriptFlush(Async)` support commands. Use this when the script isn't known until run time.

The `IDatabase` forms - `ScriptEvaluateResp(Async)`/`ScriptEvaluateReadOnlyResp(Async)`, and the classic `ScriptEvaluate(Async)` - are unchanged; they are covered below where they differ. See [The original `IDatabase` API](LegacyApi).

Declared scripts
---

Write the script as a `[RedisScript]` attribute on a `static partial` extension method, and leave the method without a body:

```csharp
public static partial class RateLimits
{
    [RedisScript("""
        local count = redis.call('INCR', key)
        if count == 1 then redis.call('EXPIRE', key, windowSeconds) end
        return count <= limit
        """)]
    public static partial ValueTask<bool> TryAcquireAsync(
        this IDatabase db, RedisKey key, int windowSeconds, long limit,
        CancellationToken cancellationToken = default);
}

// ...
if (await db.TryAcquireAsync($"rate:{user}", windowSeconds: 60, limit: 100, cancellationToken)) { /* ... */ }
```

The script is plain Lua, with no `KEYS[1]` and no `@` placeholders. A name the script reads without declaring it is bound to the method parameter of the same name:

| Parameter type | Arrives in the script as |
|---|---|
| `RedisKey` | the key (sent in `KEYS`, so it routes the command and gets any key prefix) |
| `string`, `RedisValue`, `byte[]` | a string; a `null` string arrives as `""`, not `nil` |
| `int`, `long`, `double` and the other numeric types | a number (`tonumber` is done for you); see below for `long` and `ulong` |
| `bool` | `true` or `false` |
| `ReadOnlySpan<RedisKey>`, `RedisKey[]` | a Lua table of keys; at most one, and after any single keys |
| `ReadOnlySpan<RedisValue>`, `RedisValue[]` | a Lua table of strings; at most one, and after any single values |
| `CommandFlags`, `CancellationToken` | not sent: they apply to the call |

Nullable value types (`int?`, `bool?`, ...) have no binding: there is no `nil` in `ARGV`, so decide in C# what a missing value means.

**Lua numbers are doubles.** Lua 5.1 holds integers exactly only up to 2<sup>53</sup>, so `tonumber` would round a larger `long`, such as a snowflake id or a tick count, to a different number without saying so. A `long` or `ulong` parameter is checked instead: a value beyond ±2<sup>53</sup> throws `ArgumentOutOfRangeException` before anything is sent. To pass such a value exactly, declare the parameter as `string` or `RedisValue` and use it as a string in the script: `redis.call` accepts it as it is.

The `this` parameter is what the script runs against: `IDatabase`, any other database target (`RespDatabaseContext`, `RespBatch`, `RespTransaction`), or `RedisScripts` itself (`db.Scripts`). The return type is `ValueTask` for a script whose reply you don't need, or `ValueTask<T>` for `long`, `long?`, `double`, `bool`, `string?`, `RedisValue` or `RespResult`. For anything else, write an `IRespHandler<T>` and name it with `Handler = typeof(...)`.

`Retry` says what the script does, as a [retry category](Failover#which-operations-are-safe-to-retry): what a retry policy may safely send again after a lost connection, and whether the script only reads. Without it, a script is treated as the most cautious kind of write, so the default policy doesn't retry it after a failure that might have run it. Declaring what it really does lets the policy retry it:

| `Retry =` | for a script that | sent as |
|---|---|---|
| `CommandFlags.CommandRetryReadOnly` | only reads | `EVALSHA_RO` (Redis 7.0 and later), which may run on a replica |
| `CommandFlags.CommandRetryWriteChecked` | writes only if the data is as expected, such as a compare-and-set or taking a lock, so running it twice changes nothing | `EVALSHA` |
| `CommandFlags.CommandRetryWriteLastWins` | overwrites, so running it twice leaves the same result | `EVALSHA` |
| `CommandFlags.CommandRetryWriteAccumulating` (the default) | adds to what is there, such as incrementing or pushing, so running it twice would apply twice | `EVALSHA` |
| `CommandFlags.CommandRetryNever` | must never be sent twice | `EVALSHA` |

Anything else, including other flags combined with a category, is a build error ([SER352](rules/SER352)); pass other flags when you call the method. A caller who passes their own retry category in the method's `CommandFlags` parameter overrides the declared one, as with any other command.

A read-only script that starts with a `#!lua` line must declare `flags=no-writes` on it, because the server treats a script with that line as writing unless it says otherwise, and refuses it as `EVALSHA_RO`; the build reports the missing flag ([SER352](rules/SER352)).

What the build checks, so that these are compile errors rather than run-time ones:

- the script's Lua syntax ([SER312](rules/SER312)), against the same Lua 5.1 grammar the server uses, reported on the script's own line;
- a parameter the script never reads ([SER353](rules/SER353), a warning), which is almost always a misspelling on one side;
- a name that is neither a local, a parameter nor something the server provides ([SER313](rules/SER313)), and an assignment that would create a global ([SER314](rules/SER314));
- the declaration itself: a parameter or return type with no binding, the shape of the method, or a parameter that would hide a Lua global ([SER352](rules/SER352)).

The script is sent the same way as the text form below: `EVALSHA`, with a `SCRIPT LOAD` in the same write the first time an endpoint sees it, and repaired transparently after `NOSCRIPT`. Binding adds one line of `local` declarations at the start of the script's first line, so line numbers in a server error still match the declaration. Generated methods need C# 12 or later.

The same syntax and name checks ([SER312](rules/SER312), [SER313](rules/SER313), [SER314](rules/SER314)) also run on a script passed as a constant string to `ScriptEvaluate`, `ScriptLoad`, `LuaScript.Prepare` or `db.Scripts.EvaluateAsync`, a step lower: a syntax error is a warning, and the name checks are suggestions. Those APIs built without them before 4.0, and a server whose Lua isn't 5.1, such as Garnet's, shouldn't break the build.

Scripts as text
---

### Basic use

`EvaluateAsync` takes the script text, the keys (available to the script as `KEYS`), and the values (available as `ARGV`) as two separate `ReadOnlySpan<RedisKey>`/`ReadOnlySpan<RedisValue>` parameters - kept separate deliberately, since the script indexes them separately too (`KEYS[1]`, `ARGV[1]`, ...); there's no benefit to the caller in combining them into one collection:

```csharp
using ConnectionMultiplexer conn = /* init code */;
IDatabase db = conn.GetDatabase();

using RespResult result = await db.Scripts.EvaluateAsync(
    "return redis.call('set', KEYS[1], ARGV[1])",
    ["mykey"],
    [123]);
```

Both are optional, so a script with no inputs is just `using RespResult result = await db.Scripts.EvaluateAsync("return 42");`.

Keys participate in cluster slot routing and (if you're using `WithKeyPrefix`) key-prefixing, exactly like any other command's keys - values do not. **Every key the script touches must be passed as a key**: that is the server's rule for routing a script in a cluster, and it is also what a client-side cache invalidates on. The script itself is cached automatically: the client computes its SHA1 hash and sends `EVALSHA`, preceded - only when the server is not already known to hold the script - by a `SCRIPT LOAD` in the same write, so the body crosses the wire once. If the server reports `NOSCRIPT` anyway (after a `SCRIPT FLUSH`, a restart, or a failover), the body is re-sent transparently. Inside a batch or transaction the body is sent with `EVAL` instead.

`EvaluateReadOnlyAsync` is the same shape, for the [`EVAL_RO`/`EVALSHA_RO`](https://redis.io/commands/eval_ro) read-only variant, which can't run write commands and so is eligible to run against a replica.

The `IDatabase` equivalent is `ScriptEvaluateResp(Async)` (and `ScriptEvaluateReadOnlyResp(Async)`), which takes `ReadOnlyMemory<RedisKey>`/`ReadOnlyMemory<RedisValue>` and returns the same `RespResult`; its first call sends the full script text (`EVAL`), and later calls send only the hash (`EVALSHA`), with the same `NOSCRIPT` recovery:

```csharp
using RespResult result = db.ScriptEvaluateResp(
    "return redis.call('set', KEYS[1], ARGV[1])",
    new RedisKey[] { "mykey" },
    new RedisValue[] { 123 });
```

### Reading the result: `RespResult` vs `RedisResult`

`db.Scripts.EvaluateAsync` and `ScriptEvaluateResp` both return a `RespResult`: a leased, undecoded view over the raw reply, backed by a pooled buffer rather than a fresh allocation per call. You `using` it to return the buffer once you're done. This is in contrast to the classic `ScriptEvaluate` (no `Resp` suffix, taking `RedisKey[]?`/`RedisValue[]?` arrays), which returns a `RedisResult` - a fully-materialized, general-purpose tree that's easy to cast (`(string)`, `(long)`, `(RedisValue[])`, etc.) but that always allocates: a wrapper object per node, plus a decoded value per scalar. There is no `RedisResult`-returning form on `db.Scripts`; the casts become reads from the `RespResult`. Prefer the `RespResult` forms for new code, especially when the result is a single scalar (the common case, especially for a blob payload):

```csharp
using RespResult result = await db.Scripts.EvaluateAsync("return redis.call('get', KEYS[1])", ["mykey"]);
if (!result.IsNull)
{
    var reader = result.ReadScalar();

    // cheapest: copy straight into a buffer you already own, sized exactly via ScalarLength()
    byte[] buffer = new byte[reader.ScalarLength()];
    int written = reader.CopyTo(buffer);

    // or, as an owned, poolable handle on the value - note this usually shares the reply's buffer
    // rather than copying, so dispose it promptly (see below):
    using Lease<byte>? lease = reader.ReadLease();

    // or, if you just want the usual RedisValue/string:
    RedisValue value = reader.ReadRedisValue();
}
```

`ReadScalar()` and `Read()` hand back a `RespReader`, which is a `ref struct`: reading it inside an `async` method needs C# 13 or later, and it cannot be held across an `await` - read what you need, then await.

Whether `ReadLease()` shares the underlying buffer or takes a copy depends on where the reader came from,
not on how you call it. Reading from a `RespResult` - as above - the reply's buffer is reference-counted,
so the lease points straight into it and no copy is made. Elsewhere, including the `Lease<byte>`-returning
commands like `HashGetLease` and any `RespReader` you build over your own bytes, you get an independent
copy. Either way the lease is yours and must be disposed, so calling code does not need to know which it
got.

The distinction does matter for how long you hold it. In the sharing case the reply stays rented until
both the `RespResult` and every lease taken from it have been disposed, so a short value taken from a
large reply keeps the whole reply alive. That is the right trade for the case this exists for - pulling
back a large blob without copying it - but dispose leases promptly, and if you want to keep a small part
of a large reply around for a long time, copy it out (`CopyTo` into your own buffer) rather than holding
the lease.

A `RespResult` is never itself a `null` C# reference - the reply is always a real, non-null `RespResult`, and `IsNull` tells you whether the underlying RESP reply itself was a null. There are three distinct null encodings on the wire and `RespResult` preserves which one you got rather than collapsing them, but `IsNull` is the test you want; see below. This also leaves room for RESP3 attribute metadata on a null reply in future.

#### Testing what came back

Prefer the category tests - `IsScalar`, `IsAggregate`, `IsNull`, `IsError` - over comparing `Prefix` against a specific `RespPrefix`. The category is stable; the specific prefix is not, because the same command can be encoded differently under RESP2 and RESP3, and which protocol you get depends on the server version and on configuration rather than on your code:

```csharp
var reader = result.Read();
if (reader.IsNull) { /* no value */ }
else if (reader.IsScalar) { RedisValue value = reader.ReadRedisValue(); }
else if (reader.IsAggregate) { /* walk it - see below */ }
```

This matters most for **aggregates**. RESP2 has exactly one aggregate encoding - `*`, the array - so under RESP2 everything aggregate-shaped arrives as `Array`. RESP3 splits that into several: `HGETALL` and `CONFIG GET` come back as a map (`%`), `SMEMBERS` and the other set-returning commands as a set (`~`), and pub/sub delivery as a push (`>`). Code written as `Prefix == RespPrefix.Array` therefore works perfectly against a RESP2 connection and silently stops matching the moment the same code talks RESP3 - whereas `IsAggregate` is true for all of them.

Scalars vary too, just less dramatically: RESP3 adds `,` (double), `#` (boolean), `(` (big integer) and `=` (verbatim string) where RESP2 would have sent a bulk string or an integer - `ZSCORE`, for example, is a bulk string under RESP2 and a double under RESP3. Nulls are the same story: RESP2 has a null bulk string (`$-1`) and a null array (`*-1`), RESP3 has the single `_`, which is why `IsNull` is the test rather than any prefix comparison. Note that a script is subject to this as well whenever its reply passes the protocol through - for example after `redis.setresp(3)`.

`Prefix` remains available for when the exact wire encoding genuinely is what you care about - telling a verbatim string from a bulk string, say, or logging what actually arrived - but that is the exception, and reaching for it as a general shape test is the common way to write code that breaks on protocol upgrade.

If the script can return a tree (an array, or a mix of shapes depending on input), `RespResult.Read()` gives you a `RespReader` positioned at the root. `.ReadRedisResult()` is the convenient option - it falls back to the familiar `RedisResult` materialization for the whole value, at the cost of allocating that same wrapper-object-per-node tree the low-allocation APIs elsewhere in this doc are trying to avoid. If efficiency actually matters for a tree-shaped reply, walk the `RespReader` directly instead: it's a forwards-only iterator over the raw reply, with the same low-level accessors (`ReadRedisValue`, `ReadLease`, `CopyTo`, `ScalarLength`, ...) available at each node, so you can read exactly what you need without materializing the rest of the tree:

```csharp
using RespResult result = await db.Scripts.EvaluateAsync("return {1,2,'three'}");
RedisResult tree = result.Read().ReadRedisResult();
var values = (RedisValue[])tree!;
```

Prefer the direct forms below whenever the reply can be large. A `RedisResult` tree allocates an object per element, so an aggregate of many small elements can take many times its size on the wire in memory (roughly 16x for an array of empty strings); `MaxReplySize` limits the bytes received, not that expansion.

For that same reply, walking it directly via `AggregateChildren()` avoids materializing the `RedisResult` tree at all - each child is a `RespReader` in its own right, so the usual scalar accessors (`ReadRedisValue`, `ReadLease`, `CopyTo`, ...) apply per element:

```csharp
using RespResult result = await db.Scripts.EvaluateAsync("return {1,2,'three'}");
var parent = result.Read();
var children = parent.AggregateChildren();
while (children.MoveNext())
{
    // note that .Value should be preferred over .Current, but they have the same result
    RedisValue value = children.Value.ReadRedisValue();
    // use value ...
}
children.MovePast(out parent); // positions `parent` right past the aggregate, e.g. to keep reading sibling data in a larger tree
```

If you just want the whole aggregate as a typed array via a projection, without the manual loop, `RespReader.ReadPastArray<TResult>` (or its non-mutating twin `ReadArray<TResult>`) does that in one call - `scalar: true` is a further hint that lets it skip the more general child-walking machinery, valid here because every element of `{1,2,'three'}` is itself a scalar rather than a nested sub-tree:

```csharp
RedisValue[]? values = parent.ReadPastArray(static (ref r) => r.ReadRedisValue(), scalar: true);
```

This is equivalent to the manual loop above, just without needing to write it out yourself, and capturing the results as an array.

### Leasing the keys and values

`db.Scripts.EvaluateAsync` takes its keys and values as `ReadOnlySpan<>`, so there is no array to manage: a collection expression (`["mykey"]`, as above) or a slice of a buffer you already own both work, and the call is finished with them before it returns.

`ScriptEvaluateResp` takes `ReadOnlyMemory<>` instead, so on a hot path you can rent those arrays rather than allocating a pair per call - and return them as soon as the call returns, with no conditions attached:

```csharp
var keys = ArrayPool<RedisKey>.Shared.Rent(1);
var values = ArrayPool<RedisValue>.Shared.Rent(2);
try
{
    keys[0] = "mykey";
    values[0] = 123;
    values[1] = 456;
    using RespResult result = db.ScriptEvaluateResp(script, keys.AsMemory(0, 1), values.AsMemory(0, 2));
    // use result...
}
finally
{
    ArrayPool<RedisKey>.Shared.Return(keys, clearArray: true);
    ArrayPool<RedisValue>.Shared.Return(values, clearArray: true);
}
```

The arguments are rendered into the request before the call returns - before the task is handed back, for the async form - so the library is not reading your arrays afterwards, whether the call succeeded, threw, or was fire-and-forget. See [Leasing the argument buffer](Execute#leasing-the-argument-buffer) for the async and batched shapes, and for the one caveat: a `RedisValue` wrapping a `ReadOnlyMemory<byte>` is rendered by value, so the array is yours again but the bytes behind such a value are not - a known gap, expected to close in a future update.

### Ad-hoc commands

For an arbitrary Redis command (not necessarily Lua), `db.Context.SendAsync<RespResult>($"...")` returns the same `RespResult`, and `IDatabase.ExecuteResp(Async)` follows the same pattern - see [Ad-hoc commands](Execute) for details. Neither takes separate keys/values, because - unlike a script's fixed `KEYS`-then-`ARGV` shape - an arbitrary command can place keys anywhere in its argument list: the interpolated form marks each `RedisKey` hole as a key, and `ExecuteResp` takes a single `ReadOnlyMemory<RedisKeyOrValue>`.

Named parameters via `LuaScript` (legacy)
---

Before declared scripts, the way to give a script's parameters names was the `LuaScript` class, which rewrites `@name`-style placeholders in your script text into the `KEYS`/`ARGV` indices Redis actually expects, using reflection over an anonymous object's members:

```csharp
const string Script = "redis.call('set', @key, @value)";
var prepared = LuaScript.Prepare(Script);
db.ScriptEvaluate(prepared, new { key = (RedisKey)"mykey", value = 123 });
```

This still works (`ScriptEvaluate`/`ScriptEvaluateAsync`, and `LoadedLuaScript` for the `EVALSHA`-only variant loaded via `LuaScript.Load(IServer)`), and the build now checks the script's syntax as above. For new code, prefer a [declared script](#declared-scripts): it gives the same named parameters with no reflection and no rewriting at run time, and it is checked when you compile. Once declared scripts are no longer experimental (planned for 4.1), `LuaScript` and `LoadedLuaScript` are expected to be marked `[Obsolete]`, pointing here; they will keep working.
