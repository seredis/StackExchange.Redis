using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Xunit;

namespace StackExchange.Redis.Build.Tests;

/// <summary>
/// Lua scripts passed as constants to the existing script API: syntax errors (SER312), names nothing defines
/// (SER313), and assignments that would create a global (SER314).
/// </summary>
/// <remarks>
/// The parser itself is pinned against <c>luac5.1</c> by <see cref="LuaFreeNames"/>; these pin which calls are
/// checked, where the diagnostic lands, and that <c>LuaScript.Prepare</c>'s <c>@name</c> is understood.
/// </remarks>
public class SER312 : Verifier<LuaScriptAnalyzer>
{
    [Fact]
    public Task ASyntaxErrorInScriptEvaluate_IsAWarning() => VerifyAsync(
        """
        using StackExchange.Redis;
        class C
        {
            public void M(IDatabase db) => db.ScriptEvaluate({|#0:"return redis.call('get', KEYS[1]"|});
        }
        """,
        Diagnostic("SER312", DiagnosticSeverity.Warning).WithLocation(0).WithArguments(1, "')' expected near '<eof>'"));

    [Fact]
    public Task AValidScript_IsNotFlagged() => VerifyAsync(
        """
        using StackExchange.Redis;
        using System.Threading.Tasks;
        class C
        {
            public Task M(IDatabase db) => db.ScriptEvaluateAsync("local v = redis.call('get', KEYS[1]) return tonumber(v) or 0", new RedisKey[] { "k" });
        }
        """);

    [Fact]
    public Task AScriptThatIsNotConstant_IsNotChecked() => VerifyAsync(
        """
        using StackExchange.Redis;
        class C
        {
            public void M(IDatabase db, string body) => db.ScriptEvaluate("return " + body);
        }
        """);

    [Fact]
    public Task ATypo_IsASuggestion() => VerifyAsync(
        """
        using StackExchange.Redis;
        class C
        {
            public void M(IDatabase db) => db.ScriptEvaluate({|#0:"return reids.call('get', KEYS[1])"|});
        }
        """,
        Diagnostic("SER313", DiagnosticSeverity.Info).WithLocation(0).WithArguments("reids", 1));

    [Fact]
    public Task AnAssignmentWithoutLocal_IsASuggestion() => VerifyAsync(
        """
        using StackExchange.Redis;
        class C
        {
            public void M(IDatabase db) => db.ScriptEvaluate({|#0:"total = 0 return total"|});
        }
        """,
        Diagnostic("SER314", DiagnosticSeverity.Info).WithLocation(0).WithArguments("total", 1));

    [Fact]
    public Task TheErrorLandsOnItsLine_InARawString() => VerifyAsync(
        """"
        using StackExchange.Redis;
        class C
        {
            public void M(IDatabase db) => db.ScriptEvaluate("""
                local v = redis.call('get', KEYS[1])
        {|#0:        if v then return v|}
                """);
        }
        """",
        Diagnostic("SER312", DiagnosticSeverity.Warning).WithLocation(0).WithArguments(2, "'end' expected near '<eof>'"));

    [Fact]
    public Task PrepareUnderstandsAtNames() => VerifyAsync(
        """
        using StackExchange.Redis;
        class C
        {
            public LuaScript M() => LuaScript.Prepare("redis.call('set', @key, @value) return @value");
        }
        """);

    [Fact]
    public Task PrepareStillReportsSyntax() => VerifyAsync(
        """
        using StackExchange.Redis;
        class C
        {
            public LuaScript M() => LuaScript.Prepare({|#0:"redis.call('set', @key, @value"|});
        }
        """,
        Diagnostic("SER312", DiagnosticSeverity.Warning).WithLocation(0).WithArguments(1, "')' expected near '<eof>'"));

    [Fact]
    public Task AtNamesOutsidePrepare_AreSyntaxErrors() => VerifyAsync(
        """
        using StackExchange.Redis;
        class C
        {
            public void M(IDatabase db) => db.ScriptEvaluate({|#0:"return @value"|});
        }
        """,
        Diagnostic("SER312", DiagnosticSeverity.Warning).WithLocation(0).WithArguments(1, "unexpected symbol '@'"));

    [Fact]
    public Task ScriptLoadIsChecked() => VerifyAsync(
        """
        using StackExchange.Redis;
        class C
        {
            public byte[] M(IServer server) => server.ScriptLoad({|#0:"return 1 +"|});
        }
        """,
        Diagnostic("SER312", DiagnosticSeverity.Warning).WithLocation(0).WithArguments(1, "unexpected symbol near '<eof>'"));

    [Fact]
    public Task TheCommandGroupIsChecked() => VerifyAsync(
        """
        using StackExchange.Redis;
        using System.Threading.Tasks;
        class C
        {
            public async Task M(IDatabase db) => await db.Scripts.EvaluateReadOnlyAsync({|#0:"return redis.call('get', KEYS[1]"|}, default, default);
        }
        """,
        Diagnostic("SER312", DiagnosticSeverity.Warning).WithLocation(0).WithArguments(1, "')' expected near '<eof>'"));

    [Fact]
    public Task WithoutTheLibrary_NothingHappens() => VerifyWithoutLibraryAsync(
        """
        class C
        {
            public static void ScriptEvaluate(string script) { }
            public void M() => ScriptEvaluate("not lua at all {{{");
        }
        """);
}
