using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using StackExchange.Redis;

namespace RESPite.Benchmark;

/// <summary>The outcome of one test.</summary>
internal sealed class TestResult
{
    public required BenchTest Test { get; init; }

    public long Completed { get; init; }

    public long Errors { get; init; }

    public List<string> ErrorSamples { get; init; } = [];

    public double Seconds { get; init; }

    public required LatencyHistogram Latency { get; init; }

    public long AllocatedBytes { get; init; }

    public int Gen0 { get; init; }

    public int Gen1 { get; init; }

    public int Gen2 { get; init; }

    public required string Keys { get; init; }

    public List<KeyValuePair<string, object?>> DebugCounters { get; init; } = [];

    /// <summary>Why the test did not run, when the server could not run it.</summary>
    public string? Skipped { get; init; }

    /// <summary>Client CPU over the timed phase, as cores kept busy on average.</summary>
    public double CoresBusy { get; init; }

    /// <summary>With <c>--alloc-types</c>: sampled bytes by type over the timed phase.</summary>
    public List<KeyValuePair<string, long>> AllocationTypes { get; init; } = [];

    public double RequestsPerSecond => Seconds > 0 ? Completed / Seconds : 0;
}

/// <summary>The connections, the clients, and running a test across them.</summary>
internal sealed class Bench : IAsyncDisposable
{
    private readonly Options _options;
    private readonly ConnectionMultiplexer[] _multiplexers;
    private readonly Client[] _clients;
    private readonly IServer[] _primaries;
    private readonly HashSet<string> _fixedKeys = [];
    private AllocationSampler? _sampler;

    private Bench(Options options, ConnectionMultiplexer[] multiplexers, IServer[] primaries, Client[] clients)
    {
        _options = options;
        _multiplexers = multiplexers;
        _primaries = primaries;
        _clients = clients;
    }

    public bool IsCluster => _primaries.Length > 0 && _primaries[0].ServerType == ServerType.Cluster;

    public int Primaries => _primaries.Length;

    public string ServerDescription
    {
        get
        {
            var server = _primaries[0];
            var shape = IsCluster ? $"cluster of {_primaries.Length} primaries" : server.ServerType.ToString().ToLowerInvariant();
            return $"{server.Version} ({shape}, {server.Protocol})";
        }
    }

    public string ConnectionDescription => _options.Connections == ConnectionModel.Lease
        ? $"{_clients.Length:#,##0} leased connections"
        : _multiplexers.Length == 1 ? "1 multiplexer" : $"{_multiplexers.Length:#,##0} multiplexers";

    /// <summary>How clients landed across the primaries, for a cluster.</summary>
    public string? PlacementDescription => _clients.Any(c => c.Placement is not null)
        ? string.Join(", ", _clients.GroupBy(c => c.Placement).OrderBy(g => g.Key).Select(g => $"{g.Key}: {g.Count()}"))
        : null;

    public static string LibraryVersion
    {
        get
        {
            var assembly = typeof(ConnectionMultiplexer).Assembly;
            var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString() ?? "?";
            var plus = version.IndexOf('+');
            return plus < 0 ? version : version.Substring(0, plus);
        }
    }

    /// <summary>Whether an assembly was built with .NET 11 runtime-native async (the assembly-wide opt-in).</summary>
    public static string RuntimeAsync(Assembly assembly)
    {
        foreach (var attribute in assembly.GetCustomAttributesData())
        {
            if (attribute.AttributeType.Name == "RuntimeAsyncMethodGenerationAttribute"
                && attribute.ConstructorArguments is [{ Value: bool on }])
            {
                return on ? "on" : "off";
            }
        }

        return "off";
    }

    public static async Task<Bench> CreateAsync(Options options)
    {
        int count = options.Connections == ConnectionModel.Lease ? 1 : options.MuxCount;
        var multiplexers = new ConnectionMultiplexer[count];
        for (int i = 0; i < count; i++)
        {
            var config = options.CreateConfiguration();
#if NEWCORE
#pragma warning disable SER104 // leased connections are experimental
            if (options.Connections == ConnectionModel.Lease) config.MaxLeasedConnections = Math.Max(config.MaxLeasedConnections, options.Clients);
#pragma warning restore SER104
#endif
            multiplexers[i] = await ConnectionMultiplexer.ConnectAsync(config).ConfigureAwait(false);
        }

        var primaries = multiplexers[0].GetServers().Where(s => s.IsConnected && !s.IsReplica).OrderBy(s => s.EndPoint.ToString()).ToArray();
        if (primaries.Length == 0) throw new InvalidOperationException("no connected primary");
        bool cluster = primaries[0].ServerType == ServerType.Cluster;

        var payload = CreatePayload(options.DataSize);
        int db = options.Database ?? -1;
        var clients = new Client[options.Clients];
        for (int i = 0; i < clients.Length; i++)
        {
            var c = new Client(i, options) { Payload = payload };
            var multiplexer = multiplexers[i % multiplexers.Length];
            c.ClassicDb = multiplexer.GetDatabase(db);
            if (cluster)
            {
                // a key the server itself says routes to it, used as this client's hash tag: clients are spread
                // evenly across the primaries without this tool carrying a slot table of its own
                var server = primaries[i % primaries.Length];
                c.Tag = (string?)server.InventKey("bench");
                c.Placement = server.EndPoint.ToString();
            }
#if NEWCORE
            if (options.Connections == ConnectionModel.Lease)
            {
#pragma warning disable SER104 // leased connections are experimental
                var lease = await multiplexer.LeaseConnectionAsync(c.Tag is null ? (RedisKey)"bench" : (RedisKey)("{" + c.Tag + "}")).ConfigureAwait(false);
                c.Lease = lease;
                c.Db = options.Database is { } n ? lease.GetDatabaseContext(n) : lease.Database;
                c.Placement = lease.EndPoint.ToString();
#pragma warning restore SER104
            }
            else
            {
                c.Db = c.ClassicDb.Context;
            }
#endif
            c.ResetTargets();
            clients[i] = c;
        }

        return new Bench(options, multiplexers, primaries, clients);
    }

    private static RedisValue CreatePayload(int size)
    {
        var bytes = new byte[size];
        var rand = new Random(size); // seeded by the size, for repeatability
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)rand.Next(32, 127); // printable ASCII
        return bytes;
    }

    private bool ShouldTag(KeyRole role) => IsCluster && (role != KeyRole.Spread || _options.Connections == ConnectionModel.Lease);

    public async Task<TestResult?> RunAsync(BenchTest test)
    {
        var runner = test.For(_options.Api);
        if (runner is null) return null;

        // keys: each client's own, tagged in a cluster where its role says so
        string keys = "none";
        foreach (var c in _clients)
        {
            var sources = new KeySource[test.KeyTemplates.Count];
            for (int i = 0; i < sources.Length; i++)
            {
                var (template, role) = test.KeyTemplates[i];
                var resolved = ShouldTag(role) ? template.WithTag(c.Tag) : template;
                sources[i] = KeySource.Create(resolved, _options);
                if (!resolved.HasPlaceholder) _fixedKeys.Add(resolved.Text);
            }

            c.Keys = sources;
            c.Members = test.MemberTemplates.Select(t => KeySource.Create(t, _options)).ToArray();
            if (_options.Custom is { } custom)
            {
                c.CustomArgs = new RedisValue[custom.Length - 1];
                c.CustomKeyArgument = _options.KeyArgument ?? -1;
                c.CustomIsData = test.MemberTemplates.Select(t => t.Text == "__data__").ToArray();
            }

            if (sources.Length > 0) keys = sources[0].Describe;
            else if (c.Members.Length > 0) keys = c.Members[0].Describe;
        }

        if (test.Prepare is { } prepare)
        {
            try
            {
                foreach (var c in _clients) await prepare(c).ConfigureAwait(false);
            }
            catch (RedisServerException ex)
            {
                return Skip(test, keys, $"setup failed: {ex.Message}");
            }
        }

        // one command first, alone: a server that does not implement the command (Garnet and XADD, say), or
        // refuses it, says so once here rather than once per request for the whole run
        var probe = _clients[0];
        probe.Start(1, null, record: false);
        await runner.RunAsync(probe, new Phase(1, false, _options.Api)).ConfigureAwait(false);
        if (probe.Errors != 0) return Skip(test, keys, probe.ErrorSamples.Count == 0 ? "the server refused it" : probe.ErrorSamples[0]);

        var phase = new Phase(_options.Pipeline, _options.PipelineMode == PipelineMode.Batch, _options.Api);

        if (_options.WarmupSeconds > 0)
        {
            foreach (var c in _clients) c.Start(0, _options.WarmupSeconds, record: false);
            await RunClientsAsync(runner, phase).ConfigureAwait(false);
        }

        // exactly -n: the remainder after dividing by -c goes to the first clients
        long each = _options.Requests / _clients.Length, extra = _options.Requests % _clients.Length;
        for (int i = 0; i < _clients.Length; i++)
        {
            _clients[i].Start(each + (i < extra ? 1 : 0), _options.DurationSeconds, record: true);
        }

        _ = DebugCountersReader.Snapshot(); // resets them
        if (_options.AllocationTypes) (_sampler ??= new AllocationSampler()).Start();
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        long allocated = GC.GetTotalAllocatedBytes(precise: true);
        var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var watch = Stopwatch.StartNew();
        await RunClientsAsync(runner, phase).ConfigureAwait(false);
        watch.Stop();
        var allocationTypes = _sampler?.Stop() ?? [];
        process.Refresh();
        cpu = process.TotalProcessorTime - cpu;
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        gen0 = GC.CollectionCount(0) - gen0;
        gen1 = GC.CollectionCount(1) - gen1;
        gen2 = GC.CollectionCount(2) - gen2;
        var debug = DebugCountersReader.Snapshot();

        var latency = new LatencyHistogram();
        long completed = 0, errors = 0;
        List<string> samples = [];
        foreach (var c in _clients)
        {
            latency.Add(c.Histogram);
            completed += c.Completed;
            errors += c.Errors;
            foreach (var s in c.ErrorSamples)
            {
                if (samples.Count < 5) samples.Add(s);
            }
        }

        return new TestResult
        {
            Test = test,
            Completed = completed,
            Errors = errors,
            ErrorSamples = samples,
            Seconds = watch.Elapsed.TotalSeconds,
            Latency = latency,
            AllocatedBytes = allocated,
            Gen0 = gen0,
            Gen1 = gen1,
            Gen2 = gen2,
            Keys = keys,
            DebugCounters = debug,
            CoresBusy = cpu.TotalSeconds / watch.Elapsed.TotalSeconds,
            AllocationTypes = allocationTypes,
        };
    }

    private static TestResult Skip(BenchTest test, string keys, string reason)
        => new() { Test = test, Latency = new LatencyHistogram(), Keys = keys, Skipped = reason };

    private Task RunClientsAsync(IRunner runner, Phase phase)
    {
        var tasks = new Task[_clients.Length];
        for (int i = 0; i < tasks.Length; i++)
        {
            var c = _clients[i];
            tasks[i] = Task.Run(() => runner.RunAsync(c, phase));
        }

        return Task.WhenAll(tasks);
    }

    /// <summary>Delete the fixed keys the tests used (random keys are left, as <c>redis-benchmark</c> leaves them).</summary>
    public async Task CleanupAsync()
    {
        var db = _clients[0].ClassicDb;
        foreach (var key in _fixedKeys)
        {
            try
            {
                await db.KeyDeleteAsync(key).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"cleanup of {key}: {ex.Message}");
            }
        }

        _fixedKeys.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        _sampler?.Dispose();
#if NEWCORE
        foreach (var c in _clients)
        {
            if (c.Lease is { } lease) await lease.DisposeAsync().ConfigureAwait(false);
        }
#endif
        foreach (var m in _multiplexers) await m.DisposeAsync().ConfigureAwait(false);
    }
}
