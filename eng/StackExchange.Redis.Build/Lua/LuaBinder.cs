using System.Text;

namespace StackExchange.Redis.Build.Lua;

public enum LuaParameterKind
{
    Key,        // RedisKey, or [RedisKey]: KEYS[i]
    Value,      // string, RedisValue, byte[]: ARGV[j]
    Number,     // integer types, double, float: tonumber(ARGV[j])
    Boolean,    // bool: ARGV[j] == '1'
    KeyList,    // a list of keys: KEYS[i..]
    ValueList,  // a list of values: ARGV[j..]
}

public readonly record struct LuaParameter(string Name, LuaParameterKind Kind)
{
    public bool IsKey => Kind is LuaParameterKind.Key or LuaParameterKind.KeyList;
    public bool IsList => Kind is LuaParameterKind.KeyList or LuaParameterKind.ValueList;
}

public enum LuaDiagnosticKind
{
    SyntaxError,            // error: the lexer or resolver can't place the body
    AtSyntax,               // error: "@name", the old syntax
    ParameterNeverRead,     // error
    ParameterRedeclared,    // error
    ParameterNamedAfterGlobal, // error
    ListNotLastOfKind,      // error
    UnknownFreeName,        // warning: almost always a typo
    AssignsGlobal,          // warning: Redis refuses to create globals at run time
    MixesKeysOrArgv,        // warning: reads KEYS/ARGV directly as well as having bound parameters
}

public readonly record struct LuaDiagnostic(LuaDiagnosticKind Kind, string Message, int Line)
{
    public bool IsError => Kind < LuaDiagnosticKind.UnknownFreeName;
    public override string ToString() => $"{(IsError ? "error" : "warning")} {Kind} (line {Line}): {Message}";
}

public sealed class LuaBindResult(string? body, List<LuaDiagnostic> diagnostics)
{
    /// <summary>The rewritten body, with bindings; null when there is an error.</summary>
    public string? Body { get; } = body;
    public List<LuaDiagnostic> Diagnostics { get; } = diagnostics;
}

/// <summary>
/// Binds method parameters to a script body's free names, by adding <c>local</c> bindings on its first line.
/// </summary>
public static class LuaBinder
{
    /// <summary>The globals a Redis script sees (identical on Redis 7.4 and 8.12), plus Valkey's and older servers' extras.</summary>
    public static readonly HashSet<string> KnownGlobals =
    [
        "ARGV", "KEYS", "_G", "_VERSION", "assert", "bit", "cjson", "cmsgpack", "collectgarbage", "coroutine", "error",
        "gcinfo", "getmetatable", "ipairs", "load", "loadstring", "math", "next", "os", "pairs", "pcall", "rawequal",
        "rawget", "rawset", "redis", "select", "setmetatable", "string", "struct", "table", "tonumber", "tostring",
        "type", "unpack", "xpcall",
        "print", "dofile", "loadfile", "module", "require", "package", "debug", // older servers, or stripped since
    ];

    public static LuaBindResult Bind(string body, IReadOnlyList<LuaParameter> parameters)
    {
        var diagnostics = new List<LuaDiagnostic>();

        // the list rule: at most one list per kind, last of its kind
        bool seenKeyList = false, seenValueList = false;
        foreach (var p in parameters)
        {
            if (p.IsKey ? seenKeyList : seenValueList)
            {
                diagnostics.Add(new(LuaDiagnosticKind.ListNotLastOfKind,
                    $"'{p.Name}' follows a list of {(p.IsKey ? "keys" : "values")}: a list must be the last parameter of its kind", 0));
            }
            if (p.Kind == LuaParameterKind.KeyList) seenKeyList = true;
            if (p.Kind == LuaParameterKind.ValueList) seenValueList = true;
            if (KnownGlobals.Contains(p.Name))
            {
                diagnostics.Add(new(LuaDiagnosticKind.ParameterNamedAfterGlobal,
                    $"parameter '{p.Name}' has the name of a Lua or Redis global", 0));
            }
        }

        if (FindAtNames(body, diagnostics)) return new(null, diagnostics);

        LuaScopeResult scope;
        try
        {
            scope = LuaScopeResolver.Resolve(body);
        }
        catch (LuaSyntaxException ex)
        {
            diagnostics.Add(new(LuaDiagnosticKind.SyntaxError, ex.Message, ex.Line));
            return new(null, diagnostics);
        }

        var byName = new Dictionary<string, LuaParameter>();
        foreach (var p in parameters) byName[p.Name] = p;

        var read = new HashSet<string>();
        bool readsKeysOrArgv = false;
        var reportedUnknown = new HashSet<string>();
        foreach (var free in scope.FreeNames)
        {
            if (byName.ContainsKey(free.Name))
            {
                if (free.Access == LuaAccess.Read) read.Add(free.Name);
                continue;
            }
            if (free.Name is "KEYS" or "ARGV") readsKeysOrArgv = true;
            if (free.Access == LuaAccess.Write)
            {
                diagnostics.Add(new(LuaDiagnosticKind.AssignsGlobal,
                    $"'{free.Name}' is assigned without 'local': Redis refuses to create a global", free.Line));
            }
            else if (!KnownGlobals.Contains(free.Name) && reportedUnknown.Add(free.Name))
            {
                diagnostics.Add(new(LuaDiagnosticKind.UnknownFreeName,
                    $"'{free.Name}' is neither a parameter nor a known global", free.Line));
            }
        }
        foreach (var d in scope.Declarations)
        {
            if (byName.ContainsKey(d.Name))
            {
                diagnostics.Add(new(LuaDiagnosticKind.ParameterRedeclared,
                    $"parameter '{d.Name}' is redeclared ({d.Kind})", d.Line));
            }
        }
        foreach (var p in parameters)
        {
            if (!read.Contains(p.Name))
            {
                diagnostics.Add(new(LuaDiagnosticKind.ParameterNeverRead, $"parameter '{p.Name}' is never read", 0));
            }
        }
        if (readsKeysOrArgv && parameters.Count != 0)
        {
            diagnostics.Add(new(LuaDiagnosticKind.MixesKeysOrArgv,
                "the body reads KEYS or ARGV directly as well as bound parameters", 0));
        }

        foreach (var d in diagnostics)
        {
            if (d.IsError) return new(null, diagnostics);
        }
        return new(Rewrite(body, parameters), diagnostics);
    }

    // "@name" outside strings and comments is the old syntax; the lexer would refuse '@' anyway, so look first
    private static bool FindAtNames(string body, List<LuaDiagnostic> diagnostics)
    {
        if (body.IndexOf('@') < 0) return false;
        try
        {
            // strip each '@' that is followed by a name, and see whether the lexer agrees it was code
            var probe = new StringBuilder(body);
            var lines = new List<(int Offset, int Line)>();
            int line = 1;
            for (int i = 0; i < body.Length; i++)
            {
                if (body[i] == '\n') line++;
                if (body[i] == '@' && i + 1 < body.Length && (char.IsLetter(body[i + 1]) || body[i + 1] == '_'))
                {
                    probe[i] = ' ';
                    lines.Add((i, line));
                }
            }
            var tokens = LuaLexer.Tokenize(probe.ToString());
            bool any = false;
            foreach (var (offset, atLine) in lines)
            {
                // the '@' was code if a name token starts right after it
                foreach (var t in tokens)
                {
                    if (t.Start == offset + 1 && t.Kind == LuaTokenKind.Name)
                    {
                        diagnostics.Add(new(LuaDiagnosticKind.AtSyntax, $"'@{t.Text}': write '{t.Text}' (plain Lua binds by name)", atLine));
                        any = true;
                        break;
                    }
                }
            }
            return any;
        }
        catch (LuaSyntaxException)
        {
            return false; // let the resolver report it
        }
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
