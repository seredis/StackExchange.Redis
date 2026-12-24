using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using StackExchange.Redis.Build.Lua;

namespace StackExchange.Redis.Build;

/// <summary>
/// Checks a Lua script passed as a constant to the library's script methods: syntax errors (SER312), names that are
/// not defined (SER313), and assignments that would create a global (SER314).
/// </summary>
/// <remarks>
/// <para>
/// <b>Which calls:</b> any method of this library with a <c>string</c> parameter named <c>script</c> whose argument
/// is a constant: <c>ScriptEvaluate[ReadOnly][Async]</c> on <c>IDatabase</c>, batches and transactions,
/// <c>IServer.ScriptLoad[Async]</c>, <c>LuaScript.Prepare</c>, and the command group's <c>EvaluateAsync</c> and
/// <c>EvaluateReadOnlyAsync</c>. Matching by parameter name rather than by a list of methods means a new overload
/// is checked without anyone remembering to add it here.
/// </para>
/// <para>
/// <c>LuaScript.Prepare</c> substitutes <c>@name</c> tokens itself, so for it those names count as defined.
/// <c>[RedisScript]</c> bodies get the same checks from <see cref="RedisScriptGenerator"/>, which also knows the
/// method's parameters.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class LuaScriptAnalyzer : DiagnosticAnalyzer
{
    private const string LibraryAssembly = "StackExchange.Redis";

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; }
        = ImmutableArray.Create(Diagnostics.LuaSyntaxError, Diagnostics.LuaUnknownGlobal, Diagnostics.LuaAssignsGlobal);

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            // nothing to do in a compilation that doesn't reference the library
            var luaScript = start.Compilation.GetTypeByMetadataName("StackExchange.Redis.LuaScript");
            if (start.Compilation.GetTypeByMetadataName("StackExchange.Redis.IDatabase") is null) return;
            start.RegisterOperationAction(ctx => Analyze(ctx, luaScript), OperationKind.Invocation);
        });
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol? luaScript)
    {
        var invocation = (IInvocationOperation)context.Operation;
        var method = invocation.TargetMethod;
        if (method.ContainingAssembly?.Name != LibraryAssembly) return;

        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter is not { Name: "script", Type.SpecialType: SpecialType.System_String }) continue;
            if (argument.Value.ConstantValue is not { HasValue: true, Value: string script }) continue;
            if (argument.Value.Syntax is not ExpressionSyntax expression) continue;

            bool atParameters = method.Name == "Prepare" && SymbolEqualityComparer.Default.Equals(method.ContainingType, luaScript);
            // These APIs worked without any of this on 3.x, so a finding here is reported a step below the severity a
            // [RedisScript] declaration gets: a false positive, or a server whose Lua is not 5.1 (Garnet), should not
            // break a build on upgrading. A syntax error is a warning, and a name the server may not provide is a
            // suggestion.
            foreach (var d in LuaBinder.Check(script, atParameters))
            {
                var location = LuaLocations.Locate(expression, d.Line);
                switch (d.Kind)
                {
                    case LuaDiagnosticKind.SyntaxError:
                        context.ReportDiagnostic(Diagnostic.Create(Diagnostics.LuaSyntaxError, location, DiagnosticSeverity.Warning, null, null, d.Line, d.Message));
                        break;
                    case LuaDiagnosticKind.UnknownFreeName:
                        context.ReportDiagnostic(Diagnostic.Create(Diagnostics.LuaUnknownGlobal, location, DiagnosticSeverity.Info, null, null, d.Name, d.Line));
                        break;
                    case LuaDiagnosticKind.AssignsGlobal:
                        context.ReportDiagnostic(Diagnostic.Create(Diagnostics.LuaAssignsGlobal, location, DiagnosticSeverity.Info, null, null, d.Name, d.Line));
                        break;
                }
            }
        }
    }
}
