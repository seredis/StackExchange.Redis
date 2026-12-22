using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using OpenTelemetry;
using OpenTelemetry.Trace;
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
