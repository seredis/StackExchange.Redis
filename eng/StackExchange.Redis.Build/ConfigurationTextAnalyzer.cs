using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace StackExchange.Redis.Build;

/// <summary>
/// Spots a configuration becoming text that may include the password (SER309).
/// </summary>
/// <remarks>
/// <para>
/// <c>ConfigurationOptions.ToString()</c> and <c>IConnectionMultiplexer.Configuration</c> include the password so
/// that they round-trip. The result is a plain <see cref="string"/>, which nothing downstream can recognise as
/// sensitive, so the place to catch it is where the text is produced. The implicit forms matter most, because
/// nothing at the call site says "ToString".
/// </para>
/// <para>
/// <c>ToString(includePassword: true)</c> is never reported, as that is how to say it on purpose; nor is text
/// passed straight back to <c>Connect</c> or <c>Parse</c>, as that is what the password is there for.
/// </para>
/// <para>
/// There are two scopes. Consumers are only told about the options, or a multiplexer's <c>Configuration</c>, going
/// directly into text output: merely converting options to <see cref="object"/> is what every mock, assertion and
/// container registration does. Inside this library neither has much legitimate use, so there *any* conversion
/// to <see cref="object"/> and *any* read of <c>Configuration</c> is reported.
/// </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ConfigurationTextAnalyzer : DiagnosticAnalyzer
{
    private const string OwningAssembly = "StackExchange.Redis";

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; }
        = ImmutableArray.Create(Diagnostics.ConfigurationTextMayIncludePassword);

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static ctx =>
        {
            if (KnownSymbols.TryCreate(ctx.Compilation) is not { } known) return;

            ctx.RegisterOperationAction(opCtx => AnalyzeToString(opCtx, known), OperationKind.Invocation);
            if (ctx.Compilation.AssemblyName is OwningAssembly)
            {
                ctx.RegisterOperationAction(
                    opCtx => AnalyzeAnyUse(opCtx, known),
                    OperationKind.Invocation,
                    OperationKind.PropertyReference,
                    OperationKind.Interpolation,
                    OperationKind.Conversion);
            }
            else
            {
                ctx.RegisterOperationAction(
                    opCtx => AnalyzeTextOutput(opCtx, known),
                    OperationKind.Invocation,
                    OperationKind.Interpolation,
                    OperationKind.Binary,
                    OperationKind.CompoundAssignment);
            }
        });
    }

    private static void AnalyzeToString(OperationAnalysisContext context, KnownSymbols known)
    {
        var call = (IInvocationOperation)context.Operation;
        if (call.TargetMethod is { Name: nameof(ToString), Parameters.Length: 0 } method
            && known.IsOptions(method.ContainingType)
            && !IsRoundTrip(call, known))
        {
            Report(context, call, isOptions: true);
        }
    }

    // within the library: anything that could become text, whether or not we can see it doing so
    private static void AnalyzeAnyUse(OperationAnalysisContext context, KnownSymbols known)
    {
        switch (context.Operation)
        {
            case IPropertyReferenceOperation property when known.IsConfigurationString(property)
                && property.Parent is not INameOfOperation && !IsRoundTrip(property, known):
                Report(context, property, isOptions: false);
                break;
            case IInterpolationOperation interpolation when known.IsOptions(interpolation.Expression.Type):
                Report(context, interpolation.Expression, isOptions: true);
                break;
            case IInvocationOperation { TargetMethod.Name: "AppendFormatted", Arguments.Length: > 0 } append
                when known.IsOptions(append.Arguments[0].Value.Type):
                Report(context, append.Arguments[0].Value, isOptions: true);
                break;
            case IConversionOperation { Type.SpecialType: SpecialType.System_Object } conversion
                when known.IsOptions(conversion.Operand.Type) && !IsComparison(conversion.Parent):
                Report(context, conversion.Operand, isOptions: true);
                break;
        }
    }

    // for consumers: only where the value goes directly into text
    private static void AnalyzeTextOutput(OperationAnalysisContext context, KnownSymbols known)
    {
        switch (context.Operation)
        {
            case IInterpolationOperation interpolation:
                CheckText(context, interpolation.Expression, known);
                break;
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String } concat:
                CheckText(context, concat.LeftOperand, known);
                CheckText(context, concat.RightOperand, known);
                break;
            case ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String } append:
                CheckText(context, append.Value, known);
                break;
            // interpolated-string handlers, such as StringBuilder.Append($"...")
            case IInvocationOperation { TargetMethod.Name: "AppendFormatted", Arguments.Length: > 0 } append:
                CheckText(context, append.Arguments[0].Value, known);
                break;
            case IInvocationOperation call when known.IsTextOutput(call.TargetMethod, call.Instance?.Type):
                foreach (var argument in call.Arguments)
                {
                    if (argument.IsImplicit && argument.Value is not IArrayCreationOperation)
                    {
                        // "params" of something other than an array, such as ReadOnlySpan<object>: the operation
                        // for that is newer than the Roslyn we build against, but its children are the elements
                        foreach (var element in argument.Value.ChildOperations)
                        {
                            CheckText(context, element, known);
                        }
                    }
                    else
                    {
                        CheckText(context, argument.Value, known);
                    }
                }
                break;
        }
    }

    private static void CheckText(OperationAnalysisContext context, IOperation? value, KnownSymbols known)
    {
        switch (value)
        {
            case null:
                break;
            case IConversionOperation { OperatorMethod: null } conversion:
                CheckText(context, conversion.Operand, known);
                break;
            case IParenthesizedOperation parenthesized:
                CheckText(context, parenthesized.Operand, known);
                break;
            case IConditionalAccessOperation access: // muxer?.Configuration
                CheckText(context, access.WhenNotNull, known);
                break;
            case IArrayCreationOperation { Initializer: { } initializer }: // params object[]
                foreach (var element in initializer.ElementValues)
                {
                    CheckText(context, element, known);
                }
                break;
            default:
                if (known.IsOptions(value.Type))
                {
                    Report(context, value, isOptions: true);
                }
                else if (value is IPropertyReferenceOperation property && known.IsConfigurationString(property))
                {
                    Report(context, value, isOptions: false);
                }
                break;
        }
    }

    private static void Report(OperationAnalysisContext context, IOperation operation, bool isOptions)
        => context.ReportDiagnostic(Diagnostic.Create(
            Diagnostics.ConfigurationTextMayIncludePassword,
            operation.Syntax.GetLocation(),
            isOptions ? "ConfigurationOptions.ToString()" : "Configuration",
            isOptions
                ? "use ToString(includePassword: false), or ToString(includePassword: true) if that is intended"
                : "to log it, use ConfigurationOptions.Parse(...).ToString(includePassword: false)"));

    // passed directly to Connect[Async], Parse, etc
    private static bool IsRoundTrip(IOperation operation, KnownSymbols known)
    {
        var parent = operation.Parent;
        while (parent is IConditionalAccessOperation or IParenthesizedOperation or IConversionOperation or ICoalesceOperation)
        {
            parent = parent.Parent;
        }
        return parent is IArgumentOperation { Parent: IInvocationOperation call } && known.IsRoundTripTarget(call.TargetMethod);
    }

    // "x == y" on a type with no operator of its own compares as object, and produces no text
    private static bool IsComparison(IOperation? parent) => parent switch
    {
        IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } => true,
        IArgumentOperation { Parent: IInvocationOperation { TargetMethod: { Name: nameof(ReferenceEquals), ContainingType.SpecialType: SpecialType.System_Object } } } => true,
        _ => false,
    };

    private sealed class KnownSymbols
    {
        private readonly INamedTypeSymbol _options;
        private readonly INamedTypeSymbol? _multiplexer, _multiplexerType, _stringBuilder, _textWriter, _console, _debug, _trace, _traceSource, _logger;

        private KnownSymbols(Compilation compilation, INamedTypeSymbol options)
        {
            _options = options;
            _multiplexer = compilation.GetTypeByMetadataName("StackExchange.Redis.IConnectionMultiplexer");
            _multiplexerType = compilation.GetTypeByMetadataName("StackExchange.Redis.ConnectionMultiplexer");
            _stringBuilder = compilation.GetTypeByMetadataName("System.Text.StringBuilder");
            _textWriter = compilation.GetTypeByMetadataName("System.IO.TextWriter");
            _console = compilation.GetTypeByMetadataName("System.Console");
            _debug = compilation.GetTypeByMetadataName("System.Diagnostics.Debug");
            _trace = compilation.GetTypeByMetadataName("System.Diagnostics.Trace");
            _traceSource = compilation.GetTypeByMetadataName("System.Diagnostics.TraceSource");
            _logger = compilation.GetTypeByMetadataName("Microsoft.Extensions.Logging.ILogger");
        }

        public static KnownSymbols? TryCreate(Compilation compilation)
            => compilation.GetTypeByMetadataName("StackExchange.Redis.ConfigurationOptions") is { } options
            ? new(compilation, options) : null;

        private static bool Is(ITypeSymbol? type, INamedTypeSymbol? expected)
            => expected is not null && SymbolEqualityComparer.Default.Equals(type, expected);

        private static bool IsOrImplements(ITypeSymbol? type, INamedTypeSymbol? expected)
            => type is not null && expected is not null
            && (Is(type, expected) || type.AllInterfaces.Contains(expected, SymbolEqualityComparer.Default));

        public bool IsOptions(ITypeSymbol? type) => Is(type, _options);

        public bool IsConfigurationString(IPropertyReferenceOperation property)
            => property.Property is { Name: "Configuration", Type.SpecialType: SpecialType.System_String } target
            && IsOrImplements(target.ContainingType, _multiplexer);

        public bool IsRoundTripTarget(IMethodSymbol method)
            => IsOptions(method.ContainingType) || Is(method.ContainingType, _multiplexerType);

        public bool IsTextOutput(IMethodSymbol method, ITypeSymbol? instance)
        {
            var type = method.ContainingType;
            if (type.SpecialType == SpecialType.System_String) return method.Name is "Format" or "Concat" or "Join";
            if (Is(type, _stringBuilder)) return method.Name is "Insert" || method.Name.StartsWith("Append", StringComparison.Ordinal);
            if (Is(type, _console) || Is(type, _debug) || Is(type, _trace) || Is(type, _traceSource))
            {
                // Debug.Assert(condition, message) etc; what is passed is the condition or the text, never an inert object
                return true;
            }
            for (var t = type; t is not null; t = t.BaseType)
            {
                if (Is(t, _textWriter)) return method.Name.StartsWith("Write", StringComparison.Ordinal);
            }
            return IsLog(method, instance);
        }

        // ILogger's own methods, the Log* extension methods, and [LoggerMessage] methods
        private bool IsLog(IMethodSymbol method, ITypeSymbol? instance)
        {
            if (_logger is null) return false;
            if (IsOrImplements(instance, _logger)) return method.Name is "Log" or "BeginScope";
            if (method.ContainingType.ToDisplayString() is "Microsoft.Extensions.Logging.LoggerExtensions") return true;
            foreach (var attribute in method.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() is "Microsoft.Extensions.Logging.LoggerMessageAttribute") return true;
            }
            return false;
        }
    }
}
