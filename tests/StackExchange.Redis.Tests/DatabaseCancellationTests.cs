using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis.Availability;
using StackExchange.Redis.KeyspaceIsolation;
using StackExchange.Redis.Protocol;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary><see cref="DatabaseCancellationExtensions.WithCancellation"/>: the token for the <see cref="IDatabaseAsync"/> API.</summary>
public class DatabaseCancellationTests
{
    private sealed class TokenRecordingExecutor() : FakeExecutor(":1\r\n")
    {
        public List<CancellationToken> Tokens { get; } = [];

        // a token that can cancel is refused up front by an executor that cannot, so claim we can
        public override bool CanCancel => true;

        public override ValueTask<RespPayload> SendAsync(RespRequest request, CancellationToken cancellationToken = default)
        {
            Tokens.Add(cancellationToken);
            return cancellationToken.IsCancellationRequested
                ? new(Task.FromCanceled<RespPayload>(cancellationToken))
                : base.SendAsync(request, cancellationToken);
        }

        public override ValueTask<EndPoint?> IdentifyEndpointAsync(RedisKey key, CommandFlags flags, CancellationToken cancellationToken = default)
        {
            Tokens.Add(cancellationToken);
            return default;
        }
    }

    private static RedisDatabase Create(FakeExecutor executor, object? asyncState = null)
        => new(new RespDatabaseContext(new RespContext(NoTransactions).WithExecutor(executor)), null!, asyncState);

    // the lock commands fall back to a transaction on old servers, which a fake executor can't run; without MULTI, they
    // fall back to a plain command
    private static readonly CommandMap NoTransactions = CommandMap.Create(["MULTI"], available: false);

    // the members that don't send a command of their own
    private static readonly HashSet<string> NotCommands = ["WaitAsync"];

    public static IEnumerable<TheoryDataRow<string, string>> Commands()
        => from method in Methods()
           from version in new[] { "2.6", "8.8" } // old enough for every fallback, and new enough to need none
           select new TheoryDataRow<string, string>(Describe(method), version);

    private static IEnumerable<MethodInfo> Methods()
        => from type in new[] { typeof(IDatabaseAsync) }.Concat(typeof(IDatabaseAsync).GetInterfaces())
           from method in type.GetMethods()
           where typeof(Task).IsAssignableFrom(method.ReturnType) && !NotCommands.Contains(method.Name)
           select method;

    private static string Describe(MethodInfo method)
        => $"{method.Name}({string.Join(", ", method.GetParameters().Select(p => p.ParameterType.ToString()))})";

    /// <summary>
    /// Every command, so that a member which forgets the token fails here rather than silently not cancelling.
    /// </summary>
    [Theory]
    [MemberData(nameof(Commands))]
    public async Task EveryCommandSendsTheToken(string command, string version)
    {
        var method = Methods().Single(m => Describe(m) == command);
        var executor = new TokenRecordingExecutor { Features = new RedisFeatures(new Version(version)) };
        using var cts = new CancellationTokenSource();
        var db = Create(executor).WithCancellation(cts.Token);

        Exception? fault = null;
        try
        {
            await (Task)method.Invoke(db, [.. method.GetParameters().Select(Argument)])!;
        }
        catch (Exception ex)
        {
            fault = ex; // the scripted reply doesn't suit every command; what matters is what was sent
        }

        Assert.True(executor.Tokens.Count != 0, $"nothing was sent: {fault}");
        Assert.All(executor.Tokens, token => Assert.Equal(cts.Token, token));
    }

    [Fact]
    public async Task EveryScanSendsTheToken()
    {
        using var cts = new CancellationTokenSource();
        await Check(db => db.HashScanAsync("key"));
        await Check(db => db.HashScanNoValuesAsync("key"));
        await Check(db => db.SetScanAsync("key"));
        await Check(db => db.SortedSetScanAsync("key"));
        await Check(db => db.VectorSetRangeEnumerateAsync("key"));

        async Task Check<T>(Func<IDatabaseAsync, IAsyncEnumerable<T>> scan)
        {
            foreach (var version in new[] { "2.6", "8.8" }) // 2.6 has no SCAN, so reads everything in one command
            {
                var executor = new TokenRecordingExecutor { Features = new RedisFeatures(new Version(version)) };
                try
                {
                    await foreach (var item in scan(Create(executor).WithCancellation(cts.Token))) { }
                }
                catch (RedisException) { } // the scripted reply isn't a page
                catch (InvalidOperationException) { }

                Assert.NotEmpty(executor.Tokens);
                Assert.All(executor.Tokens, token => Assert.Equal(cts.Token, token));
            }
        }
    }

    [Fact]
    public async Task ACancelledTokenSendsNothing()
    {
        var executor = new TokenRecordingExecutor();
        var db = Create(executor).WithCancellation(new CancellationToken(canceled: true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.StringGetAsync("key"));
        Assert.False(executor.HasSent);
    }

    [Fact]
    public async Task ASecondTokenReplacesTheFirst()
    {
        using CancellationTokenSource first = new(), second = new();
        var executor = new TokenRecordingExecutor();
        var original = Create(executor);

        var db = original.WithCancellation(first.Token);
        Assert.Same(db, db.WithCancellation(first.Token));

        await db.WithCancellation(second.Token).KeyDeleteAsync("key");
        await db.WithCancellation(CancellationToken.None).KeyDeleteAsync("key");
        await db.KeyDeleteAsync("key");
        await original.KeyDeleteAsync("key");
        Assert.Equal([second.Token, CancellationToken.None, first.Token, CancellationToken.None], executor.Tokens);
    }

    [Fact]
    public async Task RebuiltDatabasesKeepTheToken()
    {
        using var cts = new CancellationTokenSource();
        var executor = new TokenRecordingExecutor();
        var db = Create(executor).WithCancellation(cts.Token);

        await Check(() => db.WithRetry(RetryPolicy.Default).KeyDeleteAsync("key"));
        await Check(() => ((IDatabase)db).WithKeyPrefix("prefix:").KeyDeleteAsync("key"));
        await Check(() => ((IDatabase)db).WithKeyPrefix("prefix:").ScriptEvaluateAsync(LuaScript.Prepare("return @key"), new { key = (RedisKey)"key" }));

        async Task Check(Func<Task> command)
        {
            executor.Tokens.Clear();
            await command();
            Assert.NotEmpty(executor.Tokens);
            Assert.All(executor.Tokens, token => Assert.Equal(cts.Token, token));
        }
    }

    /// <summary>Pins the documented limit: the groups take their own token.</summary>
    [Fact]
    public async Task TheGroupsDoNotUseTheToken()
    {
        using var cts = new CancellationTokenSource();
        var executor = new TokenRecordingExecutor();
        await Create(executor).WithCancellation(cts.Token).Keys.DeleteAsync("key");
        Assert.Equal([CancellationToken.None], executor.Tokens);
    }

    [Fact]
    public void BatchesAndTransactionsAreRefused()
    {
        using var cts = new CancellationTokenSource();
        var db = Create(new TokenRecordingExecutor()).WithCancellation(cts.Token);
        Assert.Contains("WithCancellation", Assert.Throws<NotSupportedException>(() => db.CreateTransaction()).Message);
        Assert.Contains("WithCancellation", Assert.Throws<NotSupportedException>(() => ((IDatabase)db).CreateBatch()).Message);
    }

    [Fact]
    public void AForeignDatabaseIsRefused()
    {
        using var cts = new CancellationTokenSource();
        var foreign = NSubstitute.Substitute.For<IDatabaseAsync>();
        Assert.Throws<NotSupportedException>(() => foreign.WithCancellation(cts.Token));
        Assert.Same(foreign, foreign.WithCancellation(CancellationToken.None)); // nothing to honour
        Assert.Throws<ArgumentNullException>(() => default(IDatabaseAsync)!.WithCancellation(cts.Token));
    }

    private static object? Argument(ParameterInfo parameter) => parameter.Name switch
    {
        "command" => "PING",
        "hash" => new byte[20],
        "minId" or "maxId" or "start" or "end" when parameter.ParameterType == typeof(RedisValue?) => null,
        "trimMode" or "mode" => Enum.ToObject(parameter.ParameterType, 0),
        "useApproximateMaxLength" => true,
        "skip" => 0L,
        "take" or "operand" => null,
        _ => Argument(parameter.ParameterType),
    };

    private static object? Argument(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(CommandFlags)) return CommandFlags.None;
        if (type == typeof(RedisKey)) return (RedisKey)"key";
        if (type == typeof(RedisValue)) return (RedisValue)1;
        if (type == typeof(RedisChannel)) return RedisChannel.Literal("channel");
        if (type == typeof(string)) return "return 1";
        if (type == typeof(int)) return 1;
        if (type == typeof(long)) return 1L;
        if (type == typeof(DateTime)) return new DateTime(2100, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        if (type == typeof(TimeSpan)) return TimeSpan.FromMinutes(1);
        if (type == typeof(EndPoint)) return new DnsEndPoint("localhost", 6379);
        if (type == typeof(GeoSearchShape)) return new GeoSearchCircle(1);
        if (type == typeof(BlessFlags)) return Enum.GetValues(type).Cast<BlessFlags>().First(x => x != 0);
        if (type == typeof(StreamPosition)) return new StreamPosition("key", "0-0");
        if (type == typeof(StreamConfiguration)) return new StreamConfiguration { IdmpDuration = 100 };
        if (type == typeof(LuaScript)) return LuaScript.Prepare("return 1");
        if (type == typeof(LoadedLuaScript)) return new LoadedLuaScript(LuaScript.Prepare("return 1"), new byte[20]);
        if (type == typeof(HashImport)) return HashImport.Create("field");
        if (type == typeof(ArrayGrepRequest))
        {
            var request = new ArrayGrepRequest();
            request.AddPredicate(ArrayGrepRequest.Predicate.Exact("value"));
            return request;
        }

        if (type == typeof(ReadOnlyMemory<RedisValue>)) return new ReadOnlyMemory<RedisValue>([1]);
        if (type == typeof(ArrayOperation)) return ArrayOperation.Sum;
        if (type == typeof(BitFieldOperation)) return BitFieldOperation.Get(BitFieldEncoding.Unsigned(8), 0);
        if (type == typeof(ReadOnlyMemory<BitFieldOperation>)) return new ReadOnlyMemory<BitFieldOperation>([BitFieldOperation.Get(BitFieldEncoding.Unsigned(8), 0)]);
        if (type == typeof(VectorSetAddRequest)) return VectorSetAddRequest.Member("element", new float[] { 1 });
        if (type == typeof(VectorSetSimilaritySearchRequest)) return VectorSetSimilaritySearchRequest.ByMember("member");
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
        {
            return Activator.CreateInstance(type, [.. type.GetGenericArguments().Select(Argument)]);
        }

        if (type.IsArray)
        {
            var array = Array.CreateInstance(type.GetElementType()!, 1);
            array.SetValue(Argument(type.GetElementType()!), 0);
            return array;
        }

        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}
