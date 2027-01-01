using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace RESPite.Benchmark;

/// <summary>Output in <c>redis-benchmark</c> 7's shapes: the full summary, <c>-q</c>, and <c>--csv</c>.</summary>
internal static class Report
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static void Banner(Options o, Bench bench)
    {
        if (o.Csv)
        {
            Console.WriteLine("\"test\",\"rps\",\"avg_latency_ms\",\"min_latency_ms\",\"p50_latency_ms\",\"p95_latency_ms\",\"p99_latency_ms\",\"max_latency_ms\",\"bytes_per_op\",\"gen0\",\"gen1\",\"gen2\",\"errors\",\"cores_busy\"");
            return;
        }

#if DEBUG
        Console.WriteLine("### DEBUG build: numbers are not representative ###");
#endif
        Console.WriteLine($"resp-benchmark: StackExchange.Redis {Bench.LibraryVersion}, api: {o.Api.ToString().ToLowerInvariant()}; server {bench.ServerDescription}");
        Console.WriteLine($".NET {Environment.Version}; runtime async: library {Bench.RuntimeAsync(typeof(StackExchange.Redis.ConnectionMultiplexer).Assembly)}, tool {Bench.RuntimeAsync(typeof(Report).Assembly)}; server GC: {System.Runtime.GCSettings.IsServerGC}");
        var pipeline = o.Pipeline <= 1 ? "sequential" : $"{o.PipelineMode.ToString().ToLowerInvariant()} {o.Pipeline:#,##0}";
        var keys = o.KeyspaceLength is { } r ? $"-r {r:#,##0}, {o.Keys.ToString().ToLowerInvariant()}" : "fixed (no -r)";
        var load = o.DurationSeconds is { } d ? $"{d:0.##}s per test" : $"{o.Requests:#,##0} requests per test";
        Console.WriteLine($"{o.Clients:#,##0} clients over {bench.ConnectionDescription}; pipeline: {pipeline}; {o.DataSize:#,##0} bytes payload; keys: {keys}; {load}; warm-up {o.WarmupSeconds:0.##}s");
        if (bench.PlacementDescription is { } placement) Console.WriteLine($"clients by primary: {placement}");
        foreach (var note in o.Notes) Console.WriteLine($"note: {note}");
        Console.WriteLine();
    }

    public static void Write(Options o, TestResult r)
    {
        if (r.Skipped is { } reason)
        {
            // CSV stays machine-readable: no row, and the reason on stderr
            var skipped = $"{r.Test.Name}: skipped: {reason}";
            if (o.Csv) Console.Error.WriteLine(skipped);
            else Console.WriteLine(o.Quiet ? skipped : $"====== {r.Test.Name} ======\n  {skipped}\n");
            return;
        }

        var h = r.Latency;
        string Ms(long nanos) => (nanos / 1_000_000.0).ToString("F" + o.Precision, Invariant);
        double avg = h.Count == 0 ? 0 : h.SumNanos / h.Count;
        string avgMs = (avg / 1_000_000.0).ToString("F" + o.Precision, Invariant);
        long min = h.Count == 0 ? 0 : h.MinNanos;
        double bytesPerOp = r.Completed == 0 ? 0 : (double)r.AllocatedBytes / r.Completed;
        var name = r.Test.Description is { Length: > 0 } desc ? $"{r.Test.Name} ({desc})" : r.Test.Name;

        if (o.Csv)
        {
            Console.WriteLine(string.Join(
                ",",
                Quote(name),
                Quote(r.RequestsPerSecond.ToString("F2", Invariant)),
                Quote(avgMs),
                Quote(Ms(min)),
                Quote(Ms(h.PercentileNanos(50))),
                Quote(Ms(h.PercentileNanos(95))),
                Quote(Ms(h.PercentileNanos(99))),
                Quote(Ms(h.MaxNanos)),
                Quote(bytesPerOp.ToString("F1", Invariant)),
                Quote(r.Gen0.ToString(Invariant)),
                Quote(r.Gen1.ToString(Invariant)),
                Quote(r.Gen2.ToString(Invariant)),
                Quote(r.Errors.ToString(Invariant)),
                Quote(r.CoresBusy.ToString("F2", Invariant))));
            return;
        }

        if (o.Quiet)
        {
            var errors = r.Errors == 0 ? "" : $", {r.Errors:#,##0} errors";
            Console.WriteLine($"{name}: {r.RequestsPerSecond.ToString("F2", Invariant)} requests per second, p50={Ms(h.PercentileNanos(50))} msec, {bytesPerOp:F0} bytes/op{errors}");
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"====== {name} ======");
        sb.AppendLine($"  {r.Completed:#,##0} requests completed in {r.Seconds:F2} seconds");
        sb.AppendLine($"  {o.Clients:#,##0} parallel clients");
        sb.AppendLine($"  {o.DataSize:#,##0} bytes payload; keys: {r.Keys}");
        sb.AppendLine();
        sb.AppendLine("Summary:");
        sb.AppendLine($"  throughput summary: {r.RequestsPerSecond.ToString("F2", Invariant)} requests per second");
        sb.AppendLine("  latency summary (msec):");
        sb.AppendLine($"  {"avg",10}{"min",10}{"p50",10}{"p95",10}{"p99",10}{"p99.9",10}{"max",10}");
        sb.AppendLine($"  {avgMs,10}{Ms(min),10}{Ms(h.PercentileNanos(50)),10}{Ms(h.PercentileNanos(95)),10}{Ms(h.PercentileNanos(99)),10}{Ms(h.PercentileNanos(99.9)),10}{Ms(h.MaxNanos),10}");
        sb.AppendLine($"  allocations: {bytesPerOp:F1} bytes/op; gc: gen0 {r.Gen0}, gen1 {r.Gen1}, gen2 {r.Gen2}; client cpu: {r.CoresBusy:F2} of {Environment.ProcessorCount} cores");
        if (r.Errors != 0)
        {
            sb.AppendLine($"  errors: {r.Errors:#,##0}");
            if (o.ShowErrors)
            {
                foreach (var s in r.ErrorSamples) sb.AppendLine($"    {s}");
            }
        }

        if (r.AllocationTypes.Count != 0 && r.Completed != 0)
        {
            sb.AppendLine("  allocations by type (sampled; bytes/op):");
            foreach (var pair in r.AllocationTypes.Take(8))
            {
                sb.AppendLine($"    {(double)pair.Value / r.Completed,8:F1}  {pair.Key}");
            }
        }

        if (r.DebugCounters.Count != 0)
        {
            sb.Append("  debug counters:");
            int i = 0;
            foreach (var pair in r.DebugCounters)
            {
                sb.Append(i++ % 4 == 0 ? "\n    " : "; ").Append(pair.Key).Append(": ").Append(Convert.ToString(pair.Value, Invariant));
            }

            sb.AppendLine();
        }

        Console.WriteLine(sb.ToString());
    }

    private static string Quote(string value) => "\"" + value + "\"";
}
