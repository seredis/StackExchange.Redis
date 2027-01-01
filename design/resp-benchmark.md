# resp-benchmark: a clean-slate rewrite (draft)

Status: proposed. The implementation follows in this PR once the design is agreed.

## Goal

`resp-benchmark` (`src/RESPite.Benchmark`) is meant to be the .NET counterpart of `redis-benchmark`: the same
tests, the same options where they make sense, and numbers that can be compared. It was written in the v2 days and
has grown by accretion. This replaces it, in place, keeping the tool name.

Two things separate it from `redis-benchmark` by design:

- **It measures the library, used the way people use it.** `redis-benchmark` writes pre-formatted RESP into raw
  buffers; that measures the server and the network, which is its job. This tool's job is to measure what a .NET
  caller pays on top of that, so every command goes through the public API: group methods by default, a raw
  `SendAsync` path, and the classic `IDatabase`.
- **It reports what matters for a library**: allocations and GC collections per test, beside throughput and latency.

## What is wrong with the current tool

Reasons to start again rather than fix it in place:

- **`__rand_int__` is never replaced.** It goes to the server literally, so every "random" key is the same key: `SET`
  and `GET` touch one key, and `SADD`/`HSET`/`ZADD` keep updating a single member instead of growing the collection.
  There is no `-r`.
- **The queue pipeline never waits.** It compares the queue length with the per-client operation count instead of
  the pipeline depth, so each client puts its whole run in flight at once, whatever `-P` says.
- **Throughput only.** No latency distribution, no error count, nothing on allocations.
- **Smaller things:** `-n / -c` rounds down silently, warm-up is a single call, and the non-multiplexed mode creates a
  multiplexer per client, which is not what anyone would deploy and not what `-c` means to `redis-benchmark`.

## Shape

A run is one **connection model**, one **pipeline mode** and one **API**, applied to a list of **tests**. The three
settings are independent, so any combination can be measured, and the banner states all three.

### Connection models

| Option | Meaning |
|---|---|
| `--mux [k]` (default, k = 1) | All `-c` clients share `k` multiplexers, assigned round-robin. This is how the library is meant to be used, and the number that measures multiplexing. |
| `--lease` | Each client leases its own connection (`LeaseConnectionAsync`, SER104) from one multiplexer and holds it for the run. This is what `-c` means to `redis-benchmark`: one connection per client, with no multiplexer per client. `maxLeased` is raised to `-c` automatically. |

A client is an async loop, not a thread. `redis-benchmark --threads` has no equivalent, since the thread pool decides;
`--threads` is accepted and ignored with a note.

### Pipeline modes

`-P n` sets the depth; `-P 1` (the default) is one command at a time, awaited before the next.

| Option | Meaning |
|---|---|
| `--pipeline window` (default when `-P` > 1) | A sliding window: up to `n` commands in flight per client; when the window is full, await the oldest before issuing the next. This is the old "queue" mode, done properly. |
| `--pipeline batch` | Compose `n` commands into a `RespBatch` (`IBatch` for the classic API), execute it, await all `n`. This is what `redis-benchmark -P` does. |

Latency is timed per command, from issue to completion. In batch mode that includes the time spent waiting for the
rest of the batch to be composed, which is also true of `redis-benchmark` and is stated in the output.

### APIs

| Option | Meaning |
|---|---|
| `--api group` (default) | The v4 command groups: `db.Strings.SetAsync(key, value)`. |
| `--api raw` | `SendAsync` on the context, with the command and its reply handler declared once and reused; the same path a custom command (below) uses. |
| `--api classic` | `IDatabase`/`IDatabaseAsync` over the same core. Cheap to keep, useful because most callers are on it, and it is the only API that compiles against an older package (see "Older versions"). |

Leases and `RespBatch` exist only for `group` and `raw`; `classic` uses `IBatch` and, for `--lease`, falls back to
a multiplexer per client with a warning in the banner.

## Keys and values

- **`-r <keyspacelen>`** replaces every `__rand_int__` in a key or member with a random number in `[0, keyspacelen)`,
  formatted as 12 zero-padded digits, as `redis-benchmark` does. Without `-r` the placeholder is left as it is, so
  the key is fixed (`key:__rand_int__`); that matches `redis-benchmark` too, and is the default there.
- **Each client has its own random generator**, seeded from `--seed` (default: fixed) and the client index, so a run is
  repeatable and clients do not contend on a shared `Random`.
- **Keys are pooled by default**: with `-r` at most 1,000,000, the distinct `RedisKey` values are built once, before
  timing, and picked by index. That keeps key formatting out of the allocation figures, which otherwise would be
  mostly the harness's strings. `--keys format` builds each key per command instead, as a caller doing
  `$"user:{id}"` would; beyond 1,000,000 keys that is the only mode.
- **`-d <size>`** sets the value size (default 3). The value is one shared, seeded buffer of printable ASCII, as now.
  `__data__` in a custom command stands for it.

## Tests

The `redis-benchmark` defaults, with the same names and the same meaning. `-t` takes a comma-separated,
case-insensitive list, as there, including its group names: `ping` for the ping tests and `lrange` for all four
`LRANGE_*`.

| Test | Command | Notes |
|---|---|---|
| `PING_MBULK` | `PING` | `PING_INLINE` is not offered: the library never sends inline commands. |
| `SET` / `GET` | `SET key:__rand_int__ <data>` / `GET key:__rand_int__` | |
| `INCR` | `INCR counter:__rand_int__` | |
| `LPUSH` / `RPUSH` / `LPOP` / `RPOP` | on `mylist` | |
| `SADD` / `SPOP` | `SADD myset element:__rand_int__` / `SPOP myset` | |
| `HSET` | `HSET myhash element:__rand_int__ <data>` | |
| `ZADD` / `ZPOPMIN` | `ZADD myzset <score> element:__rand_int__` / `ZPOPMIN myzset` | The score is `0`, or `__rand_int__` under `-r`, as there. |
| `LRANGE_100` … `LRANGE_600` | `LRANGE mylist 0 <n-1>` | `redis-benchmark` fills the list with a timed `LPUSH (needed to benchmark LRANGE)` run; here it is filled to 600 elements, untimed, if it is shorter. |
| `MSET` | 10 keys, `key:__rand_int__` | |
| `XADD` | `XADD mystream * myfield <data>` | |

**Custom commands**, as `redis-benchmark` allows: everything after `--` is one command, sent through the raw path, with
`__rand_int__` and `__data__` substituted, for example `resp-benchmark -r 100000 -- SET user:__rand_int__ __data__`.
Arguments are treated as values, so the command is not routed by key in a cluster; `--key-arg <i>` names the argument
that is the key.

Tests that need a populated key (`GET`, the pops, `LRANGE_*`) populate it first, outside the timing, rather than
depending on an earlier test having run, which the current tool does through its "required for" chain. Keys are
deleted at the end of the run unless `--keep` is given.

## Cluster

The library routes by key, so most of this comes for free; the tool only has to stop everything landing on one
shard.

**Tags come from the library.** `IServer.InventKey(prefix)` returns a random key that routes to that server. Client
`i` is assigned primary `i mod primaries`, asks it for a key once, at startup, and uses that key as its hash tag
(`mylist{<invented>}`). So clients are spread evenly across the primaries by construction, without the tool
carrying a slot-to-tag table of its own, which is what `redis-benchmark --cluster` does.

- **`--mux`**: random keys are left untagged, since they already spread across shards; that is the realistic case.
  The fixed keys (`mylist`, `myset`, …) and `MSET`'s ten keys carry the client's tag, so `MSET` stays in one slot and
  the fixed-key tests are spread across shards rather than all landing on one.
- **`--lease`**: a lease is tied to one endpoint and follows a `MOVED` only once. So the client leases by its tag, and
  *every* key it uses carries the tag, random ones included.
- The banner reports the number of primaries and how many clients landed on each.

Where this does not help, and the docs say so:

- **Under `--lease`, a client's random keys all share one slot.** That is what keeps them on the leased node, but it is
  a narrower spread than the same keys would have under `--mux`: many keys, one slot per client. Fine for throughput,
  not representative of a keyspace spread across slots.
- **The assignment is made once, at startup.** If slots move during the run (a resharding, a failover), a `--mux`
  client follows, since the library re-routes; a `--lease` client follows one `MOVED` to the new owner and then
  reports errors. The tool counts and reports them; it does not re-assign.
- **Custom commands** are only routed by key if `--key-arg` says which argument is the key, and are tagged only then.

`--cluster` is detected from the server rather than required; the option is accepted for `redis-benchmark` parity.

## Measurement

- **Warm-up first**: `--warmup <seconds>` (default 1) runs the test untimed, so JIT tiering and connection setup are
  out of the numbers.
- **Then either `-n <requests>`** (default 100,000; the remainder after dividing by `-c` goes to the first clients, so
  exactly `n` run) **or `--duration <seconds>`**.
- **Latency**: each client records into its own histogram (no sharing, so no contention), merged at the end. The
  histogram is our own, log-linear: buckets of microseconds with about 1% relative error, from 1 µs to several
  minutes, in a few kilobytes. No package dependency.
- **Errors**: counted per test. `-e` prints the first few server errors, as `redis-benchmark` does; without it, a test
  with errors says how many.
- **Allocations and GC**: `GC.GetTotalAllocatedBytes` and the gen0/gen1/gen2 collection counts, read before and after
  the timed phase, reported as bytes per operation and collections per test. These are process-wide, so they include
  the harness; the harness is written to allocate nothing per command in steady state, so what is left is the
  library's cost (plus key formatting, under `--keys format`).

Closed-loop, like `redis-benchmark`: a client waits for a reply before issuing more than its window allows, so a slow
server slows the offered load and the latency figures understate what an open-loop caller would see (coordinated
omission). The docs say so. An open-loop mode with a target rate (`--rps`) is a possible later addition.

## Output

Modelled on `redis-benchmark` 7, so the two can be read side by side:

```
====== SET ======
  100000 requests completed in 1.23 seconds
  50 parallel clients (mux: 1 multiplexer; pipeline: window 16; api: group)
  3 bytes payload

Summary:
  throughput summary: 81300.81 requests per second
  latency summary (msec):
          avg       min       p50       p95       p99       max
        0.328     0.096     0.311     0.471     0.679     2.831
  allocations: 48 bytes/op; gc: gen0 12, gen1 0, gen2 0
```

- `-q`: one line per test, `SET: 81300.81 requests per second, p50=0.311 msec`.
- `--csv`: `redis-benchmark`'s columns (`test, rps, avg_latency_ms, min_latency_ms, p50_latency_ms, p95_latency_ms,
  p99_latency_ms, max_latency_ms`), then ours (`bytes_per_op, gen0, gen1, gen2, errors`).
- `--precision <digits>` for the latency columns, as there.
- `-l` loops the whole run.

The banner at the start names the library and server versions, the protocol, and the three settings.

### DEBUG builds

A DEBUG build prints `### DEBUG build: numbers are not representative ###` at the start, and after each test
reports RESPite's `DebugCounters` (reads, discards, buffers created, recycled, pinned and leaked), read and reset per
test.

## Connection options

`-h`, `-p`, `-a <password>`, `--user`, `--dbnum`, `-3` (RESP3), `--tls` and `-u <uri>` are shortcuts: each sets part of
one `ConfigurationOptions`. `--config "<configuration string>"` sets it directly, so anything the library supports can
be passed without a new option here. Given both, the shortcuts apply on top.

## Older versions

Not a requirement, but kept where it costs nothing: the csproj keeps `-p:TargetVer=3` (and `2`), which builds against
the package instead of the source. Everything v4-only (the groups, `raw`, leases, `RespBatch`, the DEBUG counters) sits
behind the existing `NEWCORE` symbol, so those builds offer `--api classic` and `--mux` only. The v1 StrongName build
goes.

## .NET 11 runtime async

Runtime-native async is a build-time choice only: the `DOTNET_RuntimeAsync` environment variable of the previews is
gone, and what remains is the `runtime-async=on` compiler feature plus the assembly attribute (`RuntimeAsync.cs`),
neither enough alone. The tool reuses the library's opt-in, `/p:IncludePreviewTargets=true`, which adds `net11.0`
to both with runtime async on, and `/p:DisableRuntimeAsync=true` for the control build. Both are global properties,
so the referenced library is built the same way as the tool, and the banner reports both. RESPite has no `net11.0`
target, so its own async methods keep compiler state machines in either build.

## Dropped

- `+m`/`-m` (replaced by `--mux`/`--lease`), `--batch`/`--queue` (replaced by `--pipeline`).
- `-w` (write mode) and `+x`/`-x` (cancellation), both internal experiments from the v3 work.
- `--basic` (a loop of typical operations); a custom command or `-t` covers what it was for.
- `--old`/`--new` (replaced by `--api`).

## Structure

- `Program.cs` - parse, run, loop.
- `Options.cs` - the command line, including the `redis-benchmark` spellings.
- `Runner.cs` - warm-up, timed phase, the per-client loops for each pipeline mode, the GC and allocation reads.
- `Drivers/` - one per API (`group`, `raw`, `classic`): how a test's command is issued on a client, and how a batch
  is begun and executed.
- `Clients.cs` - the connection models, and cluster tag assignment.
- `Tests.cs` - the test table: name, key templates, setup, and the command for each driver.
- `KeySource.cs` - template parsing, `__rand_int__` substitution, the pooled and formatted modes.
- `LatencyHistogram.cs`, `Report.cs` - recording, merging, percentiles, and the three output formats.

Unit tests for the parts that need no server (template substitution, the histogram's percentiles, option parsing) go in
a small test project beside it; the tool itself is exercised against the local topology, standalone and cluster.

## Open questions

- **Default connection model.** `--mux` is how the library should be used; `--lease` is what `redis-benchmark`'s
  numbers mean. This proposes `--mux` as the default, so the headline number is the idiomatic one.
- **Default key mode.** Pooled keys make the allocation figure the library's alone; formatted keys are closer to a real
  caller. This proposes pooled.
