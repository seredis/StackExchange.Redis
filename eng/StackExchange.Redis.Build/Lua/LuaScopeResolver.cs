namespace StackExchange.Redis.Build.Lua;

internal enum LuaAccess
{
    Read,
    Write,
}

/// <summary>A use of a name that no enclosing local declares: what <c>luac -l</c> lists as GETGLOBAL / SETGLOBAL.</summary>
internal readonly record struct LuaFreeName(string Name, LuaAccess Access, int Line, int Start);

internal enum LuaDeclarationKind
{
    Local,
    LocalFunction,
    Parameter,
    LoopVariable,
    ImplicitSelf,
    ImplicitArg,
}

internal readonly record struct LuaDeclaration(string Name, LuaDeclarationKind Kind, int Line, int Start);

internal sealed class LuaScopeResult(List<LuaFreeName> freeNames, List<LuaDeclaration> declarations)
{
    public List<LuaFreeName> FreeNames { get; } = freeNames;
    public List<LuaDeclaration> Declarations { get; } = declarations;
}

/// <summary>
/// Finds the free names of a Lua 5.1 chunk: every name read or written that no enclosing local declares.
/// </summary>
/// <remarks>
/// A recursive-descent walk of the Lua 5.1 grammar (lparser.c) that builds no tree. Tokens plus a scope stack are
/// not enough on their own, because a statement's extent depends on where its expressions end: in
/// <c>local x = y z = 1</c> the <c>z</c> is a new statement, so <c>x</c> is in scope for it, and only parsing the
/// expression says so. Operator precedence doesn't matter for names, so expressions are parsed flat.
/// </remarks>
internal sealed class LuaScopeResolver
{
    private readonly List<LuaToken> _tokens;
    private readonly List<string> _active = []; // active locals, innermost last
    private readonly List<LuaFreeName> _free = [];
    private readonly List<LuaDeclaration> _declarations = [];
    private int _pos;
    private int _loopDepth; // loops enclosing the current point, within the current function
    private bool _isVararg = true; // the main chunk is vararg

    private LuaScopeResolver(List<LuaToken> tokens) => _tokens = tokens;

    public static LuaScopeResult Resolve(string source)
    {
        var resolver = new LuaScopeResolver(LuaLexer.Tokenize(source));
        resolver.Block();
        if (resolver.Current.Kind != LuaTokenKind.Eof)
        {
            throw new LuaSyntaxException($"'{resolver.Current.Text}' without a matching block", resolver.Current.Line);
        }
        return new LuaScopeResult(resolver._free, resolver._declarations);
    }

    // reaching a lexical error is when it's reported, as Lua's on-demand lexer would
    private LuaToken Current => Checked(_tokens[_pos]);
    private LuaToken Peek(int offset = 1) => Checked(_tokens[Math.Min(_pos + offset, _tokens.Count - 1)]);

    private static LuaToken Checked(LuaToken token)
        => token.Kind == LuaTokenKind.Error ? throw new LuaSyntaxException(token.Text, token.Line) : token;
    private LuaToken Next() => Checked(_tokens[_pos++]);

    private bool AcceptSymbol(string text)
    {
        if (Current.IsSymbol(text)) { _pos++; return true; }
        return false;
    }

    private bool AcceptKeyword(string text)
    {
        if (Current.IsKeyword(text)) { _pos++; return true; }
        return false;
    }

    private void ExpectSymbol(string text)
    {
        if (!AcceptSymbol(text)) throw Error($"'{text}' expected");
    }

    private void ExpectKeyword(string text, LuaToken opener)
    {
        if (AcceptKeyword(text)) return;
        throw opener.Line == Current.Line
            ? Error($"'{text}' expected")
            : Error($"'{text}' expected (to close '{opener.Text}' at line {opener.Line})");
    }

    private LuaToken ExpectName()
    {
        if (Current.Kind != LuaTokenKind.Name) throw Error("<name> expected");
        return Next();
    }

    private LuaSyntaxException Error(string message)
        => new($"{message} near '{(Current.Kind == LuaTokenKind.Eof ? "<eof>" : Current.Text)}'", Current.EndLine);

    private void Declare(LuaToken name, LuaDeclarationKind kind)
    {
        _active.Add(name.Text);
        _declarations.Add(new LuaDeclaration(name.Text, kind, name.Line, name.Start));
    }

    private void DeclareImplicit(string name, LuaDeclarationKind kind, LuaToken at)
    {
        _active.Add(name);
        _declarations.Add(new LuaDeclaration(name, kind, at.Line, at.Start));
    }

    private void Use(LuaToken name, LuaAccess access)
    {
        if (_active.LastIndexOf(name.Text) < 0)
        {
            _free.Add(new LuaFreeName(name.Text, access, name.Line, name.Start));
        }
    }

    private static bool BlockFollows(LuaToken t)
        => t.Kind == LuaTokenKind.Eof
        || (t.Kind == LuaTokenKind.Keyword && t.Text is "else" or "elseif" or "end" or "until");

    // block: { stat [';'] } [ laststat [';'] ]; scope handling is the caller's
    private void Block()
    {
        while (!BlockFollows(Current))
        {
            if (Current.IsKeyword("return"))
            {
                _pos++;
                if (!BlockFollows(Current) && !Current.IsSymbol(";")) ExpressionList();
                AcceptSymbol(";");
                return; // must be last
            }
            if (Current.IsKeyword("break"))
            {
                _pos++;
                if (_loopDepth == 0) throw Error("no loop to break");
                AcceptSymbol(";");
                return; // must be last
            }
            Statement();
            AcceptSymbol(";");
        }
    }

    private void ScopedBlock()
    {
        int mark = _active.Count;
        Block();
        _active.RemoveRange(mark, _active.Count - mark);
    }

    private void Statement()
    {
        var t = Current;
        if (t.Kind == LuaTokenKind.Keyword)
        {
            switch (t.Text)
            {
                case "if":
                    _pos++;
                    Expression();
                    ExpectKeyword("then", t);
                    ScopedBlock();
                    while (Current.IsKeyword("elseif"))
                    {
                        _pos++;
                        Expression();
                        ExpectKeyword("then", t);
                        ScopedBlock();
                    }
                    if (AcceptKeyword("else")) ScopedBlock();
                    ExpectKeyword("end", t);
                    return;
                case "while":
                    _pos++;
                    Expression();
                    ExpectKeyword("do", t);
                    _loopDepth++;
                    ScopedBlock();
                    _loopDepth--;
                    ExpectKeyword("end", t);
                    return;
                case "do":
                    _pos++;
                    ScopedBlock();
                    ExpectKeyword("end", t);
                    return;
                case "for":
                    _pos++;
                    ForStatement(t);
                    return;
                case "repeat":
                {
                    _pos++;
                    // the condition is inside the loop body's scope
                    int mark = _active.Count;
                    _loopDepth++;
                    Block();
                    _loopDepth--;
                    ExpectKeyword("until", t);
                    Expression();
                    _active.RemoveRange(mark, _active.Count - mark);
                    return;
                }
                case "function":
                    _pos++;
                    FunctionStatement();
                    return;
                case "local":
                    _pos++;
                    if (AcceptKeyword("function"))
                    {
                        var name = ExpectName();
                        Declare(name, LuaDeclarationKind.LocalFunction); // visible in its own body
                        FunctionBody(isMethod: false, t);
                    }
                    else
                    {
                        var names = new List<LuaToken> { ExpectName() };
                        while (AcceptSymbol(",")) names.Add(ExpectName());
                        if (AcceptSymbol("=")) ExpressionList(); // evaluated before the names exist
                        foreach (var name in names) Declare(name, LuaDeclarationKind.Local);
                    }
                    return;
            }
        }

        // an expression statement: a call, or an assignment
        var bare = SuffixedExpression(out bool isCall, out bool assignable);
        if (Current.IsSymbol("=") || Current.IsSymbol(","))
        {
            var targets = new List<LuaToken?> { bare };
            if (!assignable) throw Error("syntax error");
            while (AcceptSymbol(","))
            {
                targets.Add(SuffixedExpression(out _, out assignable));
                if (!assignable) throw Error("syntax error");
            }
            ExpectSymbol("=");
            ExpressionList();
            // the stores happen after the right-hand side; only the order of reports differs, not the result
            foreach (var target in targets)
            {
                if (target is { } name) Use(name, LuaAccess.Write);
            }
        }
        else
        {
            if (!isCall) throw Error("syntax error");
            if (bare is { } name) Use(name, LuaAccess.Read); // unreachable: a bare name is never a call
        }
    }

    private void ForStatement(LuaToken opener)
    {
        var first = ExpectName();
        if (AcceptSymbol("="))
        {
            Expression();
            ExpectSymbol(",");
            Expression();
            if (AcceptSymbol(",")) Expression();
            ExpectKeyword("do", opener);
            int mark = _active.Count;
            Declare(first, LuaDeclarationKind.LoopVariable);
            _loopDepth++;
            Block();
            _loopDepth--;
            _active.RemoveRange(mark, _active.Count - mark);
            ExpectKeyword("end", opener);
        }
        else
        {
            var names = new List<LuaToken> { first };
            while (AcceptSymbol(",")) names.Add(ExpectName());
            ExpectKeyword("in", opener);
            ExpressionList();
            ExpectKeyword("do", opener);
            int mark = _active.Count;
            foreach (var name in names) Declare(name, LuaDeclarationKind.LoopVariable);
            _loopDepth++;
            Block();
            _loopDepth--;
            _active.RemoveRange(mark, _active.Count - mark);
            ExpectKeyword("end", opener);
        }
    }

    // function funcname funcbody; funcname: Name {'.' Name} [':' Name]
    private void FunctionStatement()
    {
        var opener = _tokens[_pos - 1];
        var root = ExpectName();
        bool qualified = false, isMethod = false;
        while (AcceptSymbol("."))
        {
            ExpectName();
            qualified = true;
        }
        if (AcceptSymbol(":"))
        {
            ExpectName();
            qualified = isMethod = true;
        }
        // "function f()" stores f; "function a.b()" reads a
        Use(root, qualified ? LuaAccess.Read : LuaAccess.Write);
        FunctionBody(isMethod, opener);
    }

    // funcbody: '(' [parlist] ')' block end
    private void FunctionBody(bool isMethod, LuaToken opener)
    {
        int mark = _active.Count;
        int outerLoops = _loopDepth;
        bool outerVararg = _isVararg;
        _loopDepth = 0;
        _isVararg = false;
        var open = Current;
        ExpectSymbol("(");
        if (isMethod) DeclareImplicit("self", LuaDeclarationKind.ImplicitSelf, open);
        if (!Current.IsSymbol(")"))
        {
            while (true)
            {
                if (AcceptSymbol("..."))
                {
                    // LUA_COMPAT_VARARG (on in 5.1's default luaconf.h, and in Redis): a vararg function has a local "arg"
                    DeclareImplicit("arg", LuaDeclarationKind.ImplicitArg, open);
                    _isVararg = true;
                    break;
                }
                Declare(ExpectName(), LuaDeclarationKind.Parameter);
                if (!AcceptSymbol(",")) break;
            }
        }
        ExpectSymbol(")");
        Block();
        ExpectKeyword("end", opener);
        _active.RemoveRange(mark, _active.Count - mark);
        _loopDepth = outerLoops;
        _isVararg = outerVararg;
    }

    private void ExpressionList()
    {
        Expression();
        while (AcceptSymbol(",")) Expression();
    }

    private static bool IsUnary(LuaToken t) => t.IsKeyword("not") || t.IsSymbol("-") || t.IsSymbol("#");

    private static bool IsBinary(LuaToken t) => t.Kind switch
    {
        LuaTokenKind.Symbol => t.Text is "+" or "-" or "*" or "/" or "%" or "^" or ".." or "==" or "~=" or "<" or "<=" or ">" or ">=",
        LuaTokenKind.Keyword => t.Text is "and" or "or",
        _ => false,
    };

    // flat: precedence decides how operands group, not which names they contain
    private void Expression()
    {
        while (true)
        {
            while (IsUnary(Current)) _pos++;
            SimpleExpression();
            if (!IsBinary(Current)) return;
            _pos++;
        }
    }

    private void SimpleExpression()
    {
        var t = Current;
        switch (t.Kind)
        {
            case LuaTokenKind.Number:
            case LuaTokenKind.String:
                _pos++;
                return;
            case LuaTokenKind.Keyword when t.Text is "nil" or "true" or "false":
                _pos++;
                return;
            case LuaTokenKind.Keyword when t.Text == "function":
                _pos++;
                FunctionBody(isMethod: false, t);
                return;
            case LuaTokenKind.Symbol when t.Text == "...":
                if (!_isVararg) throw Error("cannot use '...' outside a vararg function");
                _pos++;
                return;
            case LuaTokenKind.Symbol when t.Text == "{":
                TableConstructor();
                return;
        }
        if (SuffixedExpression(out _) is { } bare) Use(bare, LuaAccess.Read);
    }

    // primaryexp { '.' Name | '[' exp ']' | ':' Name funcargs | funcargs }
    // returns the name when the whole expression is a bare name, so the caller decides read vs write
    private LuaToken? SuffixedExpression(out bool isCall) => SuffixedExpression(out isCall, out _);

    private LuaToken? SuffixedExpression(out bool isCall, out bool assignable)
    {
        isCall = false;
        assignable = true;
        LuaToken? bare = null;
        var t = Current;
        if (t.Kind == LuaTokenKind.Name)
        {
            _pos++;
            bare = t;
        }
        else if (t.IsSymbol("("))
        {
            _pos++;
            Expression();
            ExpectSymbol(")");
            assignable = false; // "(a) = 1" is a syntax error; "(a).b = 1" is not
        }
        else
        {
            throw Error("unexpected symbol");
        }

        while (true)
        {
            var s = Current;
            if (s.IsSymbol("."))
            {
                _pos++;
                ExpectName(); // a field name, not a variable
            }
            else if (s.IsSymbol("["))
            {
                _pos++;
                Expression();
                ExpectSymbol("]");
            }
            else if (s.IsSymbol(":"))
            {
                _pos++;
                ExpectName();
                CheckAmbiguousCall();
                CallArguments();
            }
            else if (s.IsSymbol("(") || s.IsSymbol("{") || s.Kind == LuaTokenKind.String)
            {
                CheckAmbiguousCall();
                CallArguments();
            }
            else
            {
                break;
            }

            if (bare is { } name)
            {
                Use(name, LuaAccess.Read); // the base of a field, index or call is read
                bare = null;
            }
            isCall = s.IsSymbol(":") || s.IsSymbol("(") || s.IsSymbol("{") || s.Kind == LuaTokenKind.String;
            assignable = !isCall;
        }
        return bare;
    }

    // lparser.c funcargs: a '(' on a later line than the token before it could be a new statement, so 5.1 refuses
    private void CheckAmbiguousCall()
    {
        if (Current.IsSymbol("(") && Current.Line != _tokens[_pos - 1].EndLine)
        {
            throw new LuaSyntaxException("ambiguous syntax (function call x new statement) near '('", Current.Line);
        }
    }

    private void CallArguments()
    {
        var t = Current;
        if (t.Kind == LuaTokenKind.String)
        {
            _pos++;
        }
        else if (t.IsSymbol("{"))
        {
            TableConstructor();
        }
        else
        {
            ExpectSymbol("(");
            if (!Current.IsSymbol(")")) ExpressionList();
            ExpectSymbol(")");
        }
    }

    // '{' [ field { sep field } [sep] ] '}'; field: '[' exp ']' '=' exp | Name '=' exp | exp
    private void TableConstructor()
    {
        ExpectSymbol("{");
        while (!Current.IsSymbol("}"))
        {
            if (Current.IsSymbol("["))
            {
                _pos++;
                Expression();
                ExpectSymbol("]");
                ExpectSymbol("=");
                Expression();
            }
            else if (Current.Kind == LuaTokenKind.Name && Peek().IsSymbol("="))
            {
                _pos += 2; // a key, not a variable
                Expression();
            }
            else
            {
                Expression();
            }
            if (!AcceptSymbol(",") && !AcceptSymbol(";")) break;
        }
        ExpectSymbol("}");
    }
}
