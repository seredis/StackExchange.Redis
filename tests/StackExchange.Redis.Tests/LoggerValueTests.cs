using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// Structured-logging providers can serialize a logged value's whole object graph (NLog's JsonLayout with
/// MaxRecursionLimit of 2 or more, for example). A raw <see cref="PhysicalBridge"/> reached the password through
/// <c>Bridge.Multiplexer.Configuration</c> (#3467). Every event must log simple values, or a <c>*LogValue</c> wrapper
/// that exposes nothing but <see cref="object.ToString"/>.
/// </summary>
public class LoggerValueTests(ITestOutputHelper output) : TestBase(output)
{
    private static readonly HashSet<Type> SimpleTypes =
    [
        typeof(string), typeof(TimeSpan), typeof(Version), typeof(IPAddress), typeof(RedisKey),
    ];

    [Fact]
    public void EventsLogOnlySimpleValuesOrLogValueWrappers()
    {
        var events = (
            from method in typeof(LoggerExtensions).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            where method.GetCustomAttribute<LoggerMessageAttribute>() is not null
            select method).ToList();
        Assert.NotEmpty(events); // if reflection stops finding them, the test is vacuous

        var problems = new List<string>();
        foreach (var method in events)
        {
            foreach (var parameter in method.GetParameters().Skip(1)) // skip "this ILogger"
            {
                var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
                bool ok = type.IsPrimitive || type.IsEnum || SimpleTypes.Contains(type)
                    || typeof(Exception).IsAssignableFrom(type) // the logger's exception argument, not a structured value
                    || IsLogValueWrapper(type);
                if (!ok) problems.Add($"{method.Name}: {parameter.Name} is {type.Name}; wrap it in a *LogValue struct");
            }
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    // a wrapper exposes nothing a serializer can walk into: no public fields or properties
    private static bool IsLogValueWrapper(Type type)
        => type.IsValueType && type.Name.EndsWith("LogValue", StringComparison.Ordinal)
        && type.GetFields(BindingFlags.Instance | BindingFlags.Public).Length == 0
        && type.GetProperties(BindingFlags.Instance | BindingFlags.Public).Length == 0;

    [Fact]
    public async Task ResurrectingDoesNotExposeThePassword()
    {
        const string Password = "s3cret-redis-key";
        var logger = new GraphWalkingLogger(Password, maxDepth: 4);
        var options = ConfigurationOptions.Parse($"127.0.0.1:1,password={Password},abortConnect=false,connectTimeout=100");
        options.LoggerFactory = new LoggerTests.TestWrapperLoggerFactory(logger);

        await using var conn = await ConnectionMultiplexer.ConnectAsync(options);
        for (var deadline = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < deadline && !logger.SawResurrecting; await Task.Delay(100))
        {
        }

        Assert.True(logger.SawResurrecting, "the bridge never logged a reconnect attempt");
        Assert.True(logger.Leaks.Count == 0, string.Join(Environment.NewLine, logger.Leaks));
    }

    private const string Canary = "canary-7f3a9c";

    /// <summary>
    /// A password must never reach anything a user is likely to log: our log events (formatted, structured, or
    /// via an exception), the connect log, exceptions thrown to callers, or the status and counter reports.
    /// </summary>
    [Fact]
    public async Task PasswordNeverReachesLogsExceptionsOrStatus()
    {
        using var server = new InProcessTestServer(Output) { Password = Canary };
        var logger = new GraphWalkingLogger(Canary, maxDepth: 4);
        var options = server.GetClientConfig();
        options.Password = Canary;
        options.LoggerFactory = new LoggerTests.TestWrapperLoggerFactory(logger);
        var connectLog = new StringWriter();

        await using var conn = await ConnectionMultiplexer.ConnectAsync(options, connectLog);
        Assert.Contains(Canary, conn.Configuration); // the canary is live: the public pass-through does carry it

        var db = conn.GetDatabase();
        await db.PingAsync();
        var ep = options.EndPoints[0];
        var srv = conn.GetServer(ep);
        srv.SimulateConnectionFailure(SimulatedFailureType.All);
        for (var deadline = DateTime.UtcNow.AddSeconds(10); DateTime.UtcNow < deadline && !srv.IsConnected; await Task.Delay(50))
        {
        }
        await db.PingAsync();

        logger.Check("connect log", connectLog.ToString());
        logger.Check("GetStatus()", conn.GetStatus());
        logger.Check("multiplexer ToString()", conn.ToString());
        logger.Check("server ToString()", srv.ToString());
        logger.Check("GetCounters()", conn.GetCounters().ToString());
        logger.Check("server GetCounters()", srv.GetCounters().ToString());
        logger.Check("ClientName", conn.ClientName);
        Assert.True(logger.Leaks.Count == 0, string.Join(Environment.NewLine, logger.Leaks));
    }

    [Fact]
    public async Task WrongPasswordIsNotEchoed()
    {
        using var server = new InProcessTestServer(Output) { Password = "the-right-one" };
        var logger = new GraphWalkingLogger(Canary, maxDepth: 4);
        var options = server.GetClientConfig();
        options.Password = Canary;
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 1000;
        options.LoggerFactory = new LoggerTests.TestWrapperLoggerFactory(logger);
        var connectLog = new StringWriter();

        await using (var conn = await ConnectionMultiplexer.ConnectAsync(options, connectLog))
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => conn.GetDatabase().PingAsync());
            logger.Check("command exception", ex.ToString());
            logger.Check("GetStatus()", conn.GetStatus());
        }

        options.AbortOnConnectFail = true;
        var connectEx = await Assert.ThrowsAnyAsync<Exception>(() => ConnectionMultiplexer.ConnectAsync(options, connectLog));
        logger.Check("connect exception", connectEx.ToString());
        logger.Check("connect log", connectLog.ToString());
        Assert.True(logger.Leaks.Count == 0, string.Join(Environment.NewLine, logger.Leaks));
    }

    [Fact]
    public async Task UnreachableServerDoesNotExposeThePassword()
    {
        var logger = new GraphWalkingLogger(Canary, maxDepth: 4);
        var options = ConfigurationOptions.Parse($"127.0.0.1:1,password={Canary},abortConnect=false,connectTimeout=100,syncTimeout=500,asyncTimeout=500");
        options.LoggerFactory = new LoggerTests.TestWrapperLoggerFactory(logger);
        var connectLog = new StringWriter();

        await using (var conn = await ConnectionMultiplexer.ConnectAsync(options, connectLog))
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => conn.GetDatabase().StringGetAsync("k"));
            logger.Check("command exception", ex.ToString());
            var syncEx = Assert.ThrowsAny<Exception>(() => conn.GetDatabase().StringGet("k"));
            logger.Check("sync command exception", syncEx.ToString());
            logger.Check("GetStatus()", conn.GetStatus());
        }

        options.AbortOnConnectFail = true;
        var connectEx = await Assert.ThrowsAnyAsync<Exception>(() => ConnectionMultiplexer.ConnectAsync(options, connectLog));
        logger.Check("connect exception", connectEx.ToString());
        logger.Check("connect log", connectLog.ToString());
        Assert.True(logger.Leaks.Count == 0, string.Join(Environment.NewLine, logger.Leaks));
    }

    private sealed class ByReference : IEqualityComparer<object> // System.Collections.Generic's is net5+
    {
        public static readonly ByReference Instance = new();
        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    /// <summary>Walks each structured value's public properties, as a deep-serializing provider would.</summary>
    private sealed class GraphWalkingLogger(string secret, int maxDepth) : ILogger
    {
        public volatile bool SawResurrecting;
        public readonly List<string> Leaks = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == nameof(LoggerExtensions.LogInformationResurrecting)) SawResurrecting = true;
            Check(eventId.Name + " (message)", formatter(state, exception));
            Check(eventId.Name + " (exception)", exception?.ToString());
            if (state is not IEnumerable<KeyValuePair<string, object?>> values) return;
            foreach (var pair in values)
            {
                Walk(eventId.Name + "." + pair.Key, pair.Value, 0, new HashSet<object>(ByReference.Instance));
            }
        }

        public void Check(string path, string? text)
        {
            if (text is not null && text.Contains(secret))
            {
                lock (Leaks) Leaks.Add(path);
            }
        }

        private void Walk(string path, object? value, int depth, HashSet<object> seen)
        {
            if (value is null || depth > maxDepth || (!value.GetType().IsValueType && !seen.Add(value))) return;
            string? text;
            try { text = value.ToString(); }
            catch { text = null; }
            if (text is not null && text.Contains(secret))
            {
                // a wrapper's ToString is what gets written; a leaf string is too
                lock (Leaks) Leaks.Add(path);
                return;
            }
            if (value is string || value.GetType().IsPrimitive || value is IEnumerable) return;
            foreach (var property in value.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (property.GetIndexParameters().Length != 0) continue;
                object? child;
                try { child = property.GetValue(value); }
                catch { continue; }
                Walk(path + "." + property.Name, child, depth + 1, seen);
            }
        }
    }
}
