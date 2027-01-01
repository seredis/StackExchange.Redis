using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using RESPite.Operations;
using StackExchange.Redis.Protocol;

namespace StackExchange.Redis
{
    /// <summary>
    /// An executor that accumulates commands and sends them as one run.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is what design notes section 3c predicted, and it is worth noting how much is missing.</b>
    /// The earlier attempt needed a <c>TaskCompletionSource</c> per element, a
    /// <c>Span&lt;ValueTask&lt;RespPayload&gt;&gt;</c> out-parameter, and a scatter-back into caller
    /// positions - all to answer "how does element 3 of 5 get its result out?". It does not arise here:
    /// element 3 <i>is</i> an operation, whose completion is itself. There is nothing to hand back, so
    /// there is no return channel to design.
    /// </para>
    /// <para>
    /// <b>Grouped by slot, not by server.</b> Grouping by server races a reshard - the map can change
    /// between grouping and writing, and a group would then be split across nodes with no way to tell.
    /// A slot is a property of the keys themselves and cannot move underneath the grouping; where that
    /// slot currently lives is resolved once, at dispatch.
    /// </para>
    /// <para>
    /// <b>...and by primary/replica preference</b>, which is a property of the command in the same way. A read that
    /// asks for a replica goes to one, as it does outside a batch.
    /// </para>
    /// </remarks>
    /// <summary>A queued operation, and the token of the life that was queued.</summary>
    /// <remarks>
    /// A batch or transaction acts on its queue long after composing it - writing it, failing it, cancelling it,
    /// handing <c>EXEC</c>'s results out - and an element can complete in between (cancelled through its token),
    /// be consumed, and have its pooled instance rented for somebody else's command. Acting through the instance's
    /// CURRENT token would act on that stranger; acting through the token captured here makes a stale element a
    /// no-op. The connection's pending queue keeps its tokens for the same reason (see <c>RespRunEntry</c>).
    /// </remarks>
    internal readonly struct QueuedOperation(RespPayloadOperation operation, short token)
    {
        public readonly RespPayloadOperation Operation = operation;
        public readonly short Token = token;

        /// <summary>Queue an operation as it stands now: its current life.</summary>
        public static QueuedOperation Of(RespPayloadOperation operation) => new(operation, operation.Token);

        /// <summary>The element as a connection writes it.</summary>
        public RespRunEntry Entry => new(Operation, Token);

        public void Deconstruct(out RespPayloadOperation operation, out short token)
        {
            operation = Operation;
            token = Token;
        }

        /// <summary>A run of these, as a connection writes them, in a rented array; give it back with <see cref="ReturnRun"/>.</summary>
        /// <remarks>Rented because a connection reads a run only while writing it, and keeps nothing of it.</remarks>
        internal static RespRunEntry[] RentRun(List<QueuedOperation> operations)
        {
            var count = operations.Count;
            var run = System.Buffers.ArrayPool<RespRunEntry>.Shared.Rent(count);
            for (var i = 0; i < count; i++) run[i] = operations[i].Entry;
            return run;
        }

        /// <summary>Give back a run from <see cref="RentRun"/>, once it has been written.</summary>
        internal static void ReturnRun(RespRunEntry[] run, int count)
        {
            Array.Clear(run, 0, count); // drops the operation references
            System.Buffers.ArrayPool<RespRunEntry>.Shared.Return(run);
        }
    }

    internal sealed class RespOperationBatchExecutor : RespExecutorBase
    {
        private readonly RespExecutorBase _inner;
        private readonly object _sync = new();
        private List<QueuedOperation>? _queue;
        private bool _sent;
        private readonly bool _reusable;
        private readonly bool _taskResults;

        /// <summary>Create a batch over an executor.</summary>
        /// <param name="inner">The executor the accumulated run is sent through.</param>
        /// <param name="reusable">
        /// Whether executing leaves the batch open for more. The shipped <see cref="IBatch"/> always was:
        /// <c>Execute</c> took what was pending and anything queued afterwards went into the next run, so
        /// code that holds one batch and executes it repeatedly is legitimate and must keep working. The
        /// <see cref="RespBatch"/> is execute-or-discard, and copies of it share this queue, so it
        /// stays one-shot.
        /// </param>
        /// <param name="taskResults">
        /// Whether each command's result is handed out as a <see cref="Task"/>, for a surface that returns one
        /// (<see cref="IBatch"/>); otherwise as the operation itself. See <see cref="SendTypedAsync{TResult}"/>.
        /// </param>
        internal RespOperationBatchExecutor(RespExecutorBase inner, bool reusable = false, bool taskResults = false)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _reusable = reusable;
            _taskResults = taskResults;
        }

        /// <summary>A spare queue, kept per thread; see <see cref="RentQueue"/>.</summary>
        [ThreadStatic]
        private static List<QueuedOperation>? t_spareQueue;

        /// <summary>A queue for a new run: this thread's spare, if it has one.</summary>
        /// <remarks>
        /// A deep batch grew a fresh list to its size every time (about half a kilobyte per 16 commands), and that is
        /// garbage that lives exactly as long as the batch - long enough, under load, to be promoted. The composing
        /// thread is the one that executes, and normally the one that finishes dispatching, so the list comes back to
        /// it at its grown size.
        /// </remarks>
        private static List<QueuedOperation> RentQueue()
        {
            var queue = t_spareQueue;
            if (queue is null) return [];
            t_spareQueue = null;
            return queue;
        }

        /// <summary>Keep a finished queue for this thread's next run; nothing may still be reading it.</summary>
        private static void ReturnQueue(List<QueuedOperation> queue)
        {
            if (queue.Capacity > 4096) return; // an outlier; let it go rather than hold it for ever
            queue.Clear(); // drops the operation references
            t_spareQueue = queue;
        }

        /// <inheritdoc/>
        /// <remarks>Yes: nothing leaves until the run does.</remarks>
        internal override bool Accumulates => true;

        /// <inheritdoc/>
        public override int Database => _inner.Database;

        /// <inheritdoc/>
        internal override System.Buffers.MemoryPool<byte>? RequestBufferPool => _inner.RequestBufferPool;

        /// <inheritdoc/>
        internal override IConnectionMultiplexer? ExposedMultiplexer => _inner.ExposedMultiplexer;

        /// <summary>Whether this batch has been executed or discarded; either way, nothing more will be sent.</summary>
        internal bool IsSent
        {
            get
            {
                lock (_sync) return _sent;
            }
        }

        /// <summary>How many commands are waiting to be sent.</summary>
        internal int Count
        {
            get
            {
                lock (_sync) return _queue?.Count ?? 0;
            }
        }

        /// <inheritdoc/>
        /// <remarks>Routing is the inner executor's; accumulating does not change where a key lives.</remarks>
        internal override RespExecutorBase? ResolveFor(in RedisKey key, RedisCommand command, CommandFlags flags)
            => _inner.ResolveFor(in key, command, flags);

        /// <inheritdoc/>
        internal override RespExecutorBase? ResolveForSlot(int slot, RedisCommand command, CommandFlags flags)
            => _inner.ResolveForSlot(slot, command, flags);

        /// <inheritdoc/>
        public override ValueTask<EndPoint?> IdentifyEndpointAsync(RedisKey key, CommandFlags flags, CancellationToken cancellationToken = default)
            => _inner.IdentifyEndpointAsync(key, flags, cancellationToken);

        /// <inheritdoc/>
        /// <remarks>
        /// <b>Yes, element by element.</b> A batch is independent commands sharing a write, not a unit: a command
        /// whose token fires before the batch is written completes as cancelled straight away and is left out of the
        /// run, and the rest are sent without it. Unlike a transaction there is no position to keep, since each
        /// command takes its own reply. One that fires after the write is too late; the server runs the command.
        /// </remarks>
        public override bool CanCancel => true;

        /// <inheritdoc/>
        public override RespPayload Send(in RespRequest request)
            => throw new NotSupportedException("A batched command cannot be waited on before the batch is executed.");

        /// <inheritdoc/>
        /// <remarks>
        /// The returned <see cref="ValueTask{TResult}"/> is real and awaitable <i>after</i>
        /// <see cref="ExecuteAsync"/> - awaiting it before then would wait for something that has not been
        /// asked for yet, which the operation reports rather than hanging.
        /// </remarks>
        public override ValueTask<RespPayload> SendAsync(RespRequest request, CancellationToken cancellationToken = default)
        {
            RespMultiplexerExecutor.ThrowIfPreferenceRefused(in request);
            var operation = RespPayloadOperation.Rent();
            return Enqueue(operation, in request, cancellationToken) ? new ValueTask<RespPayload>(operation, operation.Token) : default;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// <para>
        /// A typed operation, not the default's async parse-after-await, which boxed a state machine per command once
        /// the batch was deep (see <see cref="RespPayloadOperation{TResult}"/>).
        /// </para>
        /// <para>
        /// <b>For a <see cref="RespBatch"/>, handed out as itself</b>, exactly as a single send is: one object per
        /// command, parsed and recycled in <c>GetResult</c> on the thread that awaits it. That thread is the one that
        /// composes the next batch, so the operations it recycles are the ones it rents next (see <c>LocalCache</c>).
        /// This used to be a task completed on the pool as each reply landed, so that parsing ran in parallel; but
        /// that cost a task per command, and it recycled every operation onto pool threads, where the composing thread
        /// could not rent it back: measured with <c>resp-benchmark</c> (50 callers, 64-deep batches), the task version
        /// allocated 313 bytes per command and used twice the CPU, for ~35% less throughput.
        /// </para>
        /// <para>
        /// <b>For <c>IBatch</c>, a task</b>, because that surface returns one anyway: the task is noted for the thread,
        /// and the <c>IDatabase</c> bridge hands that same task back rather than bridging the <c>ValueTask</c> over it.
        /// </para>
        /// </remarks>
        internal override ValueTask<TResult> SendTypedAsync<TResult>(
            RespRequest request, IRespHandler<TResult> handler, CancellationToken cancellationToken)
        {
            if (typeof(TResult) == typeof(RespPayload)) return RespExecutor.AwaitUncached(this, request, handler, cancellationToken);
            RespPayloadOperation<TResult> operation;
            try
            {
                RespMultiplexerExecutor.ThrowIfPreferenceRefused(in request);
                operation = RespPayloadOperation<TResult>.Rent(handler, this);
                if (!Enqueue(operation, in request, cancellationToken)) return new ValueTask<TResult>(default(TResult)!);
            }
            catch (Exception ex)
            {
                return new ValueTask<TResult>(Task.FromException<TResult>(ex)); // as the async default reported it
            }
            finally
            {
                request.Dispose(); // copied; this reference is done
            }

            // the operation itself for a RespBatch; a task only where the caller's surface is one: see the remarks
            if (!_taskResults) return new ValueTask<TResult>(operation, operation.Token);
            var task = operation.AsTask(operation.Token);
            RespPayloadOperation<TResult>.NoteDispatchedTask(task);
            return new ValueTask<TResult>(task);
        }

        /// <inheritdoc/>
        internal override ValueTask SendVoidAsync(RespRequest request, IRespHandler<bool> handler, CancellationToken cancellationToken)
        {
            RespPayloadOperation<bool> operation;
            try
            {
                RespMultiplexerExecutor.ThrowIfPreferenceRefused(in request);
                operation = RespPayloadOperation<bool>.Rent(handler, this);
                if (!Enqueue(operation, in request, cancellationToken)) return default;
            }
            catch (Exception ex)
            {
                return new ValueTask(Task.FromException(ex));
            }
            finally
            {
                request.Dispose();
            }

            if (!_taskResults) return new ValueTask(operation, operation.Token); // as SendTypedAsync
            Task task = operation.AsTask(operation.Token); // a task, as SendTypedAsync
            RespPayloadOperation<bool>.NoteDispatchedTask(task);
            return new ValueTask(task);
        }

        /// <inheritdoc/>
        /// <remarks>Yes: <see cref="Enqueue"/> copies the request into the operation before returning.</remarks>
        internal override bool CopiesRequestOnSend => true;

        /// <summary>Attach the request to the operation and queue it for the run.</summary>
        /// <remarks>
        /// The caller has already asked <see cref="RespMultiplexerExecutor.ThrowIfPreferenceRefused"/>: before it rented
        /// the operation, and not at dispatch, because a refusal is that command's own fault and the others in its group
        /// are still good.
        /// </remarks>
        /// <returns>False if the command is fire-and-forget, and so already answered.</returns>
        private bool Enqueue(RespPayloadOperation operation, in RespRequest request, CancellationToken cancellationToken)
        {
            // marked as the router marks a single send: a replica that is still loading can hand it on, and an
            // endpoint whose role flipped since routing chose it refuses it as a routing fault, not a caller error
            var flags = request.Flags;
            if (_inner.ChoosesEndpoint) flags |= CommandFlagsInternal.RoutedFlag;

            operation.Attach(request.Span, flags, cancellationToken, request.Prefix, RequestBufferPool);
            operation.Diagnostics.Status = RespCommandStatus.WaitingInBacklog;
            operation.Slot = request.Slot;
            operation.KeyMarks = request.RelativeKeyMarks;
            operation.Database = Database; // read if it is ever re-sent on its own, after a redirect
            operation.Command = request.Command; // identity, for the profiling record (#2175) and diagnostics

            lock (_sync)
            {
                if (_sent) throw new InvalidOperationException("This batch has already been executed.");
                (_queue ??= RentQueue()).Add(QueuedOperation.Of(operation));
            }

            // Fire-and-forget is answered NOW, with a null payload that Parse turns into default(T). The
            // caller has said they do not want the reply, and a batch makes that visible: the task is
            // complete before Execute is even called, which is what the shipped batch does and what
            // BatchQueuedFireAndForgetCompletesImmediatelyWithDefault pins. The operation is still queued
            // and still written - it just has nobody waiting - and DiscardReply is what lets it recycle
            // when its reply lands.
            if ((request.Flags & CommandFlags.FireAndForget) != 0)
            {
                RespPayloadOperation.DiscardReply(operation);
                return false;
            }

            return true;
        }

        /// <inheritdoc/>
        /// <remarks>
        /// <b>Yes - a batch is a run, and a run can hold two adjacent entries as easily as one.</b> Both
        /// go into the queue together, so nothing of anybody else's can land between them when the run is
        /// written, which is the whole of what a preamble asks for.
        /// </remarks>
        public override bool CanWritePreamble => true;

        /// <inheritdoc/>
        /// <remarks>
        /// <para>
        /// <b>The gate is not consulted, and that is the point.</b> A gate answers "is this preamble still
        /// needed on THIS connection, right now" - and right now is composition time, which for a batch is
        /// long before anything is written and possibly before a connection exists. So the preamble always
        /// goes. Both of today's gates are idempotent - a redundant <c>SCRIPT LOAD</c> or
        /// <c>HIMPORT PREPARE</c> costs a round trip in the run, nothing more - where a preamble wrongly
        /// skipped is a command that cannot work.
        /// </para>
        /// <para>
        /// Without this the pair fell back to sending the preamble and AWAITING it, which inside an
        /// accumulating executor waits for a send the same call is holding up: the await completed only at
        /// Execute, and the request then arrived after it, reporting that the batch had already been
        /// executed. See <c>Accumulates</c>.
        /// </para>
        /// </remarks>
        public override ValueTask<RespPayload> SendAsync(
            RespRequest preamble,
            RespRequest request,
            IRespPreambleGate? gate,
            CancellationToken cancellationToken = default)
        {
            RespMultiplexerExecutor.ThrowIfPreferenceRefused(in request);

            // the preamble goes where its command goes, so it is grouped as its command is
            var head = RespPayloadOperation.Rent();
            var headFlags = CommandFlagsInternal.SetPrimaryReplicaFlags(preamble.Flags, Preference(request.Command, request.Flags));
            head.Attach(preamble.Span, headFlags, default);
            head.Diagnostics.Status = RespCommandStatus.WaitingInBacklog;
            head.Slot = request.Slot;
            head.Database = Database;

            var body = RespPayloadOperation.Rent();
            body.Attach(request.Span, request.Flags, cancellationToken, request.Prefix, RequestBufferPool);
            body.Diagnostics.Status = RespCommandStatus.WaitingInBacklog;
            body.Slot = request.Slot;
            body.KeyMarks = request.RelativeKeyMarks;
            body.Database = Database;
            body.Command = request.Command;

            lock (_sync)
            {
                if (_sent) throw new InvalidOperationException("This batch has already been executed.");
                var queue = _queue ??= RentQueue();
                queue.Add(QueuedOperation.Of(head));
                queue.Add(QueuedOperation.Of(body));
            }

            // nobody is waiting on the preamble's own reply; it is +OK or the run has failed, and the
            // command behind it reports that better
            RespPayloadOperation.DiscardReply(head);
            return new ValueTask<RespPayload>(body, body.Token);
        }

        /// <summary>Send everything accumulated so far.</summary>
        /// <remarks>
        /// Outside the lock once the queue is taken: dispatching can block on a write, and holding the
        /// accumulation lock across it would serialise a second batch behind this one for no reason.
        /// </remarks>
        /// <param name="cancellationToken">
        /// Stops what has not been written yet: checked before anything is done, before each group's run, and once its
        /// connection is ready. What is stopped is not sent; see <see cref="AbandonCancelled"/>. Runs already written
        /// stay written.
        /// </param>
        internal async Task ExecuteAsync(CancellationToken cancellationToken = default)
        {
            List<QueuedOperation>? queue;
            lock (_sync)
            {
                queue = _queue;
                _queue = null;
                _sent = !_reusable; // reusable: what is queued from here on is the next run
            }

            if (queue is null || queue.Count == 0)
            {
                if (queue is not null) ReturnQueue(queue);
                cancellationToken.ThrowIfCancellationRequested();
                return;
            }

            try
            {
                var groups = GroupByRoute(queue);
                for (var i = 0; i < groups.Count; i++)
                {
                    if (cancellationToken.IsCancellationRequested || !await DispatchAsync(groups[i].Key, groups[i].Value, cancellationToken).ConfigureAwait(false))
                    {
                        for (var j = i; j < groups.Count; j++) AbandonCancelled(groups[j].Value, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
            }
            finally
            {
                // every group has been written or answered, and writing is synchronous: nothing holds the queue now
                ReturnQueue(queue);
            }
        }

        /// <summary>Complete everything in a run the execute token stopped before it was written.</summary>
        /// <remarks>
        /// The rule the transaction uses: a command whose OWN token has been cancelled - the execute token or another;
        /// nothing is compared - is cancelled, with that token. Every other command is a bystander, and an
        /// <see cref="OperationCanceledException"/> carrying somebody else's token would read as if it had asked to be
        /// cancelled, so it is faulted instead, as not sent, with the cancellation as the inner exception and no retry
        /// category: running it again would not change why it did not run.
        /// </remarks>
        private static void AbandonCancelled(List<QueuedOperation> group, CancellationToken cancellationToken)
        {
            RedisException? bystander = null;
            foreach (var (operation, token) in group)
            {
                if (operation.Token != token || ((IRespMessage)operation).IsFinished) continue;
                if (operation.IsOwnCancellationRequested)
                {
                    operation.TrySetCanceledInline(token);
                    continue;
                }

                bystander ??= new RedisException(
                    "The batch was not sent: it was cancelled before this command could be written.",
                    new OperationCanceledException("The batch's execute token was cancelled.", cancellationToken));
                operation.TrySetException(token, bystander, definite: true); // never written
            }
        }

        /// <summary>Fail everything accumulated; for a batch that is discarded rather than executed.</summary>
        internal void Abandon(Exception fault)
        {
            List<QueuedOperation>? queue;
            lock (_sync)
            {
                queue = _queue;
                _queue = null;
                _sent = true;
            }

            if (queue is null) return;
            foreach (var (operation, token) in queue)
            {
                // never written, so definitely not applied - the retry layer above is free to re-issue
                operation.TrySetException(token, fault, definite: false);
            }

            ReturnQueue(queue);
        }

        /// <summary>The primary/replica preference a command is routed by, or <c>None</c> when it goes to the primary.</summary>
        /// <remarks>
        /// <c>DemandMaster</c> and a primary-only command are <c>None</c> too, so that everything bound for the primary
        /// is one group, written in the order it was queued.
        /// </remarks>
        private static CommandFlags Preference(RedisCommand command, CommandFlags flags)
        {
            var preference = CommandFlagsInternal.GetPrimaryReplicaFlags(flags);
            return preference is CommandFlags.None or CommandFlags.DemandMaster || command.IsPrimaryOnly()
                ? CommandFlags.None
                : preference;
        }

        /// <summary>What an operation is grouped by: its slot in the high half, its <see cref="Preference"/> in the low.</summary>
        private static long Route(RespPayloadOperation operation)
            => ((long)operation.Slot << 32) | (uint)Preference(operation.Command, operation.Flags);

        /// <remarks>
        /// Outside cluster every request is <c>NoSlot</c>, so unless something asked for a replica this is one group
        /// and the cost is a walk comparing numbers. The common case does not pay for the uncommon one.
        /// <para>
        /// The primary's groups come first: each group waits for its own connection, and a replica that is still
        /// connecting, or down, should not hold up the writes.
        /// </para>
        /// </remarks>
        private static List<KeyValuePair<long, List<QueuedOperation>>> GroupByRoute(List<QueuedOperation> queue)
        {
            var route = Route(queue[0].Operation);
            var single = true;
            for (var i = 1; i < queue.Count && single; i++) single = Route(queue[i].Operation) == route;
            if (single) return [new(route, queue)];

            var byRoute = new Dictionary<long, List<QueuedOperation>>();
            foreach (var entry in queue)
            {
                var entryRoute = Route(entry.Operation);
                if (!byRoute.TryGetValue(entryRoute, out var group)) byRoute.Add(entryRoute, group = []);
                group.Add(entry);
            }

            var groups = new List<KeyValuePair<long, List<QueuedOperation>>>(byRoute.Count);
            foreach (var pair in byRoute)
            {
                if ((CommandFlags)(int)pair.Key == CommandFlags.None) groups.Add(pair);
            }

            foreach (var pair in byRoute)
            {
                if ((CommandFlags)(int)pair.Key != CommandFlags.None) groups.Add(pair);
            }

            return groups;
        }

        /// <returns>False if the execute token fired while the connection was being readied; nothing was written.</returns>
        private async Task<bool> DispatchAsync(long route, List<QueuedOperation> group, CancellationToken cancellationToken)
        {
            // BY SLOT, not by "anywhere": the group was formed by slot precisely so it could be routed to
            // the node that owns it. Resolving with no key sent every group to whichever node answered
            // first, which in a cluster is a MOVED for any group whose keys live elsewhere. And with the
            // preference it was formed by, or every read that asked for a replica goes to the primary.
            RespExecutorBase? target;
            try
            {
                target = _inner.ResolveForSlot((int)(route >> 32), RedisCommand.NONE, (CommandFlags)(int)route);
            }
            catch (Exception ex)
            {
                // refused before anything was written - a cross-slot command, most often. Every element is owed
                // that answer: escaping from here left them all to time out, and the groups after this one unsent
                foreach (var (operation, token) in group) operation.TrySetException(token, ex, definite: true);
                return true;
            }

            if (target is null)
            {
                // nowhere to send it - a replica was demanded and none is available, say - so the answer is the one a
                // single send gets. The fault below is for a target that could not take the run
                var none = RespMultiplexerExecutor.NoEndpoint();
                foreach (var (operation, token) in group) operation.TrySetException(token, none, definite: true);
                return true;
            }

            // waits for a connection, and for any write claim to clear, rather than declining. A batch
            // that arrived before the first connect completed is EARLY, not unservable, and failing it
            // was a real defect: the existing BatchTests caught it the moment they ran on the core.
            if (!await target.PrepareRunAsync().ConfigureAwait(false)) target = null;

            // readying the connection is the one pause between the last check and the write
            if (cancellationToken.IsCancellationRequested)
            {
                target?.ReleaseWrites();
                return false;
            }

            // the slot is ours from here; anything issued while this was waiting queued behind it
            var sent = target is not null && target.TrySendBatch(group);
            target?.ReleaseWrites();

            if (!sent)
            {
                // nothing took it; every element is owed an answer, and "never sent" is the honest one
                var fault = new RedisConnectionException(
                    ConnectionFailureType.UnableToResolvePhysicalConnection,
                    CommandFlags.CommandRetryNever,
                    "This executor cannot write a batch as one contiguous run; it has no connection to write it to.",
                    null,
                    CommandStatus.WaitingInBacklog);
                foreach (var (operation, token) in group) operation.TrySetException(token, fault, definite: false);
            }

            return true;
        }
    }
}
