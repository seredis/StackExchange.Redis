using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace RESPite.Benchmark;

/// <summary>One benchmark client: an async loop, its connection, its keys, its random generator and its results.</summary>
internal sealed class Client(int index, Options options)
{
    private readonly Options _options = options;
    private long _remaining, _deadline;

    public int Index { get; } = index;

    /// <summary>This client's random state; a field, so it can be passed by reference.</summary>
    public ulong Rng = KeySource.SeedFor(options.Seed, index);

    public LatencyHistogram Histogram { get; } = new();

    public bool Record { get; private set; }

    public long Completed { get; private set; }

    public long Errors { get; private set; }

    public List<string> ErrorSamples { get; } = [];

    /// <summary>The cluster hash tag this client's keys carry, if any.</summary>
    public string? Tag { get; set; }

    /// <summary>Where this client's lease, or its tag, routes to; for the banner.</summary>
    public string? Placement { get; set; }

    public KeySource[] Keys { get; set; } = [];

    public KeySource[] Members { get; set; } = [];

    public RedisValue Payload { get; set; }

    /// <summary>Scratch for multi-key commands, filled per command so that nothing is allocated for them.</summary>
    public KeyValuePair<RedisKey, RedisValue>[] Pairs { get; } = new KeyValuePair<RedisKey, RedisValue>[10];

    public RedisValue[] CustomArgs { get; set; } = [];

    /// <summary>For a custom command: which argument is the key (-1 for none), and which are <c>__data__</c>.</summary>
    public int CustomKeyArgument { get; set; } = -1;

    public bool[] CustomIsData { get; set; } = [];

    /// <summary>Fill <see cref="CustomArgs"/> for one custom command, in argument order.</summary>
    public RedisValue[] FillCustom()
    {
        var args = CustomArgs;
        int member = 0;
        for (int i = 0; i < args.Length; i++)
        {
            if (i == CustomKeyArgument)
            {
                args[i] = (string?)Key(0);
            }
            else
            {
                args[i] = CustomIsData[member] ? Payload : Member(member);
                member++;
            }
        }

        return args;
    }

    public IDatabase ClassicDb { get; set; } = null!;

    public IDatabaseAsync ClassicTarget { get; private set; } = null!;

    private IBatch? _classicBatch;

#if NEWCORE
    public RespDatabaseContext Db { get; set; }

    /// <summary>What commands are issued on: the database, or the batch being composed.</summary>
    public RespDatabaseContext Target { get; private set; }

    public RespConnectionLease? Lease { get; set; }

    private RespBatch _batch;
#endif

    public RedisKey Key(int i) => Keys[i].Next(ref Rng);

    public RedisValue Member(int i) => Members[i].Next(ref Rng);

    public long Random(long maxExclusive) => KeySource.NextInt64(ref Rng, maxExclusive);

    /// <summary>Fill <see cref="Pairs"/> with fresh keys from template 0, for MSET.</summary>
    public KeyValuePair<RedisKey, RedisValue>[] FillPairs()
    {
        var pairs = Pairs;
        for (int i = 0; i < pairs.Length; i++) pairs[i] = new(Key(0), Payload);
        return pairs;
    }

    public void ResetTargets()
    {
        ClassicTarget = ClassicDb;
#if NEWCORE
        Target = Db;
#endif
    }

    /// <summary>Start a phase: a number of commands, or a deadline.</summary>
    public void Start(long requests, double? seconds, bool record)
    {
        _remaining = requests;
        _deadline = seconds is { } s ? Stopwatch.GetTimestamp() + (long)(s * Stopwatch.Frequency) : 0;
        Record = record;
        Completed = 0;
        Errors = 0;
        ErrorSamples.Clear();
        Histogram.Reset();
        ResetTargets();
    }

    /// <summary>Claim the next command, or say the phase is over.</summary>
    public bool TryTake() => _deadline != 0 ? Stopwatch.GetTimestamp() < _deadline : _remaining-- > 0;

    public void OnCompleted(long startTicks, long endTicks)
    {
        Completed++;
        if (Record) Histogram.RecordTicks(endTicks - startTicks);
    }

    public void OnError(Exception ex)
    {
        Errors++;
        if (_options.ShowErrors && ErrorSamples.Count < 5) ErrorSamples.Add(ex.Message);
    }

    public void BeginBatch(ApiMode api)
    {
        if (api == ApiMode.Classic)
        {
            var batch = ClassicDb.CreateBatch();
            _classicBatch = batch;
            ClassicTarget = batch;
            return;
        }
#if NEWCORE
        _batch = Db.BeginBatch();
        Target = _batch.Context;
#endif
    }

    public ValueTask ExecuteBatchAsync(ApiMode api)
    {
        if (api == ApiMode.Classic)
        {
            var batch = _classicBatch;
            _classicBatch = null;
            ClassicTarget = ClassicDb;
            batch?.Execute();
            return default;
        }
#if NEWCORE
        var pending = _batch;
        _batch = default;
        Target = Db;
        return ExecuteAndDispose(pending);

        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
        static async ValueTask ExecuteAndDispose(RespBatch batch)
        {
            using (batch)
            {
                await batch.ExecuteAsync().ConfigureAwait(false);
            }
        }
#else
        return default;
#endif
    }
}

/// <summary>How a test phase runs: depth, pipeline mode, API.</summary>
internal readonly record struct Phase(int Depth, bool Batch, ApiMode Api);

/// <summary>Runs one client's loop for one test.</summary>
internal interface IRunner
{
    Task RunAsync(Client c, Phase phase);
}

/// <summary>The loop for commands that return a value.</summary>
/// <remarks>
/// Every await is inline in the one loop method, so a client's whole run is one state machine: a helper method that
/// awaited a command still in flight would allocate per command, and that would be counted as the library's.
/// </remarks>
internal sealed class Runner<T>(Func<Client, ValueTask<T>> operation, Action<T>? after = null) : IRunner
{
    public async Task RunAsync(Client c, Phase phase)
    {
        int depth = phase.Depth;
        var ring = new ValueTask<T>[depth];
        var starts = new long[depth];
        bool batch = phase.Batch && depth > 1;
        int head = 0, inFlight = 0;
        while (true)
        {
            // issue: a whole batch, or one more command into the window
            bool more;
            if (batch)
            {
                c.BeginBatch(phase.Api);
                while (inFlight < depth && c.TryTake())
                {
                    ring[inFlight++] = Issue(c);
                }

                more = inFlight == depth;
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = 0; i < inFlight; i++) starts[i] = start;
                try
                {
                    await c.ExecuteBatchAsync(phase.Api).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    c.OnError(ex);
                }
            }
            else
            {
                more = c.TryTake();
                if (more)
                {
                    int slot = (head + inFlight) % depth;
                    starts[slot] = System.Diagnostics.Stopwatch.GetTimestamp();
                    ring[slot] = Issue(c);
                    inFlight++;
                    if (inFlight < depth) continue; // window not full yet: keep issuing
                }
            }

            // complete: a batch waits for all of it; a full window for its oldest; the end drains everything
            int complete = batch || !more ? inFlight : 1;
            for (int i = 0; i < complete; i++)
            {
                var pending = ring[head];
                ring[head] = default;
                try
                {
                    var result = await pending.ConfigureAwait(false);
                    c.OnCompleted(starts[head], System.Diagnostics.Stopwatch.GetTimestamp());
                    after?.Invoke(result);
                }
                catch (Exception ex)
                {
                    c.OnError(ex);
                }

                head = (head + 1) % depth;
                inFlight--;
            }

            if (!more) break;
        }
    }

    private ValueTask<T> Issue(Client c)
    {
        try
        {
            return operation(c);
        }
        catch (Exception ex)
        {
            return new ValueTask<T>(Task.FromException<T>(ex));
        }
    }
}

/// <summary>The loop for commands that return nothing; the same shape as <see cref="Runner{T}"/>.</summary>
internal sealed class VoidRunner(Func<Client, ValueTask> operation) : IRunner
{
    public async Task RunAsync(Client c, Phase phase)
    {
        int depth = phase.Depth;
        var ring = new ValueTask[depth];
        var starts = new long[depth];
        bool batch = phase.Batch && depth > 1;
        int head = 0, inFlight = 0;
        while (true)
        {
            bool more;
            if (batch)
            {
                c.BeginBatch(phase.Api);
                while (inFlight < depth && c.TryTake())
                {
                    ring[inFlight++] = Issue(c);
                }

                more = inFlight == depth;
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                for (int i = 0; i < inFlight; i++) starts[i] = start;
                try
                {
                    await c.ExecuteBatchAsync(phase.Api).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    c.OnError(ex);
                }
            }
            else
            {
                more = c.TryTake();
                if (more)
                {
                    int slot = (head + inFlight) % depth;
                    starts[slot] = System.Diagnostics.Stopwatch.GetTimestamp();
                    ring[slot] = Issue(c);
                    inFlight++;
                    if (inFlight < depth) continue;
                }
            }

            int complete = batch || !more ? inFlight : 1;
            for (int i = 0; i < complete; i++)
            {
                var pending = ring[head];
                ring[head] = default;
                try
                {
                    await pending.ConfigureAwait(false);
                    c.OnCompleted(starts[head], System.Diagnostics.Stopwatch.GetTimestamp());
                }
                catch (Exception ex)
                {
                    c.OnError(ex);
                }

                head = (head + 1) % depth;
                inFlight--;
            }

            if (!more) break;
        }
    }

    private ValueTask Issue(Client c)
    {
        try
        {
            return operation(c);
        }
        catch (Exception ex)
        {
            return new ValueTask(Task.FromException(ex));
        }
    }
}
