# Feature flags

A few behaviours are switched by *feature flags* rather than configuration. They are process-wide, they apply to
connections made after they are changed, and they are meant for support and benchmarking more than for everyday
tuning - which is why they are not on `ConfigurationOptions`.

Set one in code, early in application startup:

```csharp
ConnectionMultiplexer.SetFeatureFlag("LargeReceiveBuffer", false);
```

or from the environment, which needs no code change: flag `Foo` reads `SEREDIS_FOO`, with `1`/`true`/`yes` to set
it and `0`/`false`/`no` to clear it (so `SEREDIS_LARGERECEIVEBUFFER=0`). The environment is read once, when the
library starts; `SetFeatureFlag` in code overrides it. Names are not case-sensitive, and
`ConnectionMultiplexer.GetFeatureFlag` reports the current state.

A flag can also be given a number: any non-zero integer turns it on and is kept as its value, and zero turns it
off. Only some flags use the value (below); the others just treat non-zero as on.

```csharp
ConnectionMultiplexer.SetFeatureFlag("LargeReceiveBuffer", 4 * 1024 * 1024); // or SEREDIS_LARGERECEIVEBUFFER=4194304
```

Setting a flag with `true` (or `1`/`true`/`yes` in the environment) puts it back to its default value.

| Flag | Default | What it does |
| --- | --- | --- |
| `PreventThreadTheft` | off (on under classic ASP.NET) | Stops the reader running your continuations inline, which a synchronous `SynchronizationContext` would otherwise make it do; see [Thread Theft](ThreadTheft). |
| `DedicatedThreads` | off | Reads and writes on threads the library owns, rather than the thread-pool; see [Sync over async](SyncOverAsync). |
| `SingleReadLoop` | off | Reads and parses on one loop, rather than filling from the socket and parsing separately. |
| `CombineWrites` | off | Experimental: a send that finds the write lock busy leaves its command for the lock holder to write. |
| `InlineSends` | on | A caller whose request is alone in flight sends it itself, rather than waking the writer. |
| `LargeReceiveBuffer` | on, Windows only | Gives TCP sockets a fixed receive buffer: 1MiB, or the flag's value in bytes; see below. |
| `BatchCompletions` | off | Runs the continuations one read completes as a few thread-pool work items rather than one each: 8 per work item, or the flag's value; see below. .NET 8 and later. |

## `LargeReceiveBuffer`

On Windows, a connection with a lot of reply data in flight at once - many concurrent callers reading values of
8KiB or more - can stall for about 15ms at a time: the receive window fills while replies are being parsed, the
server stops sending, and Windows takes about a timer tick to start it again. A fixed 1MiB receive buffer keeps
the window from filling. Measured on loopback against Garnet, with 64 callers reading 16KiB values:

| Receive buffer | ops/s | p99 |
| --- | ---: | ---: |
| auto-tuned (the operating system's default) | 51,664 | 15.3ms |
| 1MiB (`LargeReceiveBuffer`) | 164,515 | 0.63ms |

It is off elsewhere because fixing the size turns off the operating system's auto-tuning, and on Linux the size
is capped by `net.core.rmem_max` (about 208KiB by default), so it would make the window smaller rather than larger.

To use a different size, or to fix one on another platform, give the flag a number of bytes:
`SetFeatureFlag("LargeReceiveBuffer", 4 * 1024 * 1024)`, or `SEREDIS_LARGERECEIVEBUFFER=4194304`. Zero, or any
negative number, sets no size at all - the operating system's own, as before this flag existed. Per connection,
`ConfigurationOptions.BeforeSocketConnect` runs after the socket is created, so a size set there has the last word:

```csharp
options.BeforeSocketConnect = (endpoint, connectionType, socket) => socket.ReceiveBufferSize = 4 * 1024 * 1024;
```

Unix domain sockets are never affected.

## `BatchCompletions`

A reply's continuation - the code after your `await` - never runs on the thread that reads the socket, so each one
is queued to the thread-pool as its own work item. A busy connection completes dozens of replies per read, and each
work item can wake a pool thread that runs one short continuation and then spins, idle, before it sleeps again; with
many concurrent callers that spinning is a large part of the client's CPU. With this flag on, the continuations one
read completes are queued in chunks, and a pool thread runs a chunk's continuations one after another. They still
never run on the reader.

Measured against Garnet with 64 concurrent callers, CPU per operation, throughput in brackets:

| | `INCR` | `GET` 1KiB | `GET` 8KiB |
| --- | ---: | ---: | ---: |
| Linux (Docker Desktop VM), off | 9.5us | 12.3us | 32.6us |
| Linux (Docker Desktop VM), on | 7.5us (-2%) | 11.1us (-3%) | 25.5us (+9%) |
| Windows, off | 6.4us | 7.3us | 15.8us |
| Windows, on, with `SingleReadLoop` | 4.0us (+3%) | 5.1us (+4%) | 13.7us (+4%) |

A caller with one request at a time completes one reply per read, so there is nothing to batch, and it is unaffected.

The cost is that continuations in one chunk share a thread: one that blocks - synchronously waiting on another task,
say - holds up the rest of its chunk until a watchdog gives the chunk another thread, which takes 50-100ms. Only
continuations the thread-pool would have run anyway are batched; one that resumes on a captured
`SynchronizationContext` or `TaskScheduler` is dispatched as before.

On Windows, an application that sets `System.Threading.ThreadPool.UseWindowsThreadPool` does not need this flag,
and is better off without it: that thread-pool does not spin the same way, and there the flag measured 5-15% slower.

