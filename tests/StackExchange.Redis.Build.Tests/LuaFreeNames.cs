using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using StackExchange.Redis.Build.Lua;
using Xunit;

namespace StackExchange.Redis.Build.Tests;

/// <summary>
/// The free-name resolver against Lua 5.1 itself: each <c>LuaCorpus/*.lua</c> has a <c>.globals</c> file written by
/// <c>eng/lua-oracle.cs</c> from <c>luac5.1 -l</c>. Set <c>LUA_CORPUS_DIR</c> to grade another directory the same way.
/// </summary>
public class LuaFreeNames
{
    // copied to the output folder: [CallerFilePath] is path-mapped in deterministic (Release) builds
    private static string CorpusDir() => Path.Combine(AppContext.BaseDirectory, "LuaCorpus");

    // each file as checked out, and again with every line break as "\r\n": C# source, and so a raw string, may be either
    public static TheoryData<string, bool> CorpusFiles()
    {
        var data = new TheoryData<string, bool>();
        foreach (var dir in new[] { CorpusDir(), Environment.GetEnvironmentVariable("LUA_CORPUS_DIR") })
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
            foreach (var f in Directory.GetFiles(dir, "*.lua").OrderBy(x => x, StringComparer.Ordinal))
            {
                data.Add(f, false);
                data.Add(f, true);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(CorpusFiles))]
    public void MatchesLuac(string file, bool crlf)
    {
        var expected = File.ReadAllLines(file + ".globals").Where(l => l.Length != 0).ToList();
        var source = File.ReadAllText(file).Replace("\r\n", "\n");
        if (crlf) source = source.Replace("\n", "\r\n");
        var name = Path.GetFileName(file);
        // luac loads files with luaL_loadfile, which skips any first line starting '#'; EVAL only accepts a "#!" line
        Assert.SkipWhen(source.StartsWith("#", StringComparison.Ordinal) && !source.StartsWith("#!", StringComparison.Ordinal), "luac skips a first '#' line; EVAL doesn't");
        LuaScopeResult result;
        try
        {
            result = LuaScopeResolver.Resolve(source);
        }
        catch (LuaSyntaxException ex)
        {
            if (!(expected.Count == 1 && expected[0].StartsWith("error:", StringComparison.Ordinal)))
            {
                Assert.Fail($"{name}: rejected (line {ex.Line}: {ex.Message}), but luac accepts it");
            }
            // luac: "error: <line>: <message>"; the line a syntax error is reported on should agree too
            var text = expected[0].Substring("error:".Length).Trim();
            var line = text.Substring(0, text.IndexOf(':'));
            // deliberate: an unfinished long string or comment is reported where it starts, not at the end of the file
            if (line != ex.Line.ToString(System.Globalization.CultureInfo.InvariantCulture) && !text.Contains("unfinished long"))
            {
                Assert.Fail($"{name}: rejected on line {ex.Line} ({ex.Message}), luac on line {text}");
            }
            return;
        }
        if (expected.Count == 1 && expected[0].StartsWith("error:", StringComparison.Ordinal))
        {
            Assert.Fail($"{name}: accepted, but luac rejects it: {expected[0]}");
        }

        var actual = result.FreeNames
            .Select(f => $"{f.Line} {(f.Access == LuaAccess.Read ? "GET" : "SET")} {f.Name}")
            .Distinct().ToList();

        // names and access first; then lines, which is stricter (luac's line is where the instruction is emitted)
        static List<string> NoLine(IEnumerable<string> lines) => lines.Select(l => l.Substring(l.IndexOf(' ') + 1)).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (!NoLine(expected).SequenceEqual(NoLine(actual)))
        {
            Assert.Fail($"{name}: free names differ; luac only: [{string.Join(", ", NoLine(expected).Except(NoLine(actual)))}], ours only: [{string.Join(", ", NoLine(actual).Except(NoLine(expected)))}]");
        }
        // lines of reads only: luac puts a store on the line of the assignment's last expression, and the target's own
        // line is the one a diagnostic wants
        static List<string> Reads(IEnumerable<string> lines) => lines.Where(l => l.Contains(" GET ")).OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (!Reads(expected).SequenceEqual(Reads(actual)))
        {
            Assert.Fail($"{name}: lines differ; luac only: [{string.Join(", ", Reads(expected).Except(actual))}], ours only: [{string.Join(", ", Reads(actual).Except(expected))}]");
        }
    }

    private static LuaBindResult Bind(string body, params (string Name, LuaParameterKind Kind)[] parameters)
        => LuaBinder.Bind(body, parameters.Select(p => new LuaParameter(p.Name, p.Kind)).ToList());

    [Fact]
    public void DesignExampleBindsOnTheFirstLine()
    {
        const string body = """
            local i = count
            local res
            math.randomseed(seed)
            while (i > 0) do
                res = redis.call('LPUSH', key, math.random())
                i = i-1
            end
            return res
            """;
        var result = Bind(body, ("key", LuaParameterKind.Key), ("count", LuaParameterKind.Number), ("seed", LuaParameterKind.Number));
        Assert.Empty(result.Diagnostics);
        Assert.Equal(
            "local key=KEYS[1]; local count=tonumber(ARGV[1]); local seed=tonumber(ARGV[2]); local i = count",
            result.Body!.Split('\n')[0].TrimEnd('\r'));
        Assert.Equal(body.Split('\n').Length, result.Body.Split('\n').Length);
    }

    [Fact]
    public void ShebangStaysFirst()
    {
        var result = Bind("#!lua flags=no-writes\nreturn redis.call('GET', key)", ("key", LuaParameterKind.Key));
        Assert.Empty(result.Diagnostics);
        Assert.Equal("#!lua flags=no-writes\nlocal key=KEYS[1]; return redis.call('GET', key)", result.Body);
    }

    [Fact]
    public void Lists()
    {
        var result = Bind("return #keys + #vals + n", ("first", LuaParameterKind.Key), ("keys", LuaParameterKind.KeyList), ("n", LuaParameterKind.Number), ("vals", LuaParameterKind.ValueList));
        Assert.Contains(result.Diagnostics, d => d.Kind == LuaDiagnosticKind.ParameterNeverRead && d.Message.Contains("'first'"));

        result = Bind("return first, #keys + #vals + n", ("first", LuaParameterKind.Key), ("keys", LuaParameterKind.KeyList), ("n", LuaParameterKind.Number), ("vals", LuaParameterKind.ValueList));
        Assert.Empty(result.Diagnostics);
        Assert.Equal(
            "local first=KEYS[1]; local keys={} for __i=2,#KEYS do keys[#keys+1]=KEYS[__i] end; local n=tonumber(ARGV[1]); local vals={} for __i=2,#ARGV do vals[#vals+1]=ARGV[__i] end; return first, #keys + #vals + n",
            result.Body);

        result = Bind("return a, b", ("a", LuaParameterKind.KeyList), ("b", LuaParameterKind.Key));
        Assert.Contains(result.Diagnostics, d => d.Kind == LuaDiagnosticKind.ListNotLastOfKind);
    }

    [Theory]
    [InlineData("local seed = 1 return seed", nameof(LuaDiagnosticKind.ParameterRedeclared))]
    [InlineData("for seed = 1, 2 do end return seed", nameof(LuaDiagnosticKind.ParameterRedeclared))]
    [InlineData("local function f(seed) return seed end return f(seed)", nameof(LuaDiagnosticKind.ParameterRedeclared))]
    [InlineData("return 1", nameof(LuaDiagnosticKind.ParameterNeverRead))]
    [InlineData("seed = 1 return 1", nameof(LuaDiagnosticKind.ParameterNeverRead))] // written, never read
    [InlineData("return @seed", nameof(LuaDiagnosticKind.AtSyntax))]
    [InlineData("return seed + cuont", nameof(LuaDiagnosticKind.UnknownFreeName))]
    [InlineData("total = seed return total", nameof(LuaDiagnosticKind.AssignsGlobal))]
    [InlineData("return seed, ARGV[1]", nameof(LuaDiagnosticKind.MixesKeysOrArgv))]
    [InlineData("return seed ..", nameof(LuaDiagnosticKind.SyntaxError))]
    [InlineData("if seed then return 1", nameof(LuaDiagnosticKind.SyntaxError))]
    [InlineData("return 'seed", nameof(LuaDiagnosticKind.SyntaxError))]
    [InlineData("return seed --[[ unterminated", nameof(LuaDiagnosticKind.SyntaxError))]
    public void Diagnostics(string body, string expected)
    {
        var kind = (LuaDiagnosticKind)Enum.Parse(typeof(LuaDiagnosticKind), expected);
        var result = Bind(body, ("seed", LuaParameterKind.Number));
        Assert.Contains(result.Diagnostics, d => d.Kind == kind);
    }

    [Fact]
    public void AtInStringsAndCommentsIsNotTheOldSyntax()
    {
        var result = Bind("-- mail @someone\nreturn seed .. '@home'", ("seed", LuaParameterKind.Number));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void ParameterNamedAfterAGlobal()
    {
        var result = Bind("return redis", ("redis", LuaParameterKind.Value));
        Assert.Contains(result.Diagnostics, d => d.Kind == LuaDiagnosticKind.ParameterNamedAfterGlobal);
    }
}
