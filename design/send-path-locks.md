# One lock per command on the send path

**Status: proposal, 2027-01-01.** Nothing here is built yet, apart from the first step (#3603).

## The problem

With many callers sharing one multiplexer, the send path convoys. Profiling GET with 50 callers at
P64 on a single multiplexer (`resp-benchmark`, Release, `dotnet-trace` thread-time samples with parked
stacks removed) put about three quarters of the busy CPU in `Monitor.Enter_Slowpath`: threads spinning
on a lock rather than doing work. Four multiplexers carrying the same load used roughly half the CPU per
command, and on Linux delivered about twice the throughput.

Every command takes three locks, all belonging to the same endpoint:

1. **Routing.** `RespConnectionManager.EndpointForAny` asks `RespEndpointExecutor.IsConnectedNow`, which
   took `_sync` to read one reference and one flag. Fixed by #3603, which makes it a volatile read.
2. **`RespEndpointExecutor.Dispatch`** takes `_sync` to decide between writing now and backlogging. It
   reads `_disposed`, `_connection`, `_writeSlotHeld` and `_handoffHold`.
3. **The connection's write lock**, in `RespConnection.Send`.

The experimental `CombineWrites` flag was written for the third lock. A sender that finds the write lock
busy leaves its command in an inbox for the holder, instead of waiting. **It never engages for normal
traffic**, though. On a server that supports databases, `RespEndpointExecutor.Send` always uses the
`SELECT`-aware overload `RespConnection.Send<TState>(..., preamble, ...)`, even in database 0, and that
overload's `EnterWrite()` is a plain `Monitor.Enter` whatever the flag says.

Forcing the plain overload (unsafe, as an experiment) made combining engage, but throughput did not
move: the convoy shifted to locks 1 and 2, which took 48% and 42% of the lock samples. **The locks
have to go together.** Removing one only moves the queue to the next.

## What lock 2 protects

`Dispatch` needs one consistent answer to "may this command be written now?". The answer is no, and the
command goes to `_backlog`, when any of these holds:

- the executor is disposed;
- there is no live connection;
- the **write slot** is held (`_writeSlotHeld`): a contiguous run, or a conditional transaction between its
  watches and its `MULTI`, owns the write side. The rule (see the remarks on `_writeSlotHeld`) is that
  *whoever holds the slot goes ahead of everything issued after they took it*, and nothing is written
  inside a conditional transaction's pause;
- a **handoff hold** stands (`_handoffHold`), for caller work: a `MOVING` handoff is draining the
  connection, and new work waits for its replacement.

The first two don't need `_sync`. Reading them is a snapshot either way, and a send onto a connection
that closed in between is refused by `RespConnection.Send` and already handled by `OnSendRefused`.

The slot and the hold are the hard part. With no lock, a sender can read "not held", be descheduled,
and write after a run has taken the slot: that is the overtaking bug the slot exists to prevent.

## Proposal: re-check under the write lock

Every write already takes the connection's write lock, and the `SELECT` decision already runs inside
it, as the preamble callback (`RespEndpointExecutor.Selector.Preamble`). So that callback is the one place
where "may I still write?" can be answered atomically with the write itself.

1. **Fast path in `Dispatch`, no `_sync`.** Read a single volatile `int _sendBlockers` (bits: disposed,
   slot held, hold) and `Volatile.Read(ref _connection)`. If nothing blocks and the connection is live, go
   straight to `Send`. Otherwise take the existing locked path, unchanged.
2. **Every state change that blocks sends is published in `_sendBlockers` before it takes effect.**
   Taking the slot, starting a hold and disposing are already done under `_sync`; each also sets its bit,
   with an interlocked or volatile write, before releasing `_sync`.
3. **The guard runs under the write lock.** The preamble callback becomes a guard as well. It first checks
   `_sendBlockers` and refuses if anything is set (the connection doesn't write the command), and only then
   decides the `SELECT`. A refused send goes back through the locked path into the backlog, exactly as
   `OnSendRefused` handles a closed connection today.

   Why this is enough: a run that takes the slot sets its bit before it writes anything, and its writes
   take the same write lock. A racing sender either took the write lock *before* the bit was set (so it
   was issued, and written, before the run existed: correct) or *after* (so it sees the bit and backlogs:
   correct). It can no longer slip in between.
4. **Every send goes through the guarded overload**, not only those that need a `SELECT`. The guard is a
   static callback over a struct, so it costs no allocation; the plain overload remains for callers with
   no endpoint state (leases, the handshake).

### Making the guarded send combinable (lock 3)

For `CombineWrites` to help, the guarded overload has to be able to leave its command in the inbox too.
The guard and the `SELECT` then run when the holder *drains* the entry, not when it is queued:

- An inbox entry carries its database (or `-1`) alongside `(message, token)`.
- `RespConnection` (RESPite, which knows nothing of databases) gets a protected virtual hook, invoked
  under the write lock for each drained entry. It returns the preamble to write first, or says "refuse".
  `RespClientConnection` overrides it with today's `Selector` logic plus the guard.
- A refused entry cannot be handed back to the endpoint from under the write lock, because that would take
  `_sync` inside the write lock. The holder collects refused entries and returns them after it releases
  the write lock, through a callback that backlogs them in order.
- Ordering still holds. Everything that takes the write lock drains the inbox first, so a refused entry
  was issued before anything written after it; it is backlogged ahead of later arrivals, and the backlog
  drains in order.

Only once all three locks are gone is it worth measuring `CombineWrites` as a default. Before that,
the measurement can't show its effect.

## Open questions, to settle before building

- **Lock order.** The design needs "never take `_sync` while holding a connection's write lock". I
  believe that already holds (`Dispatch` and `OnSendRefused` release `_sync` before sending), but it has
  to be verified across every path, including the transaction hand-off hooks that run inside the
  connection.
- **`_backlog` non-empty with nothing blocking.** Today `Dispatch` writes directly even if a backlog drain
  is in progress; the fast path keeps that behaviour exactly. Confirm that is intended, rather than
  something the lock was incidentally ordering.
- **Internal traffic during a hold.** `ShouldHoldForHandoff` exempts `InternalCallFlag` commands. The hold
  bit can't refuse those in the guard, so the guard needs the command's flags (it has the operation).
- **Leases.** A leased connection has one owner and no slot; confirm it takes the plain overload and
  none of this applies.
- **Tests.** The existing overtaking tests (`BatchTests.TestBatchSent`, the conditional-transaction
  tests) are the ones that must keep passing. A stress test that races sends against slot acquisition,
  asserting arrival order at an in-process server, should come first, so the change has something to
  fail against.

## Measuring

`resp-benchmark -c 50 -P 64 --mux 1` versus `--mux 4`, comparing throughput and `client cpu`. Measure
on Linux as well as Windows. On Windows to Docker, the server and network path cap throughput, so the
gain shows up only as client CPU there.
