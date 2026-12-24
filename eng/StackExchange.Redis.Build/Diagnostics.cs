using Microsoft.CodeAnalysis;

namespace StackExchange.Redis.Build;

/// <summary>
/// Diagnostics reported by the analyzers and generators shipped inside the StackExchange.Redis package.
/// </summary>
/// <remarks>
/// <para>
/// The <c>SER</c> identifier space is shared with the <c>[Experimental]</c> API gates in
/// <c>RESPite.Experiments</c>, which own <c>SER0xx</c> and mean something quite different ("this API is
/// preview"). Everything reported by <em>this</em> assembly lives in <c>SER3xx</c>, split as:
/// </para>
/// <list type="bullet">
/// <item><description><c>SER300</c>-<c>SER349</c>: usage guidance about consumer code (the analyzers).</description></item>
/// <item><description><c>SER350</c>-<c>SER399</c>: build-level problems (the generators).</description></item>
/// </list>
/// <para>
/// These are a public contract: once shipped, an ID cannot be reused or re-pointed, because consumers put
/// them in <c>NoWarn</c> and <c>.editorconfig</c>.
/// </para>
/// <para>
/// Everything here defaults to <see cref="DiagnosticSeverity.Warning"/> or above, including the suggestion
/// rules, whose code is correct rather than broken. That is a deliberate change from an earlier <see
/// cref="DiagnosticSeverity.Info"/> default: information-level diagnostics are not printed by <c>dotnet
/// build</c> at all, so outside an IDE the rules simply did not exist, and a suggestion nobody sees is not
/// worth shipping. The cost is real and should be understood rather than discovered: a consumer building with
/// <c>TreatWarningsAsErrors</c> gets a *failing build* on upgrade, on code that works. They can turn any of
/// these down per-rule in <c>.editorconfig</c> or <c>NoWarn</c>, and the help pages say how - but the first
/// experience is a broken build, and that is the trade being made on purpose.
/// </para>
/// <para>
/// Which is also why the *suggestion* rules hedge - "may be replaceable", "looks like", "consider" - rather
/// than asserting. They are heuristics over source text, so a false positive is rare rather than impossible,
/// and arriving as a warning already overstates the case; wording them as findings of fact would overstate it
/// twice.
/// </para>
/// <para>
/// Two rules here are not of that kind and are worded flatly, because they are not guessing: the build-level
/// <see cref="LanguageVersionTooLow"/>, and <see cref="AwaitBeforeExecute"/> - the only <see
/// cref="DiagnosticSeverity.Error"/> in the set - which describes code that cannot work rather than code that
/// could be better. Severity here is a statement about certainty, so keep the two kinds apart when adding an
/// ID: an error that can be wrong is a broken build on correct code, which is a far worse trade than a
/// warning that can be wrong.
/// </para>
/// </remarks>
internal static class Diagnostics
{
    private const string UsageCategory = "Usage", BuildCategory = "Build";

    /// <summary>
    /// Where the docs for a rule live; <c>docs/rules/{id}.md</c> on the published site.
    /// </summary>
    /// <remarks>
    /// Separate from the <c>exp/</c> pages used by the <c>[Experimental]</c> gates, which mean something else
    /// entirely ("this API is preview"). Every ID below must have a page, because the message can only carry a
    /// sketch of the rewrite - the caveats that actually catch people out (the result changes meaning, the
    /// queued task disappears, CommandFlags has to be carried over) only fit in prose.
    /// </remarks>
    private const string HelpLinkFormat = "https://seredis.dev/rules/{0}";

    /// <summary>
    /// Family A: the condition duplicates a <c>when:</c> argument that already exists on the queued command.
    /// </summary>
    /// <remarks>
    /// The cheapest and safest family: a purely mechanical rewrite that needs no newer server, because the
    /// conditional form has existed as long as the command has. Kept separate from <see
    /// cref="PreferNewerAtomicOperation"/> precisely because that one is version-dependent and this is not.
    /// </remarks>
    public static readonly DiagnosticDescriptor PreferConditionalArgument = new(
        id: "SER300",
        title: "Transaction may be replaceable by a conditional argument",
        messageFormat: "Consider expressing this transaction ({0} guarding {1}) as {2} - the condition duplicates an argument the command already has",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A transaction whose only purpose is to make one operation conditional can usually be replaced by the command's own conditional argument, which is a single round-trip and cannot abort under contention.",
        helpLinkUri: HelpLink("SER300"));

    /// <summary>
    /// Family B: a newer single command subsumes both the condition and the write.
    /// </summary>
    /// <remarks>
    /// Separate ID from <see cref="PreferConditionalArgument"/> because the suggestion is only actionable
    /// against a new enough server (compare-and-set needs 8.4 - see <c>RedisFeatures.SetWithValueCheck</c> and
    /// <c>DeleteWithValueCheck</c>), and an analyzer cannot see the server it will talk to. A consumer stuck on
    /// an older server wants to silence this one while keeping SER300, which a shared ID would prevent. This is
    /// also why the library's own compatibility fallbacks suppress it rather than being rewritten.
    /// <para>
    /// The required version is per-mapping data rather than part of the rule (see <c>ServerVersion</c>), so the
    /// message can name it and a project that declares its own floor - <c>&lt;RedisMinServerVersion&gt;</c>, or
    /// <c>redis.min_server_version</c> in <c>.editorconfig</c> - gets only the suggestions it can act on.
    /// </para>
    /// </remarks>
    public static readonly DiagnosticDescriptor PreferNewerAtomicOperation = new(
        id: "SER301",
        title: "Transaction may be replaceable by a single atomic operation",
        messageFormat: "Consider expressing this transaction ({0} guarding {1}) as {2}, which is atomic on the server and needs no WATCH (requires server {3} or later)",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A transaction implementing compare-and-set can usually be replaced by the equivalent conditional command on servers that support it, which is a single round-trip and cannot abort under contention.",
        helpLinkUri: HelpLink("SER301"));

    /// <summary>
    /// Family C: the condition asks what the queued command already answers.
    /// </summary>
    /// <remarks>
    /// Its own ID rather than sharing <see cref="PreferConditionalArgument"/> because the fix is a different
    /// shape: it deletes the transaction instead of moving an argument into the command, and what the caller
    /// observes changes meaning - <c>Execute()</c> returning <c>false</c> ("the guard failed, nothing ran")
    /// becomes the command's own <c>false</c> ("it ran and had no effect"). Those coincide in intent but a
    /// caller distinguishing them wants to notice. Version-free: these return values have always been there.
    /// </remarks>
    public static readonly DiagnosticDescriptor RedundantCondition = new(
        id: "SER302",
        title: "Transaction condition may be redundant",
        messageFormat: "This transaction ({0} guarding {1}) looks redundant - consider {2}",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A condition that checks what the queued command already reports through its return value usually buys nothing: the transaction costs an extra round-trip and can abort, and the command alone says whether it acted.",
        helpLinkUri: HelpLink("SER302"));

    /// <summary>
    /// Family D: no condition at all - two queued commands that are one compound command.
    /// </summary>
    /// <remarks>
    /// The message assembles its own version clause (argument 3) rather than baking one into the format,
    /// because unlike <see cref="PreferNewerAtomicOperation"/> the requirement genuinely varies across this
    /// family - SMOVE is as old as sets, HGETDEL is 8.0 - and "requires server 1.0 or later" would be noise.
    /// </remarks>
    public static readonly DiagnosticDescriptor PreferCompoundCommand = new(
        id: "SER303",
        title: "Transaction may be replaceable by a single compound command",
        messageFormat: "These two queued operations ({0} then {1}) look like one command - consider {2}{3}",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A transaction used only to make two operations atomic can usually be replaced by the single command that does both, which is one round-trip and cannot abort.",
        helpLinkUri: HelpLink("SER303"));

    /// <summary>
    /// Family D, second flavour: the same command queued repeatedly, where one variadic call does the lot.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="PreferCompoundCommand"/> because the result changes *shape* rather than just
    /// meaning: N calls each returning <c>bool</c> become one returning a count, and N returning a value become
    /// one returning an array. Somebody happy to adopt GETDEL may well not want to rework how they read results,
    /// and a shared ID would not let them separate the two.
    /// </remarks>
    public static readonly DiagnosticDescriptor PreferVariadicOverload = new(
        id: "SER304",
        title: "Repeated queued operations may suit the variadic overload",
        messageFormat: "These {1} queued {0} calls look like one command - consider {2}{3}",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The same command queued several times over can usually be a single variadic call, which is one round-trip and needs no transaction to be atomic.",
        helpLinkUri: HelpLink("SER304"));

    /// <summary>
    /// Waiting on a command queued to a transaction or batch, before anything has been sent.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The one <see cref="DiagnosticSeverity.Error"/> in the set, and the only rule here that describes broken
    /// code rather than improvable code. A command queued on an <c>ITransaction</c>/<c>IBatch</c> is not sent
    /// until <c>Execute[Async]</c>, so the task it hands back cannot complete before then: awaiting it at the
    /// point of queueing deadlocks the caller for good.
    /// </para>
    /// <para>
    /// It can be an error without hedging because there is no arrangement of the surrounding code that makes it
    /// work. The wait sits at the queueing site, so even a prior <c>Execute</c> is no help - *this* command was
    /// queued after it and will never be sent. That is what makes it flow-insensitive, and so certain; the
    /// shapes that would need ordering to judge (a task captured to a local, or gathered by <c>Task.WhenAll</c>,
    /// and then awaited) are deliberately not reported, because awaiting a captured task *after* <c>Execute</c>
    /// is the recommended fix and getting the order wrong would error on correct code.
    /// </para>
    /// <para>
    /// <see cref="AwaitFireAndForgetResult"/> is the one case that survives the wait, and is split off rather
    /// than excluded silently.
    /// </para>
    /// </remarks>
    public static readonly DiagnosticDescriptor AwaitBeforeExecute = new(
        id: "SER305",
        title: "Waiting for a queued command before it is executed will never complete",
        messageFormat: "'{0}' is queued on {1} and is not sent until Execute[Async](), so waiting for its result here will never complete; capture the task and await it after Execute[Async](), or discard it",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Commands queued on a transaction or batch are only sent when Execute[Async]() is called, so the task returned at the point of queueing cannot complete until then; awaiting or blocking on it there deadlocks.",
        helpLinkUri: HelpLink("SER305"));

    /// <summary>
    /// As <see cref="AwaitBeforeExecute"/>, but with <c>CommandFlags.FireAndForget</c>, which does not deadlock.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Fire-and-forget hands back an already-completed task carrying the default value (see
    /// <c>RedisTransaction.ExecuteAsync</c>), so this one is legal: it returns immediately, and the command is
    /// still queued and sent by <c>Execute</c> like any other. What it cannot do is produce the server's answer
    /// - not later, not after <c>Execute</c>, not ever - so the value read from it is always <c>default</c>.
    /// </para>
    /// <para>
    /// Hence a warning rather than an error, and its own ID: somebody using fire-and-forget deliberately needs
    /// to be able to silence this without silencing <see cref="AwaitBeforeExecute"/>, which is the one that says
    /// their code cannot work. It is also the only rule here whose advice is *only* "discard it" - capturing the
    /// task to await after <c>Execute</c> is the fix for the other one and gains nothing at all here.
    /// </para>
    /// </remarks>
    public static readonly DiagnosticDescriptor AwaitFireAndForgetResult = new(
        id: "SER306",
        title: "Waiting for a fire-and-forget result yields nothing",
        messageFormat: "'{0}' is fire-and-forget, so its result is the default value whenever it is read, not the server's answer; discard it, or drop the fire-and-forget flag if you want the result",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A fire-and-forget command completes immediately with the default value and never carries a result from the server, so awaiting or blocking on it reads nothing meaningful.",
        helpLinkUri: HelpLink("SER306"));

    /// <summary>
    /// Blocking a thread on a redis call instead of awaiting it - "sync over async".
    /// </summary>
    /// <remarks>
    /// <para>
    /// The failure this leads to is systemic rather than local, which is why the rule is worth having: the
    /// blocked thread is holding a thread-pool thread hostage while it waits for a reply that *also* needs a
    /// thread-pool thread to be processed. Enough of those and the pool cannot make progress at all, and the
    /// symptom - timeouts, with data sitting unread in the socket - looks nothing like its cause.
    /// </para>
    /// <para>
    /// The help link goes to the explainer rather than to a rule page, deliberately: what people need here is
    /// the thread-pool story, not a description of the squiggle. Fire-and-forget is excluded, since its task is
    /// already complete and blocking on it does not wait for anything - that is
    /// <see cref="AwaitFireAndForgetResult"/>'s business instead.
    /// </para>
    /// <para>
    /// The message says "await it instead" and stops there, deliberately. The synchronous API is *not* the
    /// answer: it is not literally sync-over-async, but a blocked thread is a blocked thread, and if the caller
    /// is on the thread-pool - which it is in ASP.NET and anything else pool-driven - the starvation is
    /// identical. An analyzer that pointed people at it would be sending them somewhere just as bad.
    /// </para>
    /// </remarks>
    public static readonly DiagnosticDescriptor BlockingOnRedisCall = new(
        id: "SER307",
        title: "Blocking on a redis call instead of awaiting it",
        messageFormat: "'{0}' is being waited on synchronously, which ties up a thread until redis replies - and the reply needs a thread of its own to be processed; await it instead",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Blocking on an asynchronous redis call holds a thread-pool thread while waiting for a reply whose processing also needs the thread-pool; enough of these will starve the pool, at which point replies cannot be processed at all.",
        helpLinkUri: "https://seredis.dev/SyncOverAsync");

    /// <summary>
    /// Calling the library's own blocking helpers - <c>Wait</c>, <c>WaitAll</c>, <c>TryWait</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Same problem as <see cref="BlockingOnRedisCall"/> - a thread held for the round-trip, while the reply
    /// needs a thread of its own - but reached through the API the library itself offers for it, rather than
    /// through <c>.Result</c>. Shipping SER307 while the library provided a blessed way to do the same thing
    /// was only ever half a position.
    /// </para>
    /// <para>
    /// This is a rule rather than <c>[Obsolete]</c> deliberately, and the reason is about how it is turned
    /// off. <c>[Obsolete]</c> reports <c>CS0618</c>, which is shared with every obsoletion from every source,
    /// so a consumer who wants to silence *this* has to silence *all* of them - including deprecations in
    /// their own code and in unrelated packages. <c>ObsoleteAttribute.DiagnosticId</c> would solve that, but
    /// it is net5+ and this library still targets netstandard2.0, so it would give a granular ID on some
    /// target frameworks and <c>CS0618</c> on others. An ID of our own behaves the same everywhere, and sits
    /// with the rest of the family. <c>[Experimental]</c> was considered and rejected: it is granular, but
    /// these APIs are long-standing rather than preview, so it would be saying something untrue.
    /// </para>
    /// <para>
    /// Worth revisiting rather than settled: if netstandard2.0 and net4x are ever dropped, the attribute
    /// becomes strictly the better instrument - it is metadata, so it needs no analyzer to be loaded and
    /// works in every tool - and this rule could retire in its favour. A hybrid was considered now and is
    /// not worth it: the attribute would need <c>#if</c> on the interface *and* on ConnectionMultiplexer's
    /// own members (marking only the interface does not warn through the class), and on modern targets both
    /// mechanisms would report at the same location.
    /// </para>
    /// </remarks>
    public static readonly DiagnosticDescriptor BlockingHelper = new(
        id: "SER308",
        title: "Blocking on a task through the library's Wait helpers",
        messageFormat: "'{0}' blocks the calling thread until the task completes, and the reply needs a thread of its own to be processed; await the task instead",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The Wait/WaitAll/TryWait helpers block the calling thread while waiting for a reply whose processing also needs the thread-pool; enough of these will starve the pool.",
        helpLinkUri: "https://seredis.dev/SyncOverAsync");

    /// <summary>Configuration text that may include the password, going somewhere it can be seen.</summary>
    public static readonly DiagnosticDescriptor ConfigurationTextMayIncludePassword = new(
        id: "SER309",
        title: "Configuration text may include the password",
        messageFormat: "'{0}' may include the password; {1}",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "ConfigurationOptions.ToString() and IConnectionMultiplexer.Configuration include the password, so that the text can be used to connect. Written to a log, an exception or a console, that discloses it.",
        helpLinkUri: HelpLink("SER309"));

    /// <summary>
    /// The generated code cannot be compiled at the language version in effect, so nothing was generated.
    /// </summary>
    /// <remarks>
    /// Expected to be rare, and always fixable by the consumer with <c>&lt;LangVersion&gt;</c> - the language
    /// version is not tied to the target framework, so an old TFM is not a barrier on a current SDK. A warning
    /// rather than info even so, because it cannot fire spuriously (we know the language version, and only
    /// look when <c>[AsciiHash]</c> is actually used) and the alternatives are both worse: errors inside
    /// generated code, or an unexplained "partial method has no implementing declaration".
    /// </remarks>
    public static readonly DiagnosticDescriptor LanguageVersionTooLow = new(
        id: "SER350",
        title: "Language version too low for generated code",
        messageFormat: "'{0}' requires C# {1} or later, but this project uses C# {2}; no code was generated. Raise <LangVersion> to use this feature.",
        category: BuildCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        helpLinkUri: HelpLink("SER350"));

    /// <summary>
    /// Literal text inside a RESP interpolated command, which is discarded rather than sent.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An error, because the code cannot do what it plainly says: <c>$"{key} nx {val}"</c> reads as though
    /// <c>nx</c> is an argument, and it is silently dropped. The handler's <c>AppendLiteral</c> is a deliberate
    /// no-op, so there is no runtime check to fall back on - by design, because the failure is local (a
    /// well-formed frame missing an argument) rather than protocol-damaging.
    /// </para>
    /// <para>
    /// A single space is allowed and discarded, so <c>$"{cmd} {key} {value}"</c> can read the way the command
    /// is written everywhere else. Everything else - two spaces, punctuation, a bare command name - is this.
    /// </para>
    /// </remarks>
    public static readonly DiagnosticDescriptor RespLiteralNotSent = new(
        id: "SER311",
        title: "Literal text in a RESP command is resolved on every call",
        messageFormat: "Literal text \"{0}\" is parsed and encoded on every call; resolve it once - declare it with [Resp], as a RespFragment for a token or a RespCommand for a command",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Literal text becomes RESP arguments - whitespace-separated, with a leading token taken as the command - so the result is correct, but each token is parsed and UTF-8 encoded on every call where a declared fragment or a resolved command is prepared once. Whitespace-only literals are separators and cost nothing.",
        helpLinkUri: HelpLink("SER311"));

    /// <summary>
    /// A redis call made from a method that has a <see cref="System.Threading.CancellationToken"/> to hand,
    /// on a surface that cannot honour one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The point is not that cancellation is missing - it is that the caller <b>has a token and expects it
    /// to mean something</b>. A method whose signature promises cancellation, calling something that cannot
    /// cancel, is a promise the code cannot keep, and the failure mode is silence: the token is cancelled,
    /// the caller waits anyway, and nothing in the source says why.
    /// </para>
    /// <para>
    /// <b>A suggestion rather than a warning</b>, deliberately. There is nothing wrong with the code -
    /// plenty of callers legitimately have an ambient token and no need to act on it - so this is guidance
    /// at the moment it is useful, not a defect to be fixed. It is also why the fix is "move this call to
    /// the context surface", not "hack cancellation into the old API": the old pipeline genuinely cannot
    /// cancel an in-flight request, and pretending otherwise would be worse than saying so.
    /// </para>
    /// </remarks>
    public static readonly DiagnosticDescriptor CancellationIgnored = new(
        id: "SER310",
        title: "Redis call cannot honour the cancellation token in scope",
        messageFormat: "'{0}' cannot be cancelled, so '{1}' has no effect on it; the RESP context surface accepts a cancellation token",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: "This surface cannot cancel a request once it has been sent, so a cancellation token passed to - or in scope around - the call is silently ignored. Code that holds a token generally intends it to mean something; the context surface can honour one.",
        helpLinkUri: HelpLink("SER310"));

    /// <summary>
    /// A <c>[Resp]</c> declaration the generator cannot implement, and would otherwise skip in silence.
    /// </summary>
    /// <remarks>
    /// Build category, like <see cref="LanguageVersionTooLow"/>, and for the same reason: skipping quietly
    /// surfaces as <c>CS9248 "must have an implementation part"</c> on a declaration that looks correct, with
    /// nothing anywhere saying why. A warning rather than an error because the compiler already fails the
    /// build for the partial case - this exists to explain it, not to duplicate it.
    /// </remarks>
    public static readonly DiagnosticDescriptor RespFragmentNotGenerated = new(
        id: "SER351",
        title: "[Resp] declaration cannot be implemented",
        messageFormat: "[Resp] on '{0}' is ignored: {1}",
        category: BuildCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "The RespFragment generator implements [Resp] partial properties of type RespFragment or RespCommand; a declaration it cannot match is skipped, which would otherwise appear only as a missing implementation part.",
        helpLinkUri: HelpLink("SER351"));

    /// <summary>
    /// A Lua script, written in the source as a constant, that the server would refuse to compile.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An error, and one of the certain kind (see the type remarks): the check is a Lua 5.1 lexer and parser that
    /// agrees with <c>luac5.1</c> on which scripts are invalid, and on the line it reports, so a script this flags
    /// fails every time it runs. Reported for a <c>[RedisScript]</c> body, and for a constant passed as the script
    /// to <c>ScriptEvaluate</c>, <c>ScriptLoad</c>, <c>LuaScript.Prepare</c> and the command group's
    /// <c>EvaluateAsync</c>.
    /// </para>
    /// <para>
    /// Not checked: the compiler's limits (more than 200 locals or 60 upvalues in one function, very deep
    /// nesting). A script that hits one still fails on the server only.
    /// </para>
    /// </remarks>
    public static readonly DiagnosticDescriptor LuaSyntaxError = new(
        id: "SER312",
        title: "Lua syntax error in a script",
        messageFormat: "This script does not compile: line {0}: {1}",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The script is checked with a Lua 5.1 parser, the language Redis and Valkey run scripts in. The server would refuse it with the same error, every time it runs.",
        helpLinkUri: HelpLink("SER312"));

    /// <summary>
    /// A name a script reads that is neither declared in it, nor a parameter, nor a global the server provides.
    /// </summary>
    /// <remarks>
    /// Almost always a typo. Reading an undefined global is an error on Redis 7 and later
    /// ("attempted to access nonexistent global variable"), and <c>nil</c> before that. A warning rather than an
    /// error because the set of globals varies a little between servers and versions.
    /// </remarks>
    public static readonly DiagnosticDescriptor LuaUnknownGlobal = new(
        id: "SER313",
        title: "Script reads a name that is not defined",
        messageFormat: "'{0}' (line {1}) is not a local, a parameter or a global the server provides; is it a typo?",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A name read without being declared is looked up as a global. Redis provides a fixed set (redis, KEYS, ARGV, cjson, string, math, ...); anything else is an error on Redis 7 and later, and nil before that.",
        helpLinkUri: HelpLink("SER313"));

    /// <summary>
    /// A script assigns to a name it hasn't declared, which would create a global.
    /// </summary>
    /// <remarks>
    /// Redis refuses that at run time ("Attempt to modify a readonly table" on 7 and later, "Script attempted to
    /// create global variable" before). A warning, not an error, for the same reason as <see cref="LuaUnknownGlobal"/>.
    /// </remarks>
    public static readonly DiagnosticDescriptor LuaAssignsGlobal = new(
        id: "SER314",
        title: "Script assigns to an undeclared name",
        messageFormat: "'{0}' (line {1}) is assigned without 'local', which would create a global; Redis refuses that when the script runs",
        category: UsageCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Scripts cannot create globals: Redis refuses the assignment when the script runs. Declare the variable with 'local'.",
        helpLinkUri: HelpLink("SER314"));

    /// <summary>
    /// A <c>[RedisScript]</c> declaration the generator cannot implement.
    /// </summary>
    /// <remarks>
    /// An error rather than following <see cref="RespFragmentNotGenerated"/>'s warning: nothing is generated, so the
    /// build fails anyway with "partial method must have an implementation part", and this is the message that says
    /// why. Covers the shape of the method, a parameter or return type with no binding or handler, the list rule and
    /// a parameter named after a global.
    /// </remarks>
    public static readonly DiagnosticDescriptor RedisScriptNotGenerated = new(
        id: "SER352",
        title: "[RedisScript] declaration cannot be implemented",
        messageFormat: "[RedisScript] on '{0}' cannot be implemented: {1}",
        category: BuildCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The generator implements [RedisScript] on a static partial extension method returning ValueTask or ValueTask<T>, whose parameters are keys, values, numbers, booleans, lists of keys or values, CommandFlags and a CancellationToken.",
        helpLinkUri: HelpLink("SER352"));

    /// <summary>A <c>[RedisScript]</c> parameter the script never reads.</summary>
    /// <remarks>
    /// Parameters bind to the script's free names by name, so a parameter that matches none is almost always a
    /// misspelling on one side or the other, and the value would be sent and ignored. An assignment alone doesn't
    /// count as reading it.
    /// </remarks>
    public static readonly DiagnosticDescriptor ScriptParameterNotRead = new(
        id: "SER353",
        title: "Script parameter is never read",
        messageFormat: "Parameter '{0}' is never read by the script; a parameter binds to the name the script reads",
        category: BuildCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A [RedisScript] method's parameters bind to the names the script reads without declaring them. A parameter no such name matches is sent and ignored, which usually means one of the two is misspelt. A key passed only to route the call to the right cluster node is the legitimate exception: suppress the warning for it.",
        helpLinkUri: HelpLink("SER353"));

    /// <summary>A <c>[RedisScript]</c> parameter that the script also declares.</summary>
    /// <remarks>
    /// Legal Lua, but whether a given use means the parameter or the local then depends on where it sits, which the
    /// reader of the script can't see.
    /// </remarks>
    public static readonly DiagnosticDescriptor ScriptParameterRedeclared = new(
        id: "SER354",
        title: "Script redeclares a parameter",
        messageFormat: "The script declares '{0}' (line {1}), which is also a parameter; rename one of them",
        category: BuildCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A local, function parameter or loop variable with a method parameter's name shadows it, so whether a use means the parameter depends on where it is.",
        helpLinkUri: HelpLink("SER354"));

    /// <summary><c>@name</c> in a <c>[RedisScript]</c> body: <c>LuaScript.Prepare</c>'s syntax.</summary>
    public static readonly DiagnosticDescriptor ScriptAtParameter = new(
        id: "SER355",
        title: "[RedisScript] uses @name",
        messageFormat: "'@{0}' (line {1}) is LuaScript.Prepare syntax; [RedisScript] binds plain names, so write '{0}'",
        category: BuildCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "A [RedisScript] body is plain Lua, and binds a parameter to the name the script reads. '@' is not Lua, so the server would refuse it.",
        helpLinkUri: HelpLink("SER355"));

    /// <summary>A <c>[RedisScript]</c> body that reads <c>KEYS</c> or <c>ARGV</c> as well as having bound parameters.</summary>
    /// <remarks>
    /// The bound parameters take the first positions, in declaration order, so <c>ARGV[1]</c> in the body is the
    /// first value parameter, not whatever the reader expects. A warning: it works, but it reads wrong.
    /// </remarks>
    public static readonly DiagnosticDescriptor ScriptMixesKeysOrArgv = new(
        id: "SER356",
        title: "[RedisScript] body reads KEYS or ARGV directly",
        messageFormat: "The script reads {0} directly as well as bound parameters; use the parameters by name",
        category: BuildCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Bound parameters occupy KEYS and ARGV in declaration order, so reading them by position as well makes the positions the reader sees wrong.",
        helpLinkUri: HelpLink("SER356"));

    private static string HelpLink(string id) => string.Format(HelpLinkFormat, id);
}
