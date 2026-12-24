namespace StackExchange.Redis.Build.Lua;

internal enum LuaTokenKind
{
    Eof,
    Name,
    Keyword,
    String,
    Number,
    Symbol, // operators and punctuation, including "..." and ".."
    Error, // a lexical error; Text is the message, Line where to report it. Always the last token
}

internal readonly struct LuaToken(LuaTokenKind kind, string text, int start, int line, int endLine)
{
    public LuaTokenKind Kind { get; } = kind;
    public string Text { get; } = text;
    public int Start { get; } = start; // offset into the source
    public int Line { get; } = line; // 1-based
    public int EndLine { get; } = endLine; // where the token ends; differs for long strings and escaped newlines

    public bool Is(LuaTokenKind kind, string text) => Kind == kind && Text == text;
    public bool IsSymbol(string text) => Kind == LuaTokenKind.Symbol && Text == text;
    public bool IsKeyword(string text) => Kind == LuaTokenKind.Keyword && Text == text;
    public override string ToString() => $"{Kind} '{Text}' @{Line}";
}

internal sealed class LuaSyntaxException(string message, int line) : Exception(message)
{
    public int Line { get; } = line;
}

/// <summary>
/// A Lua 5.1 lexer: enough to tell code from strings and comments, and names from keywords. String and number
/// tokens keep their source text, not their value; nothing here needs the value.
/// </summary>
internal static class LuaLexer
{
    private static readonly HashSet<string> Keywords =
    [
        "and", "break", "do", "else", "elseif", "end", "false", "for", "function", "if", "in",
        "local", "nil", "not", "or", "repeat", "return", "then", "true", "until", "while",
    ];

    /// <summary>
    /// Tokenizes the whole source. A lexical error doesn't throw: it ends the list as an <see cref="LuaTokenKind.Error"/>
    /// token, so the parser reports it only when it gets there. Lua lexes on demand, so an earlier syntax error wins.
    /// </summary>
    public static List<LuaToken> Tokenize(string source)
    {
        var tokens = new List<LuaToken>();
        try
        {
            TokenizeInto(source, tokens);
        }
        catch (LuaSyntaxException ex)
        {
            int at = tokens.Count == 0 ? 0 : tokens[tokens.Count - 1].Start + tokens[tokens.Count - 1].Text.Length;
            tokens.Add(new LuaToken(LuaTokenKind.Error, ex.Message, at, ex.Line, ex.Line));
        }
        return tokens;
    }

    private static void TokenizeInto(string source, List<LuaToken> tokens)
    {
        int i = 0, line = 1, n = source.Length;

        // a leading "#" line is skipped by luaL_loadfile, but not by the EVAL path; Redis's own "#!lua" shebang is
        // stripped by the server before compiling, so treat a first line starting "#!" as a comment
        if (n >= 2 && source[0] == '#' && source[1] == '!')
        {
            while (i < n && !IsNewline(source[i])) i++;
        }

        while (true)
        {
            // whitespace and comments
            while (i < n)
            {
                char c = source[i];
                if (IsNewline(c)) { i = SkipNewline(source, i); line++; }
                else if (c is ' ' or '\t' or '\f' or '\v') i++;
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
                        while (i < n && !IsNewline(source[i])) i++;
                    }
                }
                else break;
            }
            if (i >= n)
            {
                tokens.Add(new LuaToken(LuaTokenKind.Eof, "", n, line, line));
                return;
            }

            int start = i, tokLine = line;
            char ch = source[i];
            if (IsNameStart(ch))
            {
                while (i < n && IsNamePart(source[i])) i++;
                string text = source.Substring(start, i - start);
                tokens.Add(new LuaToken(Keywords.Contains(text) ? LuaTokenKind.Keyword : LuaTokenKind.Name, text, start, tokLine, line));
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
                string numeral = source.Substring(start, i - start);
                if (!IsValidNumeral(numeral)) throw new LuaSyntaxException($"malformed number near '{numeral}'", tokLine);
                tokens.Add(new LuaToken(LuaTokenKind.Number, numeral, start, tokLine, line));
            }
            else if (ch is '"' or '\'')
            {
                i++;
                while (true)
                {
                    if (i >= n) throw new LuaSyntaxException("unfinished string", tokLine);
                    char c = source[i];
                    if (c == ch) { i++; break; }
                    if (IsNewline(c)) throw new LuaSyntaxException("unfinished string", tokLine);
                    if (c == '\\')
                    {
                        i++;
                        if (i >= n) throw new LuaSyntaxException("unfinished string", tokLine);
                        if (IsNewline(source[i]))
                        {
                            // an escaped newline (any of the four forms) continues the string
                            i = SkipNewline(source, i);
                            line++;
                            continue;
                        }
                        if (IsDigit(source[i]))
                        {
                            // \ddd: up to three decimal digits, at most 255
                            int value = 0, digits = 0;
                            while (digits < 3 && i < n && IsDigit(source[i])) { value = (value * 10) + (source[i] - '0'); i++; digits++; }
                            if (value > 255) throw new LuaSyntaxException("escape sequence too large", line);
                            continue;
                        }
                        i++;
                        continue;
                    }
                    i++;
                }
                tokens.Add(new LuaToken(LuaTokenKind.String, source.Substring(start, i - start), start, tokLine, line));
            }
            else if (ch == '[' && LongBracketLevel(source, i) is int level and >= 0)
            {
                i = SkipLongBracket(source, i, level, ref line, tokLine, "string");
                tokens.Add(new LuaToken(LuaTokenKind.String, source.Substring(start, i - start), start, tokLine, line));
            }
            else
            {
                string sym = ReadSymbol(source, i);
                if (sym.Length == 0) throw new LuaSyntaxException($"unexpected symbol '{ch}'", tokLine);
                i += sym.Length;
                tokens.Add(new LuaToken(LuaTokenKind.Symbol, sym, start, tokLine, line));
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
            if (IsNewline(c)) { i = SkipNewline(s, i); line++; continue; }
            if (level == 0 && c == '[' && i + 1 < s.Length && s[i + 1] == '[')
            {
                // LUA_COMPAT_LSTR == 1, the 5.1 default and Redis's: "[[" inside a level-0 long bracket is refused
                throw new LuaSyntaxException("nesting of [[...]] is deprecated", line);
            }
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

    private static readonly System.Text.RegularExpressions.Regex Decimal = new(
        @"^([0-9]+\.?[0-9]*|\.[0-9]+)([eE][+-]?[0-9]+)?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex Hex = new(
        @"^0[xX]([0-9a-fA-F]+\.?[0-9a-fA-F]*|\.[0-9a-fA-F]+)([pP][+-]?[0-9]+)?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // luaO_str2d: C strtod (which takes C99 hex floats on glibc and musl), then strtoul base 16; anything left over is malformed
    private static bool IsValidNumeral(string text) => Decimal.IsMatch(text) || Hex.IsMatch(text);

    private static bool IsNewline(char c) => c is '\n' or '\r';

    // llex.c inclinenumber: "\n", "\r", "\r\n" and "\n\r" are each one line break
    private static int SkipNewline(string s, int i)
    {
        char first = s[i++];
        if (i < s.Length && IsNewline(s[i]) && s[i] != first) i++;
        return i;
    }

    private static bool IsNameStart(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_';
    private static bool IsNamePart(char c) => IsNameStart(c) || IsDigit(c);
    private static bool IsDigit(char c) => c >= '0' && c <= '9';
}
