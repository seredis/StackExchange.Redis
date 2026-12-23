using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using OpenTelemetry;
using OpenTelemetry.Trace;
using StackExchange.Redis.KeyspaceIsolation;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// Runs the OpenTelemetry contrib Redis instrumentation (OpenTelemetry.Instrumentation.StackExchangeRedis, the real
/// package) against this build. It reads the command and key off a private field of <c>ProfiledCommand</c> by
/// reflection, so nothing in our own surface says whether it still works: only running it does (#2897).
/// </summary>
public class OpenTelemetryContribTests(ITestOutputHelper log)
{
    private static readonly ActivitySource Source = new(nameof(OpenTelemetryContribTests));

    [Fact]
    public async Task SpansCarryTheCommandAndKey()
    {
        using var server = new InProcessTestServer(log);
        await using var conn = await ConnectionMultiplexer.ConnectAsync(server.GetClientConfig());
        var spans = await CaptureAsync(conn, async db =>
        {
            await db.StringSetAsync("otel:key", "value");
            Assert.Equal("value", await db.StringGetAsync("otel:key"));
        });

        Assert.Contains(spans, span => Statement(span) == "SET otel:key");
        Assert.Contains(spans, span => Statement(span) == "GET otel:key");
    }

    [Fact]
    public async Task SpansCarryTheScript()
    {
        // a real server: the in-process one has no scripting
        const string Script = "return redis.call('get', KEYS[1])";
        await using var conn = await ConnectAsync(TestConfig.Current.PrimaryServerAndPort);
        var spans = await CaptureAsync(conn, async db =>
        {
            await db.StringSetAsync("otel:script", "value");
            Assert.Equal("value", (string?)await db.ScriptEvaluateAsync(Script, ["otel:script"]));
        });

        // the contrib appends the script text to the command and key when it can find it
        Assert.Contains(spans, span => Statement(span) is { } statement
            && statement.StartsWith("EVAL", StringComparison.Ordinal)
            && statement.EndsWith(Script, StringComparison.Ordinal));
    }

    // the field and property the contrib reads, by reflection, to name each span; read the same way here, so the
    // cases the spans cannot easily show are pinned against the same contract
    [Fact]
    public async Task CommandAndKeyNamesTheFirstKey()
    {
        // a real server: the in-process one does not implement every command used here
        await using var conn = await ConnectAsync(TestConfig.Current.PrimaryServerAndPort);
        var db = conn.GetDatabase();
        var session = new Profiling.ProfilingSession();
        conn.RegisterProfiler(() => session);

        await db.StringGetAsync("single");
        await db.StringGetAsync(["m1", "m2", "m3", "m4"]); // more than two keys: the bitmap form
        await db.StringGetAsync(Enumerable.Range(0, 70).Select(i => (RedisKey)("t" + i)).ToArray()); // past 62 arguments
        await Ignore(db.StringBitOperationAsync(Bitwise.And, "otel:dest", "otel:src1", "otel:src2")); // BITOP AND dest ...: the first argument is not a key
        await db.WithKeyPrefix("p:").StringGetAsync("prefixed");
        await conn.GetSubscriber().PublishAsync(RedisChannel.Literal("news"), "hello"); // a channel, reported as v3 did
        await db.PingAsync(); // no key at all

        var batch = db.CreateBatch(); // copied into the operation's own buffer; the key marks must survive that
        var batched = batch.StringSetAsync("otel:batched", "v");
        batch.Execute();
        await batched;

        var profiled = session.FinishProfiling().ToList();
        var reported = profiled.Select(CommandAndKey).ToList();
        foreach (var line in reported) log.WriteLine(line ?? "(none)");

        // the supported API (TryGetCommandAndKey) reads the same capture, so it must agree on every shape here
        foreach (var command in profiled)
        {
            Assert.True(Profiling.ProfiledCommandExtensions.TryGetCommandAndKey(command, out var viaApi));
            Assert.Equal(CommandAndKey(command), viaApi);
        }

        Assert.Contains("GET single", reported);
        Assert.Contains("MGET m1", reported);
        Assert.Contains("MGET t0", reported);
        Assert.Contains("BITOP otel:dest", reported);
        Assert.Contains("GET p:prefixed", reported);
        Assert.Contains("PUBLISH news", reported);
        Assert.Contains("PING", reported);
        Assert.Contains("SET otel:batched", reported);

        static async Task Ignore(Task task)
        {
            try { await task; } catch (RedisServerException) { } // the reply does not matter; the profile does
        }
    }

    private static string? CommandAndKey(Profiling.IProfiledCommand command)
    {
        var message = command.GetType().GetField("Message", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)?.GetValue(command);
        return message?.GetType().GetProperty("CommandAndKey")?.GetValue(message) as string;
    }

    private static async Task<ConnectionMultiplexer> ConnectAsync(string configuration)
    {
        try
        {
            return await ConnectionMultiplexer.ConnectAsync(configuration);
        }
        catch (RedisConnectionException ex)
        {
            Assert.Skip($"Unable to connect to server: {ex.Message}");
            throw;
        }
    }

    private async Task<List<Activity>> CaptureAsync(IConnectionMultiplexer conn, Func<IDatabase, Task> work)
    {
        var exported = new List<Activity>();

        using (var tracing = Sdk.CreateTracerProviderBuilder()
            .AddSource(Source.Name)
            .AddRedisInstrumentation(conn, options =>
            {
                options.SetVerboseDatabaseStatements = true;
                options.FlushInterval = TimeSpan.FromMilliseconds(100);
            })
            .AddInMemoryExporter(exported)
            .Build())
        {
            using (Source.StartActivity("parent"))
            {
                await work(conn.GetDatabase());
            }

            // the instrumentation drains its profiling sessions on a timer
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && !HasRedisSpans(exported))
            {
                await Task.Delay(50);
            }
        }

        var spans = exported.Where(a => a.Source.Name != Source.Name).ToList();
        foreach (var span in spans)
        {
            log.WriteLine($"{span.DisplayName}: {Statement(span) ?? "(no statement)"}");
        }

        Assert.NotEmpty(spans);
        return spans;
    }

    private static bool HasRedisSpans(List<Activity> exported)
    {
        lock (exported)
        {
            return exported.Any(a => a.Source.Name != Source.Name);
        }
    }

    // the old and new semantic conventions name it differently; the contrib picks by OTEL_SEMCONV_STABILITY_OPT_IN
    private static string? Statement(Activity span)
        => span.GetTagItem("db.query.text") as string ?? span.GetTagItem("db.statement") as string;
}
