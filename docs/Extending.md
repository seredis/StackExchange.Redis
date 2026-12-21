Extending the client with your own commands
===

This page is for **library authors**: you ship a package on top of StackExchange.Redis that adds commands this client does not have - a module (`JSON.*`, `FT.*`, `BF.*`, `TS.*`), a preview server feature, a vendor extension. The audience is NRedisStack and friends.

There are three levels, and they are not alternatives so much as a progression. All three send through the same connection, pipeline and backlog as every built-in command; none of them needs anything added to StackExchange.Redis.

| | you write | you get | since |
|---|---|---|---|
| **1. Ad-hoc** | `db.ExecuteResp("JSON.GET", args)` | one call, raw reply | 3.2 |
| **2. Ad-hoc, interpolated** | `db.Context.SendAsync<RedisValue>($"JSON.GET {key} {path}")` | typed reply, nothing allocated | 4.0 |
| **3. Your own surface** | `db.Json().GetAsync(key, path)` | your API, no `object[]`, no per-call allocation | 4.0 |

Level 3 is what the rest of this page is about, but start at level 1: if a command is used once, it does not need a surface - and level 1 works on 3.2, so a library that must support both majors has somewhere to stand.

Level 1: the ad-hoc call
---

`ExecuteResp`/`ExecuteRespAsync` is the right answer for a command you call occasionally, and the only one of the three available before 4.0. It takes the command name and one `ReadOnlyMemory<RedisKeyOrValue>` of arguments, in the order the command wants them:

```csharp
using RespResult reply = await db.ExecuteRespAsync(
    "SUBSTR", new RedisKeyOrValue[] { (RedisKey)key, (RedisValue)0, (RedisValue)4 });

RedisValue value = reply.ReadScalar().ReadRedisValue();
```

Note the casts: `RedisKeyOrValue` has no implicit conversion from `string` or `int`, and that is the point of the type. **Which arguments are keys is not recoverable from the bytes**, and the client needs to know: keys decide the cluster slot, they take the context's key prefix, and they are what a client-side cache invalidates on. A type that guessed would guess wrong.

See [Ad-hoc commands](Execute) for the full treatment - pooling the argument buffer, reading the reply, and the measured allocation difference against the old `Execute`.

Migrating from `Execute(string, object[])`
---

The original `IDatabase.Execute`/`ExecuteAsync` takes `object[]` or `ICollection<object>` and returns `RedisResult`. It still works and is going nowhere. The move is mechanical:

```csharp
// before: every argument boxed, key-ness inferred by position (it isn't - nothing is inferred)
RedisResult old = await db.ExecuteAsync("SUBSTR", new object[] { key, 0, 4 });
string? s = (string?)old;

// after: key-ness declared, reply leased rather than allocated
using RespResult reply = await db.ExecuteRespAsync(
    "SUBSTR", new RedisKeyOrValue[] { (RedisKey)key, (RedisValue)0, (RedisValue)4 });
string? s = (string?)reply.ReadScalar().ReadRedisValue();
```

| old | new | why |
|---|---|---|
| `object[]` args | `ReadOnlyMemory<RedisKeyOrValue>` | no boxing; and keys are declared rather than hoped for |
| `RedisResult` | `RespResult` | a leased window over the reply buffer, not a fresh object graph - **dispose it** |
| `(string)`, `(byte[])`, `(long)` casts | `reply.ReadScalar().ReadRedisValue()` / `.ReadLease()` / `.CopyTo(span)` | reads where the bytes landed |
| keys invisible to the client | keys routed, prefixed, and invalidated | correctness on cluster and with key prefixes |

The one behavioural difference worth reading twice: **`RespResult` is leased**. It is valid until you dispose it, and everything you read out of it that is not a copy dies with it. `using` is not decoration.

Level 2: the same thing, without the argument array
---

On 4.0 the request is built by the same interpolated writer the built-in commands use, so an occasional
command needs no argument collection at all - and the reply comes back typed rather than as a raw
`RespResult` you have to read yourself:

```csharp
RedisValue value = await db.Context.SendAsync<RedisValue>($"SUBSTR {key} {0} {4}");
```

Each hole is written straight into a pooled buffer as UTF-8; `key` is a `RedisKey` so it is marked as a
key, which is the same thing the `RedisKeyOrValue` wrapping bought at level 1 - only here the type system
already knows, so there is nothing to wrap. Literal text between the holes is tokenized, so `SUBSTR` is
the command name.

This is level 3's command body with the surface left off. If you find yourself writing the same
interpolation in several places, that is the signal to go one level further.

Level 3: your own command surface
---

If you are shipping more than a couple of commands, give them a home. The shape below is exactly what this client's own groups use, and it needs no cooperation from us - three pieces, and only the middle one is unusual.

```csharp
using RESPite.Messages;
using StackExchange.Redis;
using StackExchange.Redis.Protocol;   // RespCommand lives here; see below

// 1. the group: a context plus a name, and nothing else
public readonly struct ContosoCommands(in RespContext context)
{
    public RespContext Context { get; } = context;
}

public static partial class ContosoExtensions
{
    // the command name, declared once; the generator shipped in the package supplies the body, and checks
    // the name when you build (see "Declaring commands and tokens" below)
    [Resp("SUBSTR")]
    private static partial RespCommand Substr { get; }

    // 2. the accessor, on any keyspace TARGET: IDatabase, IBatch, ITransaction - and a database context
    //    itself, which is a target too, so a prefixed context (db.Context.AppendKeyPrefix(...)) reaches it.
    //    The context is what carries the key prefix, the database and the services; the cast steps out of
    //    the typed world into the plumbing, deliberately
    public static ContosoCommands Contoso<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget
        => new((RespContext)target.Context);

    // 3. the command
    public static ValueTask<RedisValue> SubstringAsync(
        this in ContosoCommands contoso,
        RedisKey key,
        long start,
        long end,
        CommandFlags flags = CommandFlags.None,
        CancellationToken cancellationToken = default)
        => contoso.Context.SendAsync<RedisValue>(
            $"{Substr}{key}{start}{end}", flags, cancellationToken: cancellationToken);
}
```

and the caller writes:

```csharp
RedisValue value = await db.Contoso().SubstringAsync(key, 0, 4);
```

`IRespKeyspaceTarget` is carried by `IDatabase`, `IBatch` and `ITransaction`, and by `RespDatabaseContext` itself, so one accessor covers all of them; `IRespServerTarget` is the `IServer` (and `RespServerContext`) counterpart, for commands that belong to a node rather than a key. Everything reaches the connection through `Context`.

A command with optional modifiers, or a variable number of keys, cannot be one interpolated string; build it with `Compose` instead - see [Building a command in pieces](Execute#building-a-command-in-pieces-compose).

The contexts, the targets and `SendAsync` are all in the `StackExchange.Redis` namespace, which your callers already have. The second `using` above is the other half of the split: `StackExchange.Redis.Protocol` holds the request- and reply-building types - `RespCommand`, `RespRequestFrame`, `RespFragment`, `IRespArgument`, and `RespHandlers`/`IRespHandler<T>` for a reply shape the defaults do not cover. You name those when you write a command, and never otherwise.

That split is deliberate: the context surface is the primary API, the frame machinery is not, and a namespace is the cheapest way to say which is which. It is also why level 2 needs nothing extra - `db.Context.SendAsync<RedisValue>($"SUBSTR {key} {0} {4}")` names no protocol type, because the interpolated string is lowered into one rather than written as one.

> **The accessor, as a property and as a method.** On C# 14 the accessor can be an extension **property** - `extension<TTarget>(TTarget target) where TTarget : IRespKeyspaceTarget { public ContosoCommands Contoso => new((RespContext)target.Context); }` - giving `db.Contoso.SubstringAsync(...)` without the parentheses, the shape this client's own groups use. But a property declared that way is **invisible to your consumers' compilers below C# 14** - which includes the .NET 8 SDK's default (C# 12) and every .NET Framework project - so on its own it leaves them nothing to call but `get_Contoso(db)`.
>
> So ship both, as this client does: the property in your main namespace, and the classic method above in a separate namespace of its own (this client's is `StackExchange.Redis.Downlevel`) that only down-level consumers import. Keep them apart deliberately: on C# 14, with both in scope, `db.Contoso` is ambiguous (`CS9339`) - a compile error, never a silent misbind, since both build the same value. If you would rather not ship two, ship the method alone; it compiles everywhere.
>
> One generic accessor rather than one per type: the constraint is satisfied by a struct context exactly as by an interface, and for a struct the JIT specialises the call, so `ctx.Contoso` costs what a hand-written accessor on the context would - measured identical once tiered compilation has reached tier 1.

### The interpolated string is not a string

`$"{Substr}{key}{start}{end}"` never builds one. The compiler lowers each hole into a call on a handler that writes UTF-8 straight into a pooled buffer, counting arguments as it goes; there is no `string`, no `string.Format`, no `object[]`, and no boxing. Whitespace between holes contributes nothing, so `$"{Substr} {key} {start} {end}"` renders identically - write whichever reads better.

Literal text works too, and is tokenized: `$"JSON.GET {key} {path}"` sends three arguments, with `JSON.GET` as the command. Prefer a declared `RespCommand` for a command you send often - see below.

### Declaring commands and tokens

Fixed text in a command - the command name, and keyword operands such as `WEIGHTS` or `NX` - is declared once, as a partial property marked `[Resp]`, and the generator that ships in the package writes the body:

```csharp
public static partial class ContosoExtensions
{
    [Resp("CMS.INFO")]                    // a command: one name, exactly as the server spells it
    private static partial RespCommand CmsInfo { get; }

    [Resp("CMS.INCRBY")]
    private static partial RespCommand CmsIncrBy { get; }

    [Resp]                                // a token: inferred from the member name, upper-cased - "WEIGHTS"
    private static partial RespFragment Weights { get; }

    [Resp("MAXLEN", "~")]                 // a fragment can be several arguments
    private static partial RespFragment MaxLenApprox { get; }
}
```

- **A `RespCommand` is checked when you build.** One name, printable ASCII, no whitespace; anything else is warning [SER351](rules/SER351) and nothing is generated. A subcommand (`CLIENT KILL`) is a command plus a fragment.
- **It resolves exactly as `.Command()` does**, once, into a static field. A name this client does not know - a module's - is framed once, at startup. A name it *does* know (`[Resp("GET")]`) keeps its identity and stays deferred, so the connection's command map can still rename or disable it: wrapping a core command does not bypass the map.
- **A `RespFragment` is pre-framed at build time** - lengths, casing and argument count correct by construction - and it is never remapped, because operands are not commands. A token given in the attribute is used verbatim (some are lower-case by convention: `lib-name`, `replica`); one inferred from the member name is upper-cased.
- **The declaring type must be `partial`**, and partial properties need **C# 13**. Below that, declare a command as a field instead - `private static readonly RespCommand CmsInfo = "CMS.INFO".Command(preform: true);` - which behaves identically, minus the build-time check. The [SER311](rules/SER311) code fix offers whichever your language version supports.

### Keys are keys - this is the rule that matters

```csharp
$"{Substr}{key}{start}{end}"    // key: routed, prefixed, tracked
$"{Substr}{(RedisValue)key}"    // NOT a key: no slot, no prefix, no invalidation
```

The hole's **type** decides. `RedisKey` binds to the key overload; `RedisValue`, `long`, `double` and friends bind to value overloads. The trap to know about: `$"{someString}"` binds to the **`RedisValue`** overload - there is an explicit `string` overload that makes sure of it, because a bare string converts equally well to `RedisKey`, `RedisValue` and `RedisChannel` and would otherwise be ambiguous. So a key held as a `string` must be spelled `(RedisKey)someString`, or it silently loses its prefix and its slot. If you hold a key as bytes or a span, `RespKey` is the no-allocation spelling.

Getting this wrong is invisible on a single non-clustered server with no key prefix, and wrong everywhere else. If your library has one test, make it this one: run a command through a prefixed context and check the server saw the prefix.

### Durations take a unit

A `TimeSpan` hole must say what unit the server wants, as a format specifier; `$"{ttl}"` does not compile, deliberately, because Redis takes seconds in some places and milliseconds in others (sometimes on the same command), and the wrong one is a silent factor of a thousand.

| Specifier | Writes | For |
|---|---|---|
| `{ttl:s}` | whole seconds, truncated | `EX`, `EXPIRE` and other integer-second arguments |
| `{ttl:ms}` | whole milliseconds, truncated | `PX`, `PEXPIRE`, `CLAIM` and other integer-millisecond arguments |
| `{timeout:sblock}` | seconds: an integer when whole, otherwise a decimal (`0.5`); never rounded down to 0 | the block time of `BLPOP`, `BZPOPMIN`, `BLMOVE` and friends |
| `{timeout:msblock}` | milliseconds, rounded up; never 0 for a positive duration | `XREAD ... BLOCK`, `WAIT`, `WAITAOF` |

The block-time units exist because truncation is not harmless there: blocking commands read 0 as "wait for ever", so `{TimeSpan.FromMilliseconds(500):s}` would turn a half-second wait into an infinite one, and nothing would notice. With `sblock`/`msblock`, `TimeSpan.Zero` and `Timeout.InfiniteTimeSpan` both write 0 ("for ever"), and any other negative duration throws. A `TimeSpan?` hole writes nothing at all when it is null, which pairs with an optional token: `$"{Claim.When(idle)}{idle:ms}"`. An unknown specifier throws.

### Reading the reply

If the result type is one the client already knows, name it and you are done. That covers `RedisValue`, `long`, `bool`, `double`, `string` and `RespResult`, arrays and `ReadOnlyLease<T>`s of the common element types (`long`, `double`, `RedisValue` and others), and `RedisResult`:

```csharp
=> contoso.Context.SendAsync<RedisValue>($"{Substr}{key}{start}{end}", flags, cancellationToken: cancellationToken);
```

For a shape only your library knows, supply a handler. It is handed the reader positioned on the reply, and returns whatever you want:

```csharp
private sealed class LengthHandler : IRespHandler<int>
{
    public static readonly LengthHandler Instance = new();

    public int Parse(ref RespReader reader) => reader.ScalarLength();
}

// ...
=> contoso.Context.SendAsync($"{Substr}{key}{start}{end}", flags, LengthHandler.Instance, cancellationToken: cancellationToken);
```

A singleton, not a lambda: the handler is stateless, so one instance serves every call and the send allocates nothing for it.

When the reply is a list of your own type, read it into a lease. `ReadOnlyLease<T>.Rent(count, out var target)` hands you pooled storage to fill. The storage is not cleared, so write every element, and dispose the lease if filling it throws.

`RedisResult` is for a reply whose shape you can't know in advance, such as a command that returns a document. It reads the whole reply into objects. For any reply with a known shape, a handler of your own is both cheaper and better typed. If you need a `RedisResult` for just one part of a reply, call `reader.ReadRedisResult()` inside your handler.

`RespReader` gives you the reply where it landed - `ReadInt64()`, `ReadRedisValue()`, `ReadString()`, `CopyTo(Span<byte>)`, `CopyTo(Span<char>, Encoding?)` for text without a `string`, and `ScalarChunks()` when you want the bytes as they arrived. Test the shape of a reply with `IsScalar`/`IsAggregate`/`IsNull` rather than comparing `Prefix` to a literal: RESP2 and RESP3 spell the same reply differently, and the category tests cover both.

### Shaping the signature

The conventions this client's own groups follow, and the ones a caller of yours will expect:

- **Return `ValueTask<T>` (or `ValueTask`), named `...Async`,** and end with `CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default`. Document the token as this client does: *cancels the request: one not yet written is never sent; one already written still runs on the server, and its reply is discarded.*
- **Keys are `RedisKey`; values are `RedisValue`** or a primitive. See [Keys are keys](#keys-are-keys---this-is-the-rule-that-matters).
- **Variable-length arguments are `ReadOnlySpan<T>`**, not arrays or `IEnumerable<T>`: a span accepts an array, a slice, a stack buffer or a collection expression, and costs the caller nothing to build. Pairs can be a span of tuples - `ReadOnlySpan<(RedisValue Item, long Increment)>` - appended with `Compose`.
- **Variable-length replies are `ReadOnlyLease<T>`**, not `T[]`: one pooled array per call instead of a fresh allocation, returned to the pool when the caller disposes it. It is a reply type the client already knows, so `SendAsync<ReadOnlyLease<long>>(...)` needs no handler of yours. Scalars are returned as themselves; a reply with a fixed shape - a handful of named fields - is a small type of your own, with a handler.
- **An empty variable-length argument is answered without a round trip** where the answer is obvious - `return new(ReadOnlyLease<long>.Empty);` for "query nothing" - and is an `ArgumentException` only where the command is genuinely malformed without it.

```csharp
// Query is a [Resp] RespCommand, declared like Substr above
public static ValueTask<ReadOnlyLease<long>> QueryAsync(this ContosoCommands contoso, RedisKey key,
    ReadOnlySpan<RedisValue> items, CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default)
    => items.IsEmpty
        ? new(ReadOnlyLease<long>.Empty)
        : contoso.Context.SendAsync<ReadOnlyLease<long>>($"{Query}{key}{items}", flags, cancellationToken: cancellationToken);
```

A legacy surface that returns arrays copies out of the lease - `using var lease = await ...; return lease.Span.ToArray();` - rather than keeping a second, array-returning command alongside.

### Say whether your command can be retried

This one is easy to miss and has no visible symptom. The client keeps a retry category per command - can this be replayed safely after a reconnect? - and it has no entry for yours, so it assumes **the worst**: not replayed, not cached.

```csharp
// opt in, at the call site or in your method's default
=> contoso.Context.SendAsync<RedisValue>(
    $"{Substr}{key}{start}{end}",
    flags.WithRetryCategory(CommandFlags.CommandRetryReadOnly),
    cancellationToken: cancellationToken);
```

`WithRetryCategory` is **caller-wins**: a caller who passes an explicit category keeps it, so this sets a default rather than overriding a decision. Use `CommandRetryReadOnly` for a read, `CommandRetryWriteChecked` for a write whose replay converges (conditional or idempotent), and leave it alone if a replay could double an effect.

**Declaring a command read-only also makes it [client-side cacheable](ClientSideCaching)**, for callers who have enabled the cache: its reply may be served from memory until a change to one of its keys invalidates it. That is right for an ordinary read - and for a module's, since Redis signals a key as modified when a module closes a key it opened for writing. It is wrong for a read whose answer changes **without a write** to the keys it names: one that reports idle or elapsed time, returns something random, or reads keys it does not name as `RedisKey`. For those, declare the category and opt out of the cache too:

```csharp
flags.WithRetryCategory(CommandFlags.CommandRetryReadOnly) | CommandFlags.CacheOptOut
```

### Synchronous forms

Write the asynchronous method only. A caller who needs to block makes the context blocking - `Blocking()` on the target's context - and every send through it then waits on the calling thread, so your `...Async` method returns a `ValueTask` that has already completed:

```csharp
var contoso = db.Context.Blocking().Contoso();
RedisValue value = contoso.SubstringAsync(key, 0, 4).GetAwaiter().GetResult();
```

If you want to offer a synchronous method yourself, it is that, inside the method - no second implementation, and nothing internal to bracket the call with:

```csharp
public static RedisValue Substring(this in ContosoCommands contoso, RedisKey key, long start, long end, CommandFlags flags = CommandFlags.None)
    => new ContosoCommands(contoso.Context.Blocking()).SubstringAsync(key, start, end, flags).GetAwaiter().GetResult();
```

This is how the synchronous `IDatabase` methods work. A command that takes several round trips works too, because each send completes before the next is issued. It does not wait for a thread-pool thread to wake the caller, which is the usual hazard of blocking on an async API. A retrying context blocks too, pausing between attempts on the calling thread. The exception is a batch or transaction, whose commands are not sent until it is executed - see the remarks on `RespContext.Blocking`.

### `Task`-returning forms

If your library keeps an older surface whose methods return `Task` - the shape of `IDatabaseAsync` - serve it from the group with `AsTask` on the database, not with `ValueTask.AsTask()`:

```csharp
public Task<RedisValue> SubstringAsync(RedisKey key, long start, long end)
    => _db.AsTask(_db.Contoso().SubstringAsync(key, start, end));
```

It returns the task `IDatabaseAsync`'s own methods would: it carries the database's `AsyncState`, and a fault is marked observed as it happens, so a caller who discards the task (`_ = tran.SomethingAsync(...)`, then a transaction that aborts) never sees `TaskScheduler.UnobservedTaskException`. `ValueTask.AsTask()` does neither. Pass the command's `CommandFlags` as a second argument if it can be fire-and-forget; such a task carries no state.

`Blocking()` for the synchronous methods and `AsTask` for the `Task` ones are the two halves of serving a legacy surface from a group.

### Several commands on one server

Some conversations have to stay on one server: a cursor that only the node which created it knows about, say, or a read that must follow a write to the same replica. Each send is routed on its own - by its keys, or to any suitable server if it has none - so on a cluster consecutive commands can land on different nodes. Pin the context first, with `WithServerFor`:

```csharp
var pinned = contoso.Context.WithServerFor(RedisKey.Null, flags); // no key: any server the flags allow
var cursor = await new ContosoCommands(pinned).OpenCursorAsync(...);
// ... later commands through `pinned` reach the same node
```

The server is chosen exactly as a send would choose it: by the key's slot (after any key prefix), and by the flags for primary or replica (`PreferReplica`, `DemandReplica`, ...). Pass `RedisKey.Null` when the conversation has no key. The pinned context keeps everything else - the database, the key prefix, `Blocking()` - so the synchronous and `Task` forms above work through it unchanged. A pinned send does not follow a `MOVED` or retry elsewhere: if the node goes away, so does the conversation, which is what a server-side cursor needs. A batch or transaction is returned as it is, because it routes when it is executed, not per command.

### Blocking commands

A command that waits on the server (a blocking pop, a stream read with `BLOCK`, a module's own blocking command) must not be sent on the shared connection, which would stall every other caller behind it. Take a dedicated connection for the call instead, and send on that; this is exactly how the built-in `Blocking*` methods are written:

```csharp
[Resp("BLMOVE")]
private static partial RespCommand BlMove { get; }

[Resp("RIGHT", "LEFT")]
private static partial RespFragment RightLeft { get; }

public static async ValueTask<RedisValue> BlockingTakeAsync(this ContosoCommands contoso,
    RedisKey source, RedisKey destination, TimeSpan timeout, CancellationToken cancellationToken = default)
{
    await using var lease = await new RespDatabaseContext(contoso.Context).LeaseConnectionAsync(source, cancellationToken: cancellationToken);
    return await ((RespContext)lease.Database).SendAsync<RedisValue>(
        $"{BlMove}{source}{destination}{RightLeft}{timeout:sblock}", cancellationToken: cancellationToken);
}
```

- The lease is routed by the key exactly as the command would be, keeps the context's database and key prefix, and comes from a small pool per server, capped by `ConfigurationOptions.MaxLeasedConnections`.
- Commands on a lease are not timed out by the client: the block time is the server's, and the token is the way out. Cancelling releases the server side with `CLIENT UNBLOCK` when the lease is disposed, so the connection can be reused.
- Called from a context that is already on a lease, `LeaseConnectionAsync` hands back that same connection without taking another slot, so your method composes with a caller's own lease.
- A batch or transaction refuses to lease (it has no connection until it executes); so should your blocking command.

This is experimental ([SER104](exp/SER104)).

### Announcing your library

Redis records which client library each connection belongs to (`CLIENT SETINFO`, shown in `CLIENT LIST` as `lib-name` and `lib-ver`). A library built on this one can report itself beside it - never in place of it, so the server still sees which StackExchange.Redis version is connecting. Which of the two ways to use depends on how your library meets the connection.

Either way, describe your library once, as a `ClientLibrary` in a static field. Its constructor applies the rules - what the server accepts, and `/`, which separates libraries, becoming `-` - so reporting it later is only a lookup. Give it a version, or a type from your assembly to take the version from (its file version, else its assembly version, as for this library's own):

```csharp
private static readonly ClientLibrary Library = new("NRedisStack", typeof(SearchCommands));
```

**Your library is handed a connection, or a database from it** - a command library such as NRedisStack. Report yourself from wherever you first see the multiplexer:

```csharp
public static RespSearch Search(this IDatabase db)
{
    db.Multiplexer.TryAddLibrary(Library);
    // ...
}
// lib-name SE.Redis/NRedisStack, lib-ver 4.0.0/1.2.0
```

The first call does the work; every later call with the same instance is a lock-free lookup that changes nothing and returns `true`, so calling it on each use is fine - there is no need for a static "already done" flag, which would be wrong anyway once a process has more than one multiplexer. It returns `false` for a multiplexer this library did not make (a test double, say).

**Your library configures the connection** - for example, a package that sets up Entra ID authentication, which runs before any multiplexer exists. Ship an options provider and override `AdditionalLibraries`; the libraries it lists are reported from the very first handshake, with no call to make:

```csharp
public class ContosoOptionsProvider : AzureOptionsProvider
{
    private static readonly ClientLibrary Library = new("Contoso.Redis", typeof(ContosoOptionsProvider));

    public override IEnumerable<ClientLibrary> AdditionalLibraries => [.. base.AdditionalLibraries, Library];
}
// lib-name SE.Redis/Contoso.Redis, lib-ver 4.0.0/3.1.0
```

Call the base and add to it, so that a provider derived from another keeps what that one reports.

Either way, every connection is told, including those made later and those that reconnect, and on a connection group every member, including members added later. Several libraries are listed in name order, with their versions in the same order; the first version given for a name is the one reported.

Do not send `CLIENT SETINFO` yourself: it reaches one connection, and the next handshake on that connection puts this library's name back.

`AddLibraryNameSuffix` remains for a usage marker with no version (`SE.Redis-DC`); suffixes follow the libraries (`SE.Redis/Contoso-DC`).

### What you do not have to do

Handled for you, on every command written this way:

- **cluster slot** - computed from the keys in the request, with a loud failure if they disagree
- **key prefixes** - a `WithKeyPrefix`/`AppendKeyPrefix` context rewrites your keys without your code knowing
- **command map** - renaming and disabling apply to known command names
- **RESP2 vs RESP3** - one request; the reader copes with both spellings of the reply
- **pipelining, the backlog, reconnects, timeouts** - the same path as every built-in command

Supporting both majors
---

If your package targets 3.x as well as 4.0, level 1 is the common denominator: `ExecuteResp` exists in both, with the same signature and the same `RespResult`. A surface of your own can then be added for 4.0 callers behind a `#if`, over the same request-building code, rather than being a second implementation.

The samples on this page are compiled and run as tests (`RespExtensionAuthorTests`), so they do not rot. `SUBSTR` stands in for the module command you would actually be adding: it is a real server command this client has no API for - not even a `RedisCommand` entry - so it exercises the unknown-command path exactly as `JSON.GET` would.
