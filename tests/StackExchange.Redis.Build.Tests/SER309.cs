using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace StackExchange.Redis.Build.Tests;

/// <summary>Configuration text that may include the password, as consumers see it.</summary>
public class SER309 : Verifier<ConfigurationTextAnalyzer>
{
    private static Task VerifyBodyAsync(string body, int expected = 0) => VerifyAsync(
        $$"""
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Text;
        using System.Threading.Tasks;
        using StackExchange.Redis;

        namespace Microsoft.Extensions.Logging // stand-ins: the test compilation doesn't reference the package
        {
            public interface ILogger { void Log<TState>(int level, TState state); }
            public static class LoggerExtensions { public static void LogInformation(this ILogger logger, string message, params object[] args) { } }
            public class LoggerMessageAttribute : Attribute { }
        }

        class Unrelated { public string Configuration => ""; }

        static class C
        {
            static void Use(object value) { }
            static void Typed(Microsoft.Extensions.Logging.ILogger logger, ConfigurationOptions value) { }
            [Microsoft.Extensions.Logging.LoggerMessage] static void Generated(Microsoft.Extensions.Logging.ILogger logger, object value) { }

            static async Task M(ConfigurationOptions options, ConnectionMultiplexer muxer, IConnectionMultiplexer imuxer, Unrelated other, StringBuilder sb, StreamWriter writer, Microsoft.Extensions.Logging.ILogger logger)
            {
                string s = "";
                {{body}}
                await Task.Yield();
            }
        }
        """,
        Enumerable.Range(0, expected).Select(i => Diagnostic("SER309").WithLocation(i)).ToArray());

    [Theory]
    [InlineData("s = {|#0:options.ToString()|};")]
    [InlineData("s = options?{|#0:.ToString()|};")]
    [InlineData("s = $\"{{|#0:options|}}\";")]
    [InlineData("s = $\"{{|#0:muxer.Configuration|}}\";")]
    [InlineData("s = $\"{imuxer?{|#0:.Configuration|}}\";")]
    [InlineData("s = \"cfg: \" + {|#0:options|};")]
    [InlineData("s = \"cfg: \" + {|#0:imuxer.Configuration|} + \"!\";")]
    [InlineData("s += {|#0:options|};")]
    [InlineData("s = string.Format(\"{0}\", {|#0:options|});")]
    [InlineData("s = string.Format(\"{0} {1} {2} {3}\", 1, 2, 3, {|#0:options|});")]
    [InlineData("sb.Append({|#0:options|});")]
    [InlineData("sb.Append($\"{{|#0:options|}}\");")]
    [InlineData("sb.AppendLine({|#0:muxer.Configuration|});")]
    [InlineData("writer.WriteLine({|#0:options|});")]
    [InlineData("Console.WriteLine({|#0:muxer.Configuration|});")]
    [InlineData("Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(logger, \"{Config}\", {|#0:options|});")]
    [InlineData("Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(logger, \"{Config}\", {|#0:muxer.Configuration|});")]
    [InlineData("logger.Log(1, {|#0:options|});")]
    [InlineData("Generated(logger, {|#0:options|});")]
    [InlineData("throw new Exception($\"failed: {{|#0:options|}}\");")]
    public Task TextOutput_IsFlagged(string body) => VerifyBodyAsync(body, expected: 1);

    [Theory]
    [InlineData("s = options.ToString(includePassword: false);")]
    [InlineData("s = options.ToString(includePassword: true);")] // explicit, so deliberate
    [InlineData("Console.WriteLine(options.ToString(false));")]
    [InlineData("Console.WriteLine(ConfigurationOptions.Parse(muxer.Configuration).ToString(false));")] // what we suggest
    [InlineData("Console.WriteLine(options == null);")]
    // round-trips
    [InlineData("await ConnectionMultiplexer.ConnectAsync(options.ToString());")]
    [InlineData("ConnectionMultiplexer.Connect(muxer.Configuration);")]
    [InlineData("_ = ConfigurationOptions.Parse(options.ToString());")]
    [InlineData("_ = ConfigurationOptions.Parse(options?.ToString() ?? \"\");")]
    // passing things around, without producing text
    [InlineData("Use(options);")]
    [InlineData("var list = new List<object> { options };")]
    [InlineData("Typed(logger, options);")]
    [InlineData("s = muxer.Configuration;")]
    [InlineData("s = nameof(muxer.Configuration);")]
    [InlineData("Console.WriteLine(other.Configuration);")]
    public Task NoTextOutput_IsNotFlagged(string body) => VerifyBodyAsync(body);

    [Fact]
    public Task WithoutTheLibrary_NothingIsFlagged() => VerifyWithoutLibraryAsync(
        """
        class ConfigurationOptions { public string Configuration => ""; }
        class C { string M(ConfigurationOptions options) => $"{options} {options.Configuration} {options.ToString()}"; }
        """);
}

/// <summary>
/// SER309 is broader within the library, so these compile stand-ins for the library's types in an assembly of the
/// same name, rather than referencing the real one.
/// </summary>
public class SER309WithinTheLibrary
{
    private static Task VerifyAsync(string body, int expected = 0)
    {
        var test = new CSharpAnalyzerTest<ConfigurationTextAnalyzer, DefaultVerifier>
        {
            TestCode = $$"""
                using System.Text;
                namespace StackExchange.Redis
                {
                    public sealed class ConfigurationOptions
                    {
                        public override string ToString() => ToString(true);
                        public string ToString(bool includePassword) => "";
                        public static ConfigurationOptions Parse(string configuration) => new ConfigurationOptions();
                    }
                    public interface IConnectionMultiplexer { string Configuration { get; } }
                    public class ConnectionMultiplexer : IConnectionMultiplexer
                    {
                        public string Configuration => "";
                        public ConfigurationOptions RawConfig { get; } = new ConfigurationOptions();
                    }
                    class C
                    {
                        static void Use(object value) { }
                        static void Typed(ConfigurationOptions value) { }
                        void M(ConfigurationOptions options, ConnectionMultiplexer muxer, IConnectionMultiplexer imuxer, StringBuilder sb)
                        {
                            {{body}}
                        }
                    }
                }
                """,
        };
        TestSetup.Configure(test, referenceLibrary: false, minServerVersion: null);
        test.SolutionTransforms.Add((solution, id) => solution.WithProjectAssemblyName(id, "StackExchange.Redis"));
        test.ExpectedDiagnostics.AddRange(Enumerable.Range(0, expected).Select(i =>
            new DiagnosticResult("SER309", DiagnosticSeverity.Warning).WithLocation(i)));
        return test.RunAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("_ = {|#0:options.ToString()|};")]
    [InlineData("_ = $\"{{|#0:options|}}\";")]
    [InlineData("_ = \"cfg: \" + {|#0:options|};")]
    [InlineData("_ = string.Format(\"{0}\", {|#0:options|});")]
    [InlineData("sb.Append($\"{{|#0:options|}}\");")]
    [InlineData("Use({|#0:muxer.RawConfig|});")] // not flagged for consumers
    [InlineData("_ = {|#0:muxer.Configuration|};")] // likewise
    [InlineData("_ = {|#0:imuxer.Configuration|};")]
    public Task AnyUse_IsFlagged(string body) => VerifyAsync(body, expected: 1);

    [Theory]
    [InlineData("_ = options.ToString(false);")]
    [InlineData("_ = options.ToString(includePassword: true);")]
    [InlineData("_ = options == null || options != muxer.RawConfig || options is null;")]
    [InlineData("_ = ReferenceEquals(options, muxer.RawConfig);")]
    [InlineData("Typed(options);")]
    [InlineData("_ = ConfigurationOptions.Parse(muxer.Configuration);")]
    [InlineData("_ = nameof(muxer.Configuration);")]
    public Task NoText_IsNotFlagged(string body) => VerifyAsync(body);
}
