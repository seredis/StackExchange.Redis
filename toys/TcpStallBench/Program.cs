// Plain TCP on Windows stalls once enough reply bytes are in flight on one connection (8KiB GETs x 64 callers:
// ~15ms p99, about one timer tick) - the receive window fills and recovers late. Fixed by the LargeReceiveBuffer feature
// flag (on by default on Windows); SEREDIS_LARGERECEIVEBUFFER=0 shows the stall again. See docs/FeatureFlags.md.
//   dotnet run -c Release --project toys/TcpStallBench -- serve        (toy server: TCP 7379, TLS 7380)
//   dotnet run -c Release --project toys/TcpStallBench -- client <port> <size> <callers> [seconds]
//   dotnet run -c Release --project toys/TcpStallBench -- mux <port> <size> <callers> [seconds]
//   dotnet run -c Release --project toys/TcpStallBench -- raw <port> <size> <connections> <depth> [seconds]
// "client" is StackExchange.Redis; "mux" is the same pattern on a bare socket (one connection, a write lock, one
// read loop); "raw" is bare sockets with <depth> GETs in flight per connection. Any RESP server works as the
// target - Garnet is the useful comparison on Windows (garnet-server --port 7395).
// Environment: BENCH_RCVBUF=<bytes> sets the client socket's ReceiveBufferSize (client and mux); BENCH_NOLEASE=1
// reads byte[] rather than leases; SEREDIS_SINGLEREADLOOP / SEREDIS_INLINESENDS / SEREDIS_DEDICATEDTHREADS pick
// client modes.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using KestrelRedisServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using StackExchange.Redis.Server;

const int TcpPort = 7379, TlsPort = 7380;

switch (args)
{
    case ["serve"]:
        await ServeAsync();
        return;
    case ["client", var port, var size, var callers, ..]:
        await ClientAsync(int.Parse(port), int.Parse(size), int.Parse(callers), Seconds(args, 4));
        return;
    case ["mux", var port, var size, var callers, ..]:
        await MuxAsync(int.Parse(port), int.Parse(size), int.Parse(callers), Seconds(args, 4));
        return;
    case ["raw", var port, var size, var connections, var depth, ..]:
        await RawAsync(int.Parse(port), int.Parse(size), int.Parse(connections), int.Parse(depth), Seconds(args, 5));
        return;
    default:
        Console.Error.WriteLine("serve | client <port> <size> <callers> [s] | mux <port> <size> <callers> [s] | raw <port> <size> <connections> <depth> [s]");
        return;
}

static TimeSpan Seconds(string[] args, int index) => TimeSpan.FromSeconds(args.Length > index ? double.Parse(args[index]) : 4);

static async Task ClientAsync(int port, int size, int callers, TimeSpan duration)
{
    var config = new ConfigurationOptions
    {
        EndPoints = { { IPAddress.Loopback, port } },
        Protocol = RedisProtocol.Resp3,
        Ssl = port == TlsPort,
    };
    config.CertificateValidation += static (_, _, _, _) => true; // a throwaway certificate, on loopback
    if (int.TryParse(Environment.GetEnvironmentVariable("BENCH_RCVBUF"), out var rcvbuf))
    {
        config.BeforeSocketConnect = (_, _, socket) => socket.ReceiveBufferSize = rcvbuf;
    }
    await using var muxer = await ConnectionMultiplexer.ConnectAsync(config);
    var db = muxer.GetDatabase();
    await db.StringSetAsync("key", new byte[size]);

    await MeasureAsync(callers, duration / 2, async () => (await db.StringGetLeaseAsync("key"))?.Dispose()); // warm up
    var noLease = Environment.GetEnvironmentVariable("BENCH_NOLEASE") == "1";
    var gc = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
    var pause = GC.GetTotalPauseDuration();
    var r = await MeasureAsync(callers, duration, noLease
        ? async () =>
        {
            byte[]? value = await db.StringGetAsync("key");
            if (value?.Length != size) throw new InvalidOperationException("Wrong reply!");
        }
        : async () =>
        {
            using var value = await db.StringGetLeaseAsync("key");
            if (value?.Length != size) throw new InvalidOperationException("Wrong reply!");
        });
    Report($"client{(noLease ? "/nolease" : "")} port={port} size={size} callers={callers}", r);
    Console.WriteLine($"    GCs gen0/1/2: {GC.CollectionCount(0) - gc.Item1}/{GC.CollectionCount(1) - gc.Item2}/{GC.CollectionCount(2) - gc.Item3}, pause {(GC.GetTotalPauseDuration() - pause).TotalMilliseconds:N0}ms");
}

static async Task<Result> MeasureAsync(int callers, TimeSpan duration, Func<Task> op)
{
    var clock = Stopwatch.StartNew();
    var all = await Task.WhenAll(Enumerable.Range(0, callers).Select(_ => Task.Run(async () =>
    {
        var latencies = new List<long>(1 << 14);
        while (clock.Elapsed < duration)
        {
            var start = Stopwatch.GetTimestamp();
            await op();
            latencies.Add(Stopwatch.GetTimestamp() - start);
        }
        return latencies;
    })));
    return Result.From(all.SelectMany(x => x), clock.Elapsed);
}

// N connections, each with <depth> GETs written back to back and then read back to back: no client library at all
static async Task RawAsync(int port, int size, int connections, int depth, TimeSpan duration)
{
    var request = Encoding.ASCII.GetBytes("*2\r\n$3\r\nGET\r\n$3\r\nkey\r\n");
    var expected = Encoding.ASCII.GetByteCount($"${size}\r\n") + size + 2;
    using (var setup = new TcpClient())
    {
        await setup.ConnectAsync(IPAddress.Loopback, port);
        var set = Encoding.ASCII.GetBytes($"*3\r\n$3\r\nSET\r\n$3\r\nkey\r\n${size}\r\n").Concat(new byte[size]).Concat("\r\n"u8.ToArray()).ToArray();
        await setup.GetStream().WriteAsync(set);
        var ok = new byte[5];
        await setup.GetStream().ReadExactlyAsync(ok);
    }

    var clock = Stopwatch.StartNew();
    var all = await Task.WhenAll(Enumerable.Range(0, connections).Select(_ => Task.Run(async () =>
    {
        using var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        var batch = Enumerable.Repeat(request, depth).SelectMany(x => x).ToArray();
        var buffer = new byte[expected * depth];
        var latencies = new List<long>(1 << 14);
        while (clock.Elapsed < duration)
        {
            var start = Stopwatch.GetTimestamp();
            await stream.WriteAsync(batch);
            await stream.ReadExactlyAsync(buffer);
            var took = Stopwatch.GetTimestamp() - start;
            for (var i = 0; i < depth; i++) latencies.Add(took); // a round trip per batch, counted per GET
        }
        return latencies;
    })));
    Report($"raw port={port} size={size} connections={connections} depth={depth}", Result.From(all.SelectMany(x => x), clock.Elapsed));
}

// What a multiplexer does, with bare sockets: one connection, many callers each writing one small GET under a lock,
// and a single read loop completing replies in order.
static async Task MuxAsync(int port, int size, int callers, TimeSpan duration)
{
    var request = Encoding.ASCII.GetBytes("*2\r\n$3\r\nGET\r\n$3\r\nkey\r\n");
    var expected = Encoding.ASCII.GetByteCount($"${size}\r\n") + size + 2;
    using var client = new TcpClient { NoDelay = true };
    if (int.TryParse(Environment.GetEnvironmentVariable("BENCH_RCVBUF"), out var rcvbuf)) client.ReceiveBufferSize = rcvbuf;
    await client.ConnectAsync(IPAddress.Loopback, port);
    var stream = client.GetStream();
    var set = Encoding.ASCII.GetBytes($"*3\r\n$3\r\nSET\r\n$3\r\nkey\r\n${size}\r\n").Concat(new byte[size]).Concat("\r\n"u8.ToArray()).ToArray();
    await stream.WriteAsync(set);
    var ok = new byte[5];
    await stream.ReadExactlyAsync(ok);

    var pending = new Queue<TaskCompletionSource>();
    var writeLock = new SemaphoreSlim(1, 1);
    _ = Task.Run(async () =>
    {
        var buffer = new byte[64 * 1024];
        long carried = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0) return;
            carried += read;
            while (carried >= expected)
            {
                carried -= expected;
                TaskCompletionSource next;
                lock (pending) next = pending.Dequeue();
                next.TrySetResult();
            }
        }
    });

    async Task GetAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await writeLock.WaitAsync();
        try
        {
            lock (pending) pending.Enqueue(tcs);
            await stream.WriteAsync(request);
        }
        finally
        {
            writeLock.Release();
        }
        await tcs.Task;
    }

    await MeasureAsync(callers, duration / 2, GetAsync);
    Report($"mux port={port} size={size} callers={callers}", await MeasureAsync(callers, duration, GetAsync));
}

static void Report(string label, Result r)
    => Console.WriteLine($"{label,-48} {r.Throughput,10:N0} ops/s  p50 {r.P50,7:N0}us  p99 {r.P99,7:N0}us  max {r.Max,7:N0}us  >10ms {r.Over10ms,6:N0}");

static async Task ServeAsync()
{
    using var key = RSA.Create(2048);
    var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    using var certificate = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pkcs12), null);

    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddSingleton<RedisServer>(new MemoryCacheRedisServer { RedisVersion = new(7, 0) });
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.Listen(IPAddress.Loopback, TcpPort, listen => listen.UseConnectionHandler<RedisConnectionHandler>());
        options.Listen(IPAddress.Loopback, TlsPort, listen => listen.UseHttps(certificate).UseConnectionHandler<RedisConnectionHandler>());
    });
    var app = builder.Build();
    await app.StartAsync();
    Console.WriteLine("ready");
    await app.WaitForShutdownAsync();
}

internal readonly record struct Result(double Throughput, double P50, double P99, double Max, int Over10ms)
{
    public static Result From(IEnumerable<long> ticks, TimeSpan elapsed)
    {
        var sorted = ticks.Order().ToArray();
        double Micros(long t) => t * 1e6 / Stopwatch.Frequency;
        var tenMs = Stopwatch.Frequency / 100;
        return new(
            sorted.Length / elapsed.TotalSeconds,
            Micros(sorted[(int)((sorted.Length - 1) * 0.5)]),
            Micros(sorted[(int)((sorted.Length - 1) * 0.99)]),
            Micros(sorted[^1]),
            sorted.Count(t => t > tenMs));
    }
}
