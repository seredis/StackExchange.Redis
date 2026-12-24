namespace StackExchange.Redis.Build.Lua;

public enum LuaTokenKind
{
    Eof,
    Name,
    Keyword,
    String,
    Number,
    Symbol, // operators and punctuation, including "..." and ".."
}

public readonly struct LuaToken(LuaTokenKind kind, string text, int start, int line)
{
    public LuaTokenKind Kind { get; } = kind;
    public string Text { get; } = text;
    public int Start { get; } = start; // offset into the source
    public int Line { get; } = line; // 1-based

    public bool Is(LuaTokenKind kind, string text) => Kind == kind && Text == text;
    public bool IsSymbol(string text) => Kind == LuaTokenKind.Symbol && Text == text;
    public bool IsKeyword(string text) => Kind == LuaTokenKind.Keyword && Text == text;
    public override string ToString() => $"{Kind} '{Text}' @{Line}";
}

public sealed class LuaSyntaxException(string message, int line) : Exception(message)
{
    public int Line { get; } = line;
}

/// <summary>
/// A Lua 5.1 lexer: enough to tell code from strings and comments, and names from keywords. String and number
/// tokens keep their source text, not their value; nothing here needs the value.
/// </summary>
public static class LuaLexer
{
    private static readonly HashSet<string> Keywords =
    [
        "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "if", "in",
        "local", "nil", "not", "or", "repeat", "return", "then", "true", "until", "while",
    ];

    public static List<LuaToken> Tokenize(string source)
    {
        var tokens = new List<LuaToken>();
        int i = 0, line = 1, n = source.Length;

        // a leading "#" line is skipped by luaL_loadfile, but not by the EVAL path; Redis's own "#!lua" shebang is
        // stripped by the server before compiling, so treat a first line starting "#!" as a comment
        if (n >= 2 && source[0] == '#' && source[1] == '!')
        {
            while (i < n && source[i] != '\n') i++;
        }

        while (true)
        {
            // whitespace and comments
            while (i < n)
            {
                char c = source[i];
                if (c == '\n') { line++; i++; }
                else if (c is ' ' or '\t' or '\r' or '\f' or '\v') i++;
                else if (c == '-' && i + 1 < n && source[i + 1] == '-')
                {
                    int startLine = line;
                    i += 2;
                    int level = LongBracketLevel(source, i);
                    if (level >= 0)
                    {
                        i = SkipLongBracket(source, i, level, ref line, startLine, "comment");
                    }
                    else
                    {
                        while (i < n && source[i] != '\n') i++;
                    }
                }
                else break;
            }
            if (i >= n)
            {
                tokens.Add(new LuaToken(LuaTokenKind.Eof, "", n, line));
                return tokens;
            }

            int start = i, tokLine = line;
            char ch = source[i];
            if (IsNameStart(ch))
            {
                while (i < n && IsNamePart(source[i])) i++;
                string text = source.Substring(start, i - start);
                tokens.Add(new LuaToken(Keywords.Contains(text) ? LuaTokenKind.Keyword : LuaTokenKind.Name, text, start, tokLine));
            }
            else if (IsDigit(ch) || (ch == '.' && i + 1 < n && IsDigit(source[i + 1])))
            {
                // Lua 5.1 read_numeral: digits and '.', then an exponent with optional sign, then any trailing
                // alphanumerics/underscores (which is how hex like 0xFF is consumed); validity is the server's problem
                while (i < n && (IsDigit(source[i]) || source[i] == '.')) i++;
                if (i < n && (source[i] is 'e' or 'E'))
                {
                    i++;
                    if (i < n && (source[i] is '+' or '-')) i++;
                }
                while (i < n && IsNamePart(source[i])) i++;
                tokens.Add(new LuaToken(LuaTokenKind.Number, source.Substring(start, i - start), start, tokLine));
            }
            else if (ch is '"' or '\'')
            {
                i++;
                while (true)
                {
                    if (i >= n) throw new LuaSyntaxException("unfinished string", tokLine);
                    char c = source[i];
                    if (c == ch) { i++; break; }
                    if (c == '\n') throw new LuaSyntaxException("unfinished string", tokLine);
                    if (c == '\\')
                    {
                        i++;
                        if (i >= n) throw new LuaSyntaxException("unfinished string", tokLine);
                        if (source[i] == '\n') line++; // an escaped newline continues the string
                        i++;
                        continue;
                    }
                    i++;
                }
                tokens.Add(new LuaToken(LuaTokenKind.String, source.Substring(start, i - start), start, tokLine));
            }
            else if (ch == '[' && LongBracketLevel(source, i) is int level and >= 0)
            {
                i = SkipLongBracket(source, i, level, ref line, tokLine, "string");
                tokens.Add(new LuaToken(LuaTokenKind.String, source.Substring(start, i - start), start, tokLine));
            }
            else
            {
                string sym = ReadSymbol(source, i);
                if (sym.Length == 0) throw new LuaSyntaxException($"unexpected symbol '{ch}'", tokLine);
                i += sym.Length;
                tokens.Add(new LuaToken(LuaTokenKind.Symbol, sym, start, tokLine));
            }
        }
    }

    private static string ReadSymbol(string s, int i)
    {
        char c = s[i];
        char next = i + 1 < s.Length ? s[i + 1] : '\0';
        switch (c)
        {
            case '.':
                if (next == '.') return i + 2 < s.Length && s[i + 2] == '.' ? "..." : "..";
                return ".";
            case '=': return next == '=' ? "==" : "=";
            case '<': return next == '=' ? "<=" : "<";
            case '>': return next == '=' ? ">=" : ">";
            case '~': return next == '=' ? "~=" : ""; // a lone '~' is not a 5.1 token
            case '+': case '-': case '*': case '/': case '%': case '^': case '#':
            case '(': case ')': case '{': case '}': case '[': case ']':
            case ';': case ':': case ',':
                return c.ToString();
            default: return "";
        }
    }

    // at s[i]: '[' followed by zero or more '=' and another '[' gives the level; anything else gives -1
    private static int LongBracketLevel(string s, int i)
    {
        if (i >= s.Length || s[i] != '[') return -1;
        int j = i + 1;
        while (j < s.Length && s[j] == '=') j++;
        return j < s.Length && s[j] == '[' ? j - i - 1 : -1;
    }

    private static int SkipLongBracket(string s, int i, int level, ref int line, int startLine, string what)
    {
        i += level + 2; // past "[==["
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '\n') { line++; i++; continue; }
            if (c == ']')
            {
                int j = i + 1, eq = 0;
                while (j < s.Length && s[j] == '=') { j++; eq++; }
                if (eq == level && j < s.Length && s[j] == ']') return j + 1;
            }
            i++;
        }
        throw new LuaSyntaxException($"unfinished long {what}", startLine);
    }

    private static bool IsNameStart(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_';
    private static bool IsNamePart(char c) => IsNameStart(c) || IsDigit(c);
    private static bool IsDigit(char c) => c >= '0' && c <= '9';
}
