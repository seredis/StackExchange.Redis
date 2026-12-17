using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace StackExchange.Redis.Build;

/// <summary>
/// Spots our own code turning a configuration into text that includes the password (SER390).
/// </summary>
/// <remarks>
/// <para>
/// <c>ConfigurationOptions.ToString()</c> and <c>IConnectionMultiplexer.Configuration</c> include the password so
/// that they round-trip. That is shipped behaviour, so instead we keep our own code from using them by accident:
/// the result is a plain <see cref="string"/>, which nothing downstream can recognise as sensitive.
/// </para>
/// <para>
/// The implicit forms matter most, because nothing at the call site says "ToString": interpolation, and any
/// conversion to <see cref="object"/> - string concatenation, <c>string.Format</c>, logger arguments.
/// <c>ToString(includePassword: true)</c> is not reported; that is how to say it on purpose.
/// </para>
/// <para>
/// This is repo-internal, but ships to every consumer with the rest of this assembly, so it does nothing
/// outside <c>StackExchange.Redis</c> itself: what consumers do with their own configuration is up to them.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ConfigurationTextAnalyzer : DiagnosticAnalyzer
{
    private const string OwningAssembly = "StackExchange.Redis";

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; }
        = ImmutableArray.Create(Diagnostics.ConfigurationTextIncludesPassword);

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterCompilationStartAction(static ctx =>
        {
            if (ctx.Compilation.AssemblyName is not OwningAssembly) return;
            if (ctx.Compilation.GetTypeByMetadataName("StackExchange.Redis.ConfigurationOptions") is not { } options) return;
            var multiplexer = ctx.Compilation.GetTypeByMetadataName("StackExchange.Redis.IConnectionMultiplexer");

            ctx.RegisterOperationAction(
                opCtx => Analyze(opCtx, options, multiplexer),
                OperationKind.Invocation,
                OperationKind.PropertyReference,
                OperationKind.Interpolation,
                OperationKind.Conversion);
        });
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol options, INamedTypeSymbol? multiplexer)
    {
        var leaks = context.Operation switch
        {
            IInvocationOperation call => IsToString(call, options) || IsAppendFormatted(call, options),
            IPropertyReferenceOperation property => IsConfigurationString(property, multiplexer),
            IInterpolationOperation interpolation => Is(interpolation.Expression.Type, options),
            IConversionOperation conversion => conversion.Type?.SpecialType == SpecialType.System_Object
                && Is(conversion.Operand.Type, options)
                && !IsComparison(conversion.Parent),
            _ => false,
        };
        if (leaks)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                Diagnostics.ConfigurationTextIncludesPassword, context.Operation.Syntax.GetLocation()));
        }
    }

    private static bool Is(ITypeSymbol? type, INamedTypeSymbol expected)
        => SymbolEqualityComparer.Default.Equals(type, expected);

    private static bool IsToString(IInvocationOperation call, INamedTypeSymbol options)
        => call.TargetMethod is { Name: nameof(ToString), Parameters.Length: 0 } && Is(call.TargetMethod.ContainingType, options);

    // custom interpolated-string handlers (StringBuilder.Append, for example) bind to AppendFormatted<T>(T)
    private static bool IsAppendFormatted(IInvocationOperation call, INamedTypeSymbol options)
        => call.TargetMethod is { Name: "AppendFormatted", TypeArguments.Length: 1 } method && Is(method.TypeArguments[0], options);

    private static bool IsConfigurationString(IPropertyReferenceOperation property, INamedTypeSymbol? multiplexer)
    {
        if (multiplexer is null || property.Parent is INameOfOperation) return false;
        if (property.Property is not { Name: "Configuration", Type.SpecialType: SpecialType.System_String } target) return false;
        return Is(target.ContainingType, multiplexer)
            || target.ContainingType.AllInterfaces.Contains(multiplexer, SymbolEqualityComparer.Default);
    }

    // "x == y" on a type with no operator of its own compares as object, and produces no text
    private static bool IsComparison(IOperation? parent) => parent switch
    {
        IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } => true,
        IArgumentOperation { Parent: IInvocationOperation { TargetMethod: { Name: nameof(ReferenceEquals), ContainingType.SpecialType: SpecialType.System_Object } } } => true,
        _ => false,
    };
}
