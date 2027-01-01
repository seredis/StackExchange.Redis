# resp-benchmark

A command-line RESP benchmark client in the shape of `redis-benchmark`: the same core options, the same default
test suite, and output in the same formats (full, `-q`, `--csv`). The difference is that it measures
StackExchange.Redis used the way an application uses it, rather than raw buffers on a socket, and it reports
allocations and GC alongside throughput and latency. It is mostly for the library's own team.

```bash
dotnet tool install -g RESPite.Benchmark

# the default suite: 50 clients, 100,000 requests per test, one shared multiplexer
resp-benchmark

# pipelined 64 deep, random keys over 1M, just SET and GET, one line per test
resp-benchmark -P 64 -r 1000000 -t set,get -q

# each client on its own leased connection, for 10 seconds per test, CSV
resp-benchmark --lease --duration 10 --csv

# a custom command; the first argument is the key
resp-benchmark -r 1000 --key-arg 0 -- HINCRBY h:__rand_int__ field 1
```

## The three axes

- **Connections**: `--mux [k]` (default k=1) shares k multiplexers between all clients; `--lease` gives each client
  its own leased connection (experimental, SER104), which is the nearest thing to `redis-benchmark`'s `-c`.
- **Pipelining**: `-P n` keeps n commands in flight per client. `--pipeline window` (default) issues a new command
  as each one completes; `--pipeline batch` sends n at a time as a batch and waits for all of them.
- **API**: `--api group` (default) uses the command groups (`db.Strings.SetAsync(...)`); `--api raw` sends
  pre-declared commands with `SendAsync` and skips the reply; `--api classic` uses `IDatabaseAsync`.

## Keys

As in `redis-benchmark`, `__rand_int__` is left as it is unless `-r` is given, when it becomes a 12-digit random
number below the keyspace length. Each client has its own seeded generator (`--seed`). Up to 1,000,000 keys are
formatted once and pooled (`--keys pooled`, the default), so that key formatting is not measured; `--keys format`
formats per command.

In a cluster, each client is given a primary in turn and a hash tag that routes to it (from `IServer.InventKey`).
Random keys stay untagged under `--mux`, so they spread across every shard; fixed keys (`mylist`, ...) and MSET's keys
carry the tag. Under `--lease` every key carries the client's tag, since a lease is one connection to one node.

## Options

Connection: `-h`, `-p`, `-a`, `--user`, `--dbnum`, `-3`, `--tls`, `-u <uri>`, and `--config <string>` for anything
else, as a StackExchange.Redis configuration string.

Load: `-c`, `-n`, `--duration <secs>`, `--warmup <secs>` (default 1), `-d`, `-P`, `-r`, `--seed`.

Tests and output: `-t` (with `ping` and `lrange` as groups), `-q`, `--csv`, `--precision`, `-e`, `-l`, `--keep`.
`PING_INLINE` is not offered: the library never sends inline commands.

Each test sends one command on its own before it starts. If the server refuses it, or refuses the setup, the test
is reported as skipped with the server's error and the run moves on. That is how a server that does not implement
every command in the suite (Garnet and `XADD`, for example) is handled. With `--csv`, the skip goes to stderr and
no row is written.

## Building against other versions

`dotnet build /p:TargetVer=3` (or `2`) builds against that package instead of this repository's source, with the
classic API only. `/p:IncludePreviewTargets=true` adds a `net11.0` target with .NET 11 runtime-native async on, in
both this tool and the library; add `/p:DisableRuntimeAsync=true` for the control build. The banner says which.

`--alloc-types` ranks what each test allocates, by type, from the runtime's sampled allocation events; the figures are
estimates in bytes per operation, good for finding the culprit rather than for exact accounting. Every test reports
client CPU as cores kept busy.

A DEBUG build says so in its banner, and prints RESPite's internal counters after each test.
