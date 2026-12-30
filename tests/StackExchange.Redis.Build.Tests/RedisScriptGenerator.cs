using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace StackExchange.Redis.Build.Tests;

/// <summary>
/// <c>[RedisScript]</c>: what the generator emits, that it compiles against the real library, and what it refuses.
/// </summary>
/// <remarks>
/// That the emitted scripts behave on a server is <c>DeclaredScriptTests</c> in the main test project; the Lua binding
/// itself is pinned against real servers by <see cref="LuaBindingOnServer"/>.
/// </remarks>
public class RedisScriptGenerator
{
    private static (GeneratorDriverRunResult Result, Compilation Output) Run(string source, LanguageVersion version = LanguageVersion.Preview)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path))
            .Append(MetadataReference.CreateFromFile(typeof(Protocol.RespCommand).Assembly.Location))
            .ToArray();

        var parse = new CSharpParseOptions(version);
        var compilation = CSharpCompilation.Create(
            "Probe",
            [CSharpSyntaxTree.ParseText(source, parse)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
                .WithSpecificDiagnosticOptions([new("SER105", ReportDiagnostic.Suppress)]));

        GeneratorDriver driver = CSharpGeneratorDriver.Create([new Build.RedisScriptGenerator().AsSourceGenerator()], parseOptions: parse);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        return (driver.GetRunResult(), output);
    }

    private static void Compiles(Compilation output)
        => Assert.Empty(output.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error));

    private const string Usings = "using System; using System.Threading; using System.Threading.Tasks; using StackExchange.Redis;\n";

    [Fact]
    public void TheDesignExample()
    {
        var (result, output) = Run(Usings + """"
            public static partial class RateLimits
            {
                [RedisScript("""
                    local count = redis.call('INCR', key)
                    if count == 1 then redis.call('EXPIRE', key, windowSeconds) end
                    return count <= limit
                    """)]
                public static partial ValueTask<bool> TryAcquireAsync(this IDatabase db, RedisKey key, int windowSeconds, long limit, CancellationToken cancellationToken = default);
            }
            """");

        Assert.Empty(result.Diagnostics);
        var generated = Assert.Single(result.GeneratedTrees).ToString();

        // the script, bound, once
        Assert.Contains("new(\"local key=KEYS[1]; local windowSeconds=tonumber(ARGV[1]); local limit=tonumber(ARGV[2]); local count = redis.call('INCR', key)\\n", generated);

        // the call: keys and values from the stack, the token passed through
        Assert.Contains("[key], [(global::StackExchange.Redis.RedisValue)windowSeconds, (global::StackExchange.Redis.RedisValue)(limit is >= -9007199254740992L and <= 9007199254740992L ? limit : throw new global::System.ArgumentOutOfRangeException(nameof(limit), limit, ", generated);
        Assert.Contains("], global::StackExchange.Redis.Protocol.RespHandlers.Boolean, global::StackExchange.Redis.CommandFlags.None, cancellationToken);", generated);
        Compiles(output);
    }

    [Fact]
    public void EveryReceiverAndReplyCompiles()
    {
        var (result, output) = Run(Usings + """
            public static partial class S
            {
                [RedisScript("return redis.call('GET', key)")]
                public static partial ValueTask<RedisValue> A(this RedisScripts s, RedisKey key);

                [RedisScript("return redis.call('GET', key)", Retry = CommandFlags.CommandRetryReadOnly)]
                public static partial ValueTask<string?> B(this IDatabase db, RedisKey key, CommandFlags flags);

                [RedisScript("redis.call('SET', key, value)")]
                public static partial ValueTask C(this RespDatabaseContext ctx, RedisKey key, RedisValue value);

                [RedisScript("return redis.call('INCRBYFLOAT', key, by)")]
                public static partial ValueTask<double> D(this IDatabase db, RedisKey key, double by);

                [RedisScript("return redis.call('DEL', unpack(keys))")]
                public static partial ValueTask<long> E(this IDatabase db, ReadOnlySpan<RedisKey> keys);

                [RedisScript("if flag then return redis.call('TTL', key) end return nil")]
                public static partial ValueTask<long?> F(this IDatabase db, RedisKey key, bool flag);

                [RedisScript("return redis.call('MGET', unpack(keys))")]
                public static partial ValueTask<RespResult> G(this IDatabase db, RedisKey[] keys);

                [RedisScript("return redis.call('INCR', key)")]
                public static partial ValueTask<long> I(this RespBatch batch, RedisKey key);

                [RedisScript("return #values + #prefix + n")]
                public static partial ValueTask<long> H(this IDatabase db, string prefix, byte n, params RedisValue[] values);
            }
            """);

        Assert.Empty(result.Diagnostics);
        var generated = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("retry: global::StackExchange.Redis.CommandFlags.CommandRetryReadOnly", generated);
        Assert.Contains("Scripts.ExecuteAsync(", generated);
        Compiles(output);
    }

    [Fact]
    public void AListAfterScalarsIsCopiedOnce()
    {
        var (result, output) = Run(Usings + """
            public static partial class S
            {
                [RedisScript("return redis.call('SADD', key, unpack(members))")]
                public static partial ValueTask<long> AddAll(this IDatabase db, RedisKey key, ReadOnlySpan<RedisValue> members);

                [RedisScript("return redis.call('SUNIONSTORE', dest, unpack(sources))")]
                public static partial ValueTask<long> Union(this IDatabase db, RedisKey dest, ReadOnlySpan<RedisKey> sources);
            }
            """);

        Assert.Empty(result.Diagnostics);
        var generated = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("for __i=1,#ARGV do members[#members+1]=ARGV[__i] end;", generated);
        Assert.Contains("for __i=2,#KEYS do sources[#sources+1]=KEYS[__i] end;", generated);
        Assert.Contains("var __keys = new global::StackExchange.Redis.RedisKey[1 + ", generated);
        Compiles(output);
    }

    [Fact]
    public void AnUnreadParameterIsAWarning()
    {
        var (result, output) = Run(Usings + """
            public static partial class S
            {
                [RedisScript("return redis.call('GET', key)")]
                public static partial ValueTask<RedisValue> Get(this IDatabase db, RedisKey key, long kee);
            }
            """);

        var d = Assert.Single(result.Diagnostics);
        Assert.Equal("SER353", d.Id);
        Assert.Equal(DiagnosticSeverity.Warning, d.Severity);
        Assert.Contains("'kee'", d.GetMessage());

        // a warning, so the method is still implemented: a key passed only to route the call is legitimate
        Assert.Single(result.GeneratedTrees);
        Compiles(output);
    }

    [Theory]
    [InlineData("#!lua\nreturn redis.call('GET', key)", true)]
    [InlineData("#!lua flags=allow-oom\nreturn redis.call('GET', key)", true)]
    [InlineData("#!lua flags=no-writes\nreturn redis.call('GET', key)", false)]
    [InlineData("#!lua flags=allow-stale,no-writes\nreturn redis.call('GET', key)", false)]
    [InlineData("return redis.call('GET', key)", false)]
    public void ReadOnlyNeedsNoWritesInTheShebang(string script, bool refused)
    {
        var (result, output) = Run(Usings + $$""""
            public static partial class S
            {
                [RedisScript("""
                {{script.Replace("\n", "\n    ")}}
                """, Retry = CommandFlags.CommandRetryReadOnly)]
                public static partial ValueTask<RedisValue> Get(this IDatabase db, RedisKey key);
            }
            """");

        if (refused)
        {
            var d = Assert.Single(result.Diagnostics);
            Assert.Equal("SER352", d.Id);
            Assert.Contains("flags=no-writes", d.GetMessage());
        }
        else
        {
            Assert.Empty(result.Diagnostics);
            Compiles(output);
        }
    }

    [Theory]
    [InlineData("CommandFlags.CommandRetryReadOnly", "CommandRetryReadOnly")]
    [InlineData("CommandFlags.CommandRetryWriteChecked", "CommandRetryWriteChecked")]
    [InlineData("CommandFlags.CommandRetryWriteLastWins", "CommandRetryWriteLastWins")]
    [InlineData("CommandFlags.CommandRetryNever", "CommandRetryNever")]
    [InlineData("CommandFlags.CommandRetryWriteAccumulating", null)] // the default: nothing to emit
    [InlineData("CommandFlags.None", null)]
    public void RetryCategoryIsCarried(string declared, string? emitted)
    {
        var (result, output) = Run(Usings + $$"""
            public static partial class S
            {
                [RedisScript("return redis.call('SET', key, value)", Retry = {{declared}})]
                public static partial ValueTask<RedisValue> Put(this IDatabase db, RedisKey key, RedisValue value);
            }
            """);

        Assert.Empty(result.Diagnostics);
        var generated = Assert.Single(result.GeneratedTrees).ToString();
        if (emitted is null) Assert.DoesNotContain("retry:", generated);
        else Assert.Contains("retry: global::StackExchange.Redis.CommandFlags." + emitted + ")", generated);
        Compiles(output);
    }

    [Theory]
    [InlineData("CommandFlags.CommandRetryReadOnly | CommandFlags.PreferReplica")]
    [InlineData("CommandFlags.CommandRetryWriteChecked | CommandFlags.FireAndForget")]
    [InlineData("CommandFlags.CommandRetryAlways")]
    [InlineData("CommandFlags.CommandRetryConnection")]
    [InlineData("CommandFlags.CommandRetryServerAdmin")]
    [InlineData("CommandFlags.PreferReplica")]
    public void RetryMustBeExactlyOneScriptCategory(string declared)
    {
        var (result, _) = Run(Usings + $$"""
            public static partial class S
            {
                [RedisScript("return redis.call('GET', key)", Retry = {{declared}})]
                public static partial ValueTask<RedisValue> Get(this IDatabase db, RedisKey key);
            }
            """);

        var d = Assert.Single(result.Diagnostics);
        Assert.Equal("SER352", d.Id);
        Assert.Contains("exactly one of", d.GetMessage());
    }

    [Theory]
    [InlineData(CommandFlags.CommandRetryReadOnly)]
    [InlineData(CommandFlags.CommandRetryWriteChecked)]
    [InlineData(CommandFlags.CommandRetryWriteLastWins)]
    [InlineData(CommandFlags.CommandRetryWriteAccumulating)]
    [InlineData(CommandFlags.CommandRetryNever)]
    public void RetryCategoryValuesMatchTheLibrary(CommandFlags category)
        // the generator cannot reference the library, so it holds the values itself; this is what keeps them honest
        => Assert.Equal(category.ToString(), StackExchange.Redis.Build.RedisScriptGenerator.RetryCategoryName((int)category));

    [Fact]
    public void ValkeysServerAliasIsKnown()
    {
        var (result, output) = Run(Usings + """
            public static partial class S
            {
                [RedisScript("return server.call('GET', key)")]
                public static partial ValueTask<RedisValue> Get(this IDatabase db, RedisKey key);
            }
            """);

        Assert.Empty(result.Diagnostics);
        Compiles(output);
    }

    [Fact]
    public void WideIntegersAreRangeChecked()
    {
        var (result, output) = Run(Usings + """
            public static partial class S
            {
                [RedisScript("return a + b + c")]
                public static partial ValueTask<long> Add(this IDatabase db, long a, ulong b, int c);
            }
            """);

        Assert.Empty(result.Diagnostics);
        Compiles(output);
        var generated = Assert.Single(result.GeneratedTrees).ToString();
        Assert.Contains("(a is >= -9007199254740992L and <= 9007199254740992L ? a : throw ", generated);
        Assert.Contains("(b <= 9007199254740992UL ? b : throw ", generated);
        Assert.Contains("(global::StackExchange.Redis.RedisValue)c", generated);
    }

    [Fact]
    public void ParameterModifiersAreKept()
    {
        var (result, output) = Run(Usings + """
            public static partial class S
            {
                [RedisScript("return #keys + n")]
                public static partial ValueTask<long> Count(this IDatabase db, in int n, scoped ReadOnlySpan<RedisKey> keys);
            }
            """);

        Assert.Empty(result.Diagnostics);
        Compiles(output);
        Assert.Contains("in int n, scoped global::System.ReadOnlySpan<global::StackExchange.Redis.RedisKey> keys)", Assert.Single(result.GeneratedTrees).ToString());
    }

    [Theory]
    [InlineData("return redis.call('GET', key", "SER312")]
    [InlineData("return redis.call('GET', @key)", "SER355")]
    [InlineData("local key = 'x' return key", "SER354")]
    [InlineData("return redis.call('GET', KEYS[1]) .. tostring(key)", "SER356")]
    [InlineData("return reids.call('GET', key)", "SER313")]
    [InlineData("seen = 1 return redis.call('GET', key)", "SER314")]
    [InlineData("print(key) return 1", "SER313")]
    public void ScriptProblemsAreReported(string script, string id)
    {
        var (result, _) = Run(Usings + $$""""
            public static partial class S
            {
                [RedisScript("""
                    {{script}}
                    """)]
                public static partial ValueTask<RedisValue> Get(this IDatabase db, RedisKey key);
            }
            """");

        Assert.Contains(result.Diagnostics, d => d.Id == id);
    }

    [Fact]
    public void ASyntaxErrorPointsAtItsLine()
    {
        var source = Usings + """"
            public static partial class S
            {
                [RedisScript("""
                    local v = redis.call('GET', key)
                    if v then return v
                    """)]
                public static partial ValueTask<RedisValue> Get(this IDatabase db, RedisKey key);
            }
            """";
        var (result, _) = Run(source);

        var d = Assert.Single(result.Diagnostics);
        Assert.Equal("SER312", d.Id);
        var line = d.Location.GetLineSpan().StartLinePosition.Line;
        Assert.Equal("if v then return v", source.Split('\n')[line].Trim());
    }

    [Theory]
    [InlineData("public static partial ValueTask<RedisValue> Get(this string s, RedisKey key);", "'this' parameter")]
    [InlineData("public static partial ValueTask<RedisValue> Get(this IDatabase db, RedisKey key, TimeSpan t);", "'t'")]
    [InlineData("public static partial ValueTask<DateTime> Get(this IDatabase db, RedisKey key);", "no reply handler")]
    [InlineData("public static partial Task<RedisValue> Get(this IDatabase db, RedisKey key);", "ValueTask")]
    [InlineData("public static partial ValueTask<long> Get(this IDatabase db, RedisKey[] key, RedisKey other);", "list")]
    public void ShapesItCannotImplementAreErrors(string declaration, string detail)
    {
        var (result, _) = Run(Usings + $$"""
            public static partial class S
            {
                [RedisScript("return redis.call('GET', key) or other")]
                {{declaration}}
            }
            """);

        var d = Assert.Single(result.Diagnostics, d => d.Id == "SER352");
        Assert.Equal(DiagnosticSeverity.Error, d.Severity);
        Assert.Contains(detail, d.GetMessage());
    }

    [Fact]
    public void AParameterNamedAfterAGlobalIsAnError()
    {
        var (result, _) = Run(Usings + """
            public static partial class S
            {
                [RedisScript("return redis.call('GET', KEYS[1]) .. type")]
                public static partial ValueTask<RedisValue> Get(this IDatabase db, RedisKey key, string type);
            }
            """);

        Assert.Contains(result.Diagnostics, d => d.Id == "SER352" && d.GetMessage().Contains("'type'"));
    }

    [Fact]
    public void AHandlerCanBeSupplied()
    {
        var (result, output) = Run(Usings + """
            using StackExchange.Redis.Protocol;
            using RESPite.Messages;
            public sealed class Doubled : IRespHandler<long>
            {
                public long Parse(ref RespReader reader) => 2 * reader.ReadInt64();
            }

            public static partial class S
            {
                [RedisScript("return tonumber(redis.call('GET', key))", Handler = typeof(Doubled))]
                public static partial ValueTask<long> Get(this IDatabase db, RedisKey key);
            }
            """);

        Assert.Empty(result.Diagnostics);
        Assert.Contains("new global::Doubled()", Assert.Single(result.GeneratedTrees).ToString());
        Compiles(output);
    }

    [Fact]
    public void BeforeCSharp12_ItSaysWhy()
    {
        var (result, _) = Run(Usings + """
            public static partial class S
            {
                [RedisScript("return redis.call('GET', key)")]
                public static partial ValueTask<RedisValue> Get(this IDatabase db, RedisKey key);
            }
            """, LanguageVersion.CSharp11);

        Assert.Equal("SER350", Assert.Single(result.Diagnostics).Id);
    }
}
