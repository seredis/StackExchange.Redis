using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Threading;

namespace StackExchange.Redis;

public partial class ConnectionMultiplexer
{
    private static FeatureFlags s_featureFlags;

    [Flags]
    private enum FeatureFlags
    {
        None,
        PreventThreadTheft = 1,

        /// <summary>
        /// Service connections from threads this library owns, rather than from the global thread-pool.
        /// </summary>
        /// <remarks>
        /// For an application whose thread-pool is saturated - most often by sync-over-async somewhere, though
        /// the cause does not matter here - the reply from redis cannot be processed, because processing it
        /// needs a thread and every thread is waiting on one. Owning the reader and writer takes this library
        /// out of that queue. It does not *fix* the thread-pool, and nothing here can: it means only that redis
        /// traffic keeps flowing while the real problem is found. See docs/SyncOverAsync.md.
        /// <para>
        /// Costs a reader and a writer thread per connection, so it is worth thinking about before enabling it
        /// against a very wide cluster, where connection counts scale with the number of shards.
        /// </para>
        /// </remarks>
        DedicatedThreads = 2,

        /// <summary>
        /// Read and parse on one loop, rather than filling from the socket on one task and parsing on another.
        /// </summary>
        /// <remarks>
        /// The split is the default from 4.0 (the intent of PR #3251): with one loop, nothing reads while a parse
        /// pass runs, so the socket idles and throughput on concurrent reads with a payload is capped. It costs a
        /// few percent where there is almost nothing to parse; this restores the single loop, for comparison or
        /// for a workload that measures better without the split. Connections made after it is set use it.
        /// </remarks>
        SingleReadLoop = 4,

        /// <summary>
        /// Experimental: a send that finds the connection's write lock busy leaves its command for the lock
        /// holder to write, rather than waiting for the lock.
        /// </summary>
        /// <remarks>
        /// With many more concurrent callers than cores, a write lock taken once per command convoys: measured
        /// at 50 callers on 12 cores, 59% of thread time was spent in <c>Monitor.Enter</c> and throughput was
        /// half of 3.x, which never waits there (it queues to a backlog the holder writes). Combining does the
        /// same inside the connection; an uncontended send is unchanged. Connections made after it is set use it.
        /// </remarks>
        CombineWrites = 8,

        /// <summary>
        /// On by default: a caller whose request is alone in flight on its connection sends its own bytes, rather than
        /// waking the writer loop. <c>SEREDIS_INLINESENDS=0</c>, or clearing it in code, restores the writer for every send.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every hand-off to the thread pool wakes a worker that then spins idle for a while, and for a sequential
        /// caller that spinning was most of the CPU per request (measured: 118 -> 30us per INCR with the pool's spin
        /// disabled). Sending inline removes the writer's hand-off. Bounded: the caller sends only what was staged when
        /// it claimed the writer, and leaves anything else - and a send that would block - to the writer loop. Only when
        /// nothing else is in flight: sending inline whenever the writer was idle cost <c>incr-conc64</c> 4%.
        /// </para>
        /// <para>
        /// RespFest, CPU per op off -> on: <c>work-100-seq</c> 265.8 -> 203.0us (v3 207.3), <c>incr-seq</c> 69.2 -> 66.5,
        /// <c>get-1k-seq</c> 70.3 -> 67.7 (+2% ops/s); concurrent within noise. Made the default after ten clean
        /// full-suite runs with it on. Connections made after it is changed use the new setting.
        /// </para>
        /// </remarks>
        InlineSends = 16,

        /// <summary>
        /// On by default on Windows: TCP sockets get a fixed 1MiB receive buffer (<see cref="LargeReceiveBufferBytes"/>),
        /// rather than the operating system's auto-tuned one. <c>SEREDIS_LARGERECEIVEBUFFER=0</c> restores the default;
        /// a number of bytes (<c>SEREDIS_LARGERECEIVEBUFFER=4194304</c>, or <c>SetFeatureFlag("LargeReceiveBuffer", 4194304)</c>)
        /// sets it, at that size, on any platform; a negative number sets no size, as with the flag off.
        /// </summary>
        /// <remarks>
        /// <para>
        /// With enough reply bytes in flight on one connection (8KiB x 64 callers, 16KiB x 32) the auto-tuned receive window
        /// on Windows fills while replies are being parsed; the server stops at a zero window, and Windows takes about a
        /// timer tick (~15ms) to start it again. Measured on loopback against Garnet, 16KiB GETs x 64 callers: 51.7k ops/s
        /// with a 15.3ms p99 by default, 164.5k with 0.63ms at 1MiB. See <c>toys/TcpStallBench</c>.
        /// </para>
        /// <para>
        /// Not the default elsewhere: setting a size turns off auto-tuning, and on Linux the size is capped by
        /// <c>net.core.rmem_max</c> (about 208KiB by default), so it would shrink the window rather than grow it. A
        /// caller wanting a different size sets it in <see cref="ConfigurationOptions.BeforeSocketConnect"/>, which runs
        /// after this. Connections made after it is changed use the new setting.
        /// </para>
        /// </remarks>
        LargeReceiveBuffer = 32,

        /// <summary>
        /// Run the continuations one read completes as a few thread-pool work items, rather than one work item each.
        /// A number (<c>SEREDIS_BATCHCOMPLETIONS=16</c>, or <c>SetFeatureFlag("BatchCompletions", 16)</c>) sets how many
        /// continuations one work item runs; on without a number is 8. .NET 8 and later; elsewhere it does nothing.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A reply's continuation never runs on the reader, so each was its own work item, and each can wake a pool worker
        /// that runs one short continuation and then spins idle before sleeping. On a busy connection that idle spinning is
        /// a large part of the client's CPU. Batched, a read that completes 30 replies wakes four workers rather than up to
        /// thirty. Measured on 64 concurrent callers against Garnet (Windows, 12 client cores): CPU per INCR 6.5 -> 4.0us,
        /// GET 1KiB 7.1 -> 5.0us, with throughput level or a few percent up; see <c>RESPite.Operations.CompletionBatch</c>.
        /// </para>
        /// <para>
        /// The continuations in one chunk share a thread, so one that blocks holds up the rest of its chunk until a
        /// watchdog gives the chunk another worker, which takes 50-100ms. Only continuations the pool would have run
        /// anyway are batched: none that resume on a captured context, or flow an execution context of their own.
        /// Connections made after it is changed use the new setting.
        /// </para>
        /// </remarks>
        BatchCompletions = 64,
    }

    /// <summary>The receive buffer size <see cref="FeatureFlags.LargeReceiveBuffer"/> applies by default.</summary>
    internal const int LargeReceiveBufferBytes = 1024 * 1024;

    /// <summary>
    /// The number a flag was given, beyond on and off: <c>SetFeatureFlag("Foo", 4194304)</c> or <c>SEREDIS_FOO=4194304</c>
    /// sets <c>Foo</c> and records 4194304 against it. Only some flags read one; see each flag.
    /// </summary>
    private static readonly ConcurrentDictionary<FeatureFlags, long> s_featureValues = new();

    /// <summary>
    /// The receive buffer size <see cref="FeatureFlags.LargeReceiveBuffer"/> applies, or zero to leave the operating
    /// system's own: the flag's value when it is a number of bytes (2 to <see cref="int.MaxValue"/>), zero when the value
    /// is negative (don't set one - the behaviour without the flag), and otherwise <see cref="LargeReceiveBufferBytes"/>.
    /// </summary>
    internal static int LargeReceiveBufferSize
    {
        get
        {
            if (!s_featureValues.TryGetValue(FeatureFlags.LargeReceiveBuffer, out var bytes)) return LargeReceiveBufferBytes;
            if (bytes < 0) return 0; // don't set one
            if (bytes > 1 && bytes <= int.MaxValue) return (int)bytes;
            return LargeReceiveBufferBytes; // 1 is "on", and anything bigger is not a size a socket takes
        }
    }

    private static void SetAutodetectFeatureFlags()
    {
        bool value = false;
        try
        {
            // attempt to detect a known problem scenario
            value = SynchronizationContext.Current?.GetType()?.Name
                == "LegacyAspNetSynchronizationContext";
        }
        catch { }
        SetFeatureFlag(nameof(FeatureFlags.PreventThreadTheft), value);
        SetFeatureFlag(nameof(FeatureFlags.InlineSends), true); // on by default; the environment can still clear it
        bool windows = false;
        try
        {
            windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        }
        catch { }
        SetFeatureFlag(nameof(FeatureFlags.LargeReceiveBuffer), windows); // where auto-tuning stalls; see the flag
        ApplyEnvironmentFeatureFlags();
    }

    /// <summary>
    /// Each flag can also be set from the environment: flag <c>Foo</c> reads <c>SEREDIS_FOO</c>.
    /// </summary>
    /// <remarks>
    /// <c>1</c>/<c>true</c>/<c>yes</c> sets it and <c>0</c>/<c>false</c>/<c>no</c> clears it; any other non-zero integer
    /// also sets it, and is kept as the flag's value for flags that take one (see <see cref="LargeReceiveBufferSize"/>).
    /// Anything else, or nothing, leaves it alone. Applied after autodetection, so the environment overrides a guess; a later
    /// <see cref="SetFeatureFlag(string, bool)"/> call in code overrides both. For support and benchmarking, where changing
    /// the environment is easier than changing the code - a flag set this way is the same flag as one set in code.
    /// </remarks>
    private static void ApplyEnvironmentFeatureFlags() => ApplyEnvironmentFeatureFlags(Environment.GetEnvironmentVariable);

    /// <inheritdoc cref="ApplyEnvironmentFeatureFlags()"/>
    /// <param name="read">Reads one variable; the environment, except under test.</param>
    internal static void ApplyEnvironmentFeatureFlags(Func<string, string?> read)
    {
        foreach (var name in Enum.GetNames(typeof(FeatureFlags)))
        {
            if (name == nameof(FeatureFlags.None)) continue;

            string? raw;
            try
            {
                raw = read("SEREDIS_" + name.ToUpperInvariant());
            }
            catch
            {
                return; // a host that forbids reading the environment gets the defaults
            }

            switch (raw?.Trim().ToLowerInvariant())
            {
                case "1" or "true" or "yes":
                    SetFeatureFlag(name, true);
                    break;
                case "0" or "false" or "no":
                    SetFeatureFlag(name, false);
                    break;
                case { } text when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number):
                    SetFeatureFlag(name, number); // any other integer: non-zero sets the flag and is kept as its value
                    break;
            }
        }
    }

    /// <summary>
    /// Enables or disables a feature flag.
    /// This should only be used under support guidance, and should not be rapidly toggled.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [Browsable(false)]
    public static void SetFeatureFlag(string flag, bool enabled)
    {
        if (Enum.TryParse<FeatureFlags>(flag, true, out var flags))
        {
            if (enabled) s_featureFlags |= flags;
            else s_featureFlags &= ~flags;

            s_featureValues.TryRemove(flags, out _); // on or off, at the flag's default
            ApplyRespiteFeatureFlags();
        }
    }

    // RESPite dispatches the continuations, and cannot see these flags; it is told
    private static void ApplyRespiteFeatureFlags()
    {
        RESPite.Operations.ThreadTheft.Prevent = PreventThreadTheft;
        RESPite.Operations.CompletionBatch.ChunkSize = BatchCompletionsChunkSize;
    }

    /// <summary>How many continuations one work item runs under <see cref="FeatureFlags.BatchCompletions"/>; zero when it is off.</summary>
    internal static int BatchCompletionsChunkSize
    {
        get
        {
            if ((s_featureFlags & FeatureFlags.BatchCompletions) == 0) return 0;
            if (s_featureValues.TryGetValue(FeatureFlags.BatchCompletions, out var size) && size > 1 && size <= 4096) return (int)size;
            return RESPite.Operations.CompletionBatch.DefaultChunkSize; // 1 is "on"
        }
    }

    /// <summary>
    /// Enables a feature flag with a value, or disables it with zero.
    /// This should only be used under support guidance, and should not be rapidly toggled.
    /// </summary>
    /// <param name="flag">The flag's name, not case-sensitive.</param>
    /// <param name="value">
    /// Non-zero enables the flag and is kept as its value, for the flags that take one (for example
    /// <c>LargeReceiveBuffer</c>, a number of bytes); a flag that takes no value treats any non-zero as enabled.
    /// Zero disables it. The environment's <c>SEREDIS_FOO=4194304</c> is the same as <c>SetFeatureFlag("Foo", 4194304)</c>.
    /// </param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [Browsable(false)]
    public static void SetFeatureFlag(string flag, long value)
    {
        if (Enum.TryParse<FeatureFlags>(flag, true, out var flags))
        {
            SetFeatureFlag(flag, value != 0);
            if (value != 0)
            {
                s_featureValues[flags] = value;
                ApplyRespiteFeatureFlags();
            }
        }
    }

    /// <summary>
    /// Returns the state of a feature flag.
    /// This should only be used under support guidance.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    [Browsable(false)]
    public static bool GetFeatureFlag(string flag)
        => Enum.TryParse<FeatureFlags>(flag, true, out var flags)
        && (s_featureFlags & flags) == flags;

    internal static bool PreventThreadTheft => (s_featureFlags & FeatureFlags.PreventThreadTheft) != 0;

    internal static bool DedicatedThreads => (s_featureFlags & FeatureFlags.DedicatedThreads) != 0;

    internal static bool SingleReadLoop => (s_featureFlags & FeatureFlags.SingleReadLoop) != 0;

    internal static bool CombineWrites => (s_featureFlags & FeatureFlags.CombineWrites) != 0;

    internal static bool InlineSends => (s_featureFlags & FeatureFlags.InlineSends) != 0;

    internal static bool LargeReceiveBuffer => (s_featureFlags & FeatureFlags.LargeReceiveBuffer) != 0;

    /// <summary>
    /// Whether the connection of this type to this endpoint is read by a thread we own; <c>null</c> if there
    /// is no such connection.
    /// </summary>
    /// <remarks>
    /// For tests and diagnostics: the <see cref="FeatureFlags.DedicatedThreads"/> flag is a request, and this
    /// is what actually happened. Note that under RESP3 with <see cref="ConfigurationOptions.SharedSubscriptionConnection"/>
    /// there is no separate subscription connection, so asking about <see cref="ConnectionType.Subscription"/> answers
    /// about the shared one.
    /// </remarks>
    bool? IInternalConnectionMultiplexer.IsSyncReader(EndPoint endPoint, ConnectionType type)
        => ConnectionsIfCreated?.IsDedicatedThread(endPoint, type, writer: false);

    /// <summary>As <c>IsSyncReader</c>, for the writer.</summary>
    bool? IInternalConnectionMultiplexer.IsSyncWriter(EndPoint endPoint, ConnectionType type)
        => ConnectionsIfCreated?.IsDedicatedThread(endPoint, type, writer: true);
}
