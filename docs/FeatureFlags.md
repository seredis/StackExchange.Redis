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
