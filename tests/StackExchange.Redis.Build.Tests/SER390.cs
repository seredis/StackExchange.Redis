using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp.Testing;
using Microsoft.CodeAnalysis.Testing;
using Xunit;

namespace StackExchange.Redis.Build.Tests;

/// <summary>
/// SER390 only applies to the library itself, so these compile stand-ins for the library's types in an assembly
/// of the same name, rather than referencing the real one.
/// </summary>
public class SER390
{
    private static Task VerifyAsync(string body, string assemblyName = "StackExchange.Redis", int expected = 0)
    {
        var test = new CSharpAnalyzerTest<ConfigurationTextAnalyzer, DefaultVerifier>
        {
            TestCode = $$"""
                using System;
                using System.Text;
                namespace StackExchange.Redis
                {
                    public sealed class ConfigurationOptions
                    {
                        public override string ToString() => ToString(true);
                        public string ToString(bool includePassword) => "";
                    }
                    public interface IConnectionMultiplexer { string Configuration { get; } }
                    public class ConnectionMultiplexer : IConnectionMultiplexer
                    {
                        public string Configuration => "";
                        public ConfigurationOptions RawConfig { get; } = new ConfigurationOptions();
                    }
                    public class Unrelated { public string Configuration => ""; }
                    class C
                    {
                        static void Log(string message, params object[] args) { }
                        static void Use(object value) { }
                        static void Typed(ConfigurationOptions value) { }
                        void M(ConfigurationOptions options, ConnectionMultiplexer muxer, IConnectionMultiplexer imuxer, Unrelated other, StringBuilder sb)
                        {
                            {{body}}
                        }
                    }
                }
                """,
        };
        TestSetup.Configure(test, referenceLibrary: false, minServerVersion: null);
        test.SolutionTransforms.Add((solution, id) => solution.WithProjectAssemblyName(id, assemblyName));
        test.ExpectedDiagnostics.AddRange(Enumerable.Range(0, expected).Select(i =>
            new DiagnosticResult("SER390", Microsoft.CodeAnalysis.DiagnosticSeverity.Warning).WithLocation(i)));
        return test.RunAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("_ = {|#0:options.ToString()|};")]
    [InlineData("_ = options?{|#0:.ToString()|};")]
    [InlineData("_ = $\"cfg: {|#0:{options}|}\";")]
    [InlineData("_ = \"cfg: \" + {|#0:options|};")]
    [InlineData("_ = string.Format(\"{0}\", {|#0:options|});")]
    [InlineData("Log(\"{Config}\", {|#0:options|});")]
    [InlineData("Use({|#0:muxer.RawConfig|});")]
    [InlineData("sb.Append({|#0:options|});")]
    [InlineData("sb.Append($\"cfg: {|#0:{options}|}\");")]
    [InlineData("_ = {|#0:muxer.Configuration|};")]
    [InlineData("_ = {|#0:imuxer.Configuration|};")]
    public Task PasswordText_IsFlagged(string body) => VerifyAsync(body, expected: 1);

    [Theory]
    [InlineData("_ = options.ToString(false);")]
    [InlineData("_ = options.ToString(includePassword: true);")] // explicit, so deliberate
    [InlineData("_ = $\"cfg: {options.ToString(false)}\";")]
    [InlineData("_ = options == null || options != muxer.RawConfig || options is null;")]
    [InlineData("_ = ReferenceEquals(options, muxer.RawConfig);")]
    [InlineData("Typed(options);")]
    [InlineData("_ = nameof(muxer.Configuration);")]
    [InlineData("_ = other.Configuration;")]
    public Task NoPasswordText_IsNotFlagged(string body) => VerifyAsync(body);

    [Fact]
    // the analyzer ships to consumers, who can do what they like with their own configuration
    public Task OtherAssemblies_AreNotFlagged()
        => VerifyAsync("_ = options.ToString() + options + muxer.Configuration;", assemblyName: "SomeConsumer");
}
