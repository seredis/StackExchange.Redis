﻿using System.Text;

namespace StackExchange.Redis.Build.Lua;

internal enum LuaParameterKind
{
    Key,        // RedisKey: KEYS[i]
    Value,      // string, RedisValue, byte[]: ARGV[j]
    Number,     // integer types, double, float: tonumber(ARGV[j])
    Boolean,    // bool: ARGV[j] == '1'
    KeyList,    // a list of keys: KEYS[i..]
    ValueList,  // a list of values: ARGV[j..]
}

internal readonly record struct LuaParameter(string Name, LuaParameterKind Kind)
{
    public bool IsKey => Kind is LuaParameterKind.Key or LuaParameterKind.KeyList;
    public bool IsList => Kind is LuaParameterKind.KeyList or LuaParameterKind.ValueList;
}

internal enum LuaDiagnosticKind
{
    // errors
    SyntaxError,                // the lexer or parser refuses the body: SER312
    AtSyntax,                   // "@name", LuaScript.Prepare's syntax: SER355
    ParameterRedeclared,        // SER354
    ParameterNamedAfterGlobal,  // SER352
    ListNotLastOfKind,          // SER352

    // warnings
    UnknownFreeName,            // almost always a typo: SER313
    ParameterNeverRead,         // SER353: usually a misspelling, but a key passed only to route the call is legitimate
    AssignsGlobal,              // Redis refuses to create globals at run time: SER314
    MixesKeysOrArgv,            // reads KEYS/ARGV directly as well as having bound parameters: SER356
}

/// <summary>A problem with a script. <see cref="Line"/> is the script's own line, from 1; 0 when it isn't about a line.</summary>
internal readonly record struct LuaDiagnostic(LuaDiagnosticKind Kind, string Name, int Line, string Message)
{
    public bool IsError => Kind < LuaDiagnosticKind.UnknownFreeName;
    public override string ToString() => $"{(IsError ? "error" : "warning")} {Kind} (line {Line}): {Message}";
}

internal sealed class LuaBindResult(string? body, List<LuaDiagnostic> diagnostics)
{
    /// <summary>The rewritten body, with bindings; null when there is an error.</summary>
    public string? Body { get; } = body;

    public List<LuaDiagnostic> Diagnostics { get; } = diagnostics;
}

/// <summary>
/// Checks a script's names against what the server provides, and binds method parameters to a script's free names by
/// adding <c>local</c> bindings on its first line.
/// </summary>
internal static class LuaBinder
{
    /// <summary>
    /// The globals a script sees: <c>_G</c> on Redis 7.4 and 8.12, plus <c>server</c>, Valkey's alias for <c>redis</c>
    /// (Valkey 8 and later). Names some older servers exposed (<c>print</c>, <c>require</c>, ...) are left out: they
    /// fail at run time on every current server.
    /// </summary>
    public static readonly HashSet<string> KnownGlobals =
    [
        "ARGV", "KEYS", "_G", "_VERSION", "assert", "bit", "cjson", "cmsgpack", "collectgarbage", "coroutine", "error",
        "gcinfo", "getmetatable", "ipairs", "load", "loadstring", "math", "next", "os", "pairs", "pcall", "rawequal",
        "rawget", "rawset", "redis", "select", "setmetatable", "string", "struct", "table", "tonumber", "tostring",
        "type", "unpack", "xpcall",
        "server",
    ];

    /// <summary>
    /// Check a script that isn't bound: one passed as text to <c>ScriptEvaluate</c> and friends. Reports syntax errors,
    /// names that aren't defined anywhere, and assignments that would create a global.
    /// </summary>
    /// <param name="script">The script.</param>
    /// <param name="atParameters">
    /// <c>LuaScript.Prepare</c>'s syntax: <c>@name</c> in code is a parameter the library substitutes, so those names
    /// are treated as defined.
    /// </param>
    public static List<LuaDiagnostic> Check(string script, bool atParameters)
    {
        var diagnostics = new List<LuaDiagnostic>();
        var defined = new HashSet<string>();
        if (atParameters)
        {
            var at = FindAtNames(script);
            if (at.Count != 0)
            {
                var blanked = new StringBuilder(script);
                foreach (var (offset, name, _) in at)
                {
                    blanked[offset] = ' ';
                    defined.Add(name);
                }

                script = blanked.ToString();
            }
        }

        if (!TryResolve(script, diagnostics, out var scope)) return diagnostics;
        ReportFreeNames(scope, defined, diagnostics, out _);
        return diagnostics;
    }

    public static LuaBindResult Bind(string body, IReadOnlyList<LuaParameter> parameters)
    {
        var diagnostics = new List<LuaDiagnostic>();

        // the list rule: at most one list per kind, last of its kind
        bool seenKeyList = false, seenValueList = false;
        foreach (var p in parameters)
        {
            if (p.IsKey ? seenKeyList : seenValueList)
            {
                diagnostics.Add(new(LuaDiagnosticKind.ListNotLastOfKind, p.Name, 0,
                    $"'{p.Name}' follows a list of {(p.IsKey ? "keys" : "values")}, and a list must be the last parameter of its kind"));
            }

            if (p.Kind == LuaParameterKind.KeyList) seenKeyList = true;
            if (p.Kind == LuaParameterKind.ValueList) seenValueList = true;
            if (KnownGlobals.Contains(p.Name))
            {
                diagnostics.Add(new(LuaDiagnosticKind.ParameterNamedAfterGlobal, p.Name, 0,
                    $"parameter '{p.Name}' has the name of a Lua or Redis global, which the script could then not reach"));
            }
        }

        var at = FindAtNames(body);
        if (at.Count != 0)
        {
            foreach (var (_, name, line) in at)
            {
                diagnostics.Add(new(LuaDiagnosticKind.AtSyntax, name, line, $"'@{name}'"));
            }

            return new(null, diagnostics);
        }

        if (!TryResolve(body, diagnostics, out var scope)) return new(null, diagnostics);

        var byName = new HashSet<string>();
        foreach (var p in parameters) byName.Add(p.Name);

        ReportFreeNames(scope, byName, diagnostics, out var read);
        foreach (var d in scope.Declarations)
        {
            if (byName.Contains(d.Name))
            {
                diagnostics.Add(new(LuaDiagnosticKind.ParameterRedeclared, d.Name, d.Line, $"parameter '{d.Name}' is redeclared ({d.Kind})"));
            }
        }

        foreach (var p in parameters)
        {
            if (!read.Contains(p.Name))
            {
                diagnostics.Add(new(LuaDiagnosticKind.ParameterNeverRead, p.Name, 0, $"parameter '{p.Name}' is never read"));
            }
        }

        if (parameters.Count != 0)
        {
            string? direct = null;
            foreach (var free in scope.FreeNames)
            {
                if (free.Name is "KEYS" or "ARGV")
                {
                    direct = direct is null || direct == free.Name ? free.Name : "KEYS and ARGV";
                }
            }

            if (direct is not null)
            {
                diagnostics.Add(new(LuaDiagnosticKind.MixesKeysOrArgv, direct, 0, $"the body reads {direct} directly as well as bound parameters"));
            }
        }

        foreach (var d in diagnostics)
        {
            if (d.IsError) return new(null, diagnostics);
        }

        return new(Rewrite(body, parameters), diagnostics);
    }

    private static bool TryResolve(string script, List<LuaDiagnostic> diagnostics, out LuaScopeResult scope)
    {
        try
        {
            scope = LuaScopeResolver.Resolve(script);
            return true;
        }
        catch (LuaSyntaxException ex)
        {
            diagnostics.Add(new(LuaDiagnosticKind.SyntaxError, "", ex.Line, ex.Message));
            scope = null!;
            return false;
        }
    }

    // free names that aren't parameters: unknown reads, and writes (which would create a global); one report per name
    private static void ReportFreeNames(LuaScopeResult scope, HashSet<string> parameters, List<LuaDiagnostic> diagnostics, out HashSet<string> parametersRead)
    {
        parametersRead = [];
        var reported = new HashSet<string>();

        // a name the script assigns is reported as that (SER314), and not again for being read
        var written = new HashSet<string>();
        foreach (var free in scope.FreeNames)
        {
            if (free.Access == LuaAccess.Write) written.Add(free.Name);
        }

        foreach (var free in scope.FreeNames)
        {
            if (parameters.Contains(free.Name))
            {
                if (free.Access == LuaAccess.Read) parametersRead.Add(free.Name);
                continue;
            }

            if (free.Access == LuaAccess.Write)
            {
                if (reported.Add("=" + free.Name))
                {
                    diagnostics.Add(new(LuaDiagnosticKind.AssignsGlobal, free.Name, free.Line, $"'{free.Name}' is assigned without 'local'"));
                }
            }
            else if (!KnownGlobals.Contains(free.Name) && !written.Contains(free.Name) && reported.Add(free.Name))
            {
                diagnostics.Add(new(LuaDiagnosticKind.UnknownFreeName, free.Name, free.Line, $"'{free.Name}' is neither a parameter nor a known global"));
            }
        }
    }

    // "@name" in code, not in a string or comment: blank each candidate '@' and see whether the lexer puts a name there
    private static List<(int Offset, string Name, int Line)> FindAtNames(string body)
    {
        var found = new List<(int, string, int)>();
        if (body.IndexOf('@') < 0) return found;

        var probe = new StringBuilder(body);
        var candidates = new List<(int Offset, int Line)>();
        int line = 1;
        for (int i = 0; i < body.Length; i++)
        {
            if (body[i] == '\n') line++;
            if (body[i] == '@' && i + 1 < body.Length && (char.IsLetter(body[i + 1]) || body[i + 1] == '_'))
            {
                probe[i] = ' ';
                candidates.Add((i, line));
            }
        }

        var tokens = LuaLexer.Tokenize(probe.ToString());
        var starts = new Dictionary<int, string>();
        foreach (var t in tokens)
        {
            if (t.Kind == LuaTokenKind.Name) starts[t.Start] = t.Text;
        }

        foreach (var (offset, atLine) in candidates)
        {
            if (starts.TryGetValue(offset + 1, out var name)) found.Add((offset, name, atLine));
        }

        return found;
    }

    private static string Rewrite(string body, IReadOnlyList<LuaParameter> parameters)
    {
        var sb = new StringBuilder();
        int key = 0, arg = 0;
        foreach (var p in parameters)
        {
            // each binding ends with ';', so a body whose first statement starts with '(' can't be read as a call
            // on the binding's last expression (Lua 5.1 only reports that ambiguity across a line break)
            switch (p.Kind)
            {
                case LuaParameterKind.Key:
                    sb.Append("local ").Append(p.Name).Append("=KEYS[").Append(++key).Append("]; ");
                    break;
                case LuaParameterKind.Value:
                    sb.Append("local ").Append(p.Name).Append("=ARGV[").Append(++arg).Append("]; ");
                    break;
                case LuaParameterKind.Number:
                    sb.Append("local ").Append(p.Name).Append("=tonumber(ARGV[").Append(++arg).Append("]); ");
                    break;
                case LuaParameterKind.Boolean:
                    sb.Append("local ").Append(p.Name).Append("=ARGV[").Append(++arg).Append("]=='1'; ");
                    break;
                case LuaParameterKind.KeyList:
                    sb.Append("local ").Append(p.Name).Append("={} for __i=").Append(key + 1).Append(",#KEYS do ")
                      .Append(p.Name).Append("[#").Append(p.Name).Append("+1]=KEYS[__i] end; ");
                    break;
                case LuaParameterKind.ValueList:
                    sb.Append("local ").Append(p.Name).Append("={} for __i=").Append(arg + 1).Append(",#ARGV do ")
                      .Append(p.Name).Append("[#").Append(p.Name).Append("+1]=ARGV[__i] end; ");
                    break;
            }
        }

        string bindings = sb.ToString();

        // a "#!lua" shebang must stay on line 1, so the bindings start line 2 instead
        if (body.StartsWith("#!", StringComparison.Ordinal))
        {
            int nl = body.IndexOf('\n');
            return nl < 0 ? body + "\n" + bindings : body.Substring(0, nl + 1) + bindings + body.Substring(nl + 1);
        }

        return bindings + body;
    }
}
