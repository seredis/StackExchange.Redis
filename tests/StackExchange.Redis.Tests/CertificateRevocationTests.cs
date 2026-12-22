using System;
using System.Collections.Generic;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// #1705: <see cref="ConfigurationOptions.CheckCertificateRevocation"/> was only ever applied when
/// <see cref="ConfigurationOptions.SslProtocols"/> was also set. Left unset, that is still the behaviour (no
/// surprises); set explicitly, it now applies either way.
/// </summary>
public class CertificateRevocationTests(ITestOutputHelper output, SSLTests.SSLServerFixture fixture)
    : TestBase(output), IClassFixture<SSLTests.SSLServerFixture>
{
    [Theory]
    [InlineData(null, null, false, false)] // the default: no SslProtocols, so the one-argument handshake, no check - as ever
    [InlineData(null, false, false, false)] // explicitly off: the same
    [InlineData(null, true, true, true)] // explicitly on: now honoured, with the platform's protocols
    [InlineData(SslProtocols.Tls12, null, true, true)] // SslProtocols set: checked by default, as every version has
    [InlineData(SslProtocols.Tls12, false, true, false)]
    [InlineData(SslProtocols.Tls12, true, true, true)]
    public void WhichHandshake(SslProtocols? protocols, bool? revocation, bool usesProtocolOverload, bool checksRevocation)
    {
        var config = new ConfigurationOptions { EndPoints = { "localhost" }, SslProtocols = protocols };
        if (revocation is { } set) config.CheckCertificateRevocation = set;

        Assert.Equal(usesProtocolOverload, ExtensionMethods.TryGetProtocols(config, out var chosen));
        if (usesProtocolOverload)
        {
            Assert.Equal(protocols ?? SslProtocols.None, chosen);
            Assert.Equal(checksRevocation, config.CheckCertificateRevocation);
        }

        // and it survives the configuration string, which is how most people set it
        var parsed = ConfigurationOptions.Parse(config.ToString());
        Assert.Equal(usesProtocolOverload, ExtensionMethods.TryGetProtocols(parsed, out _));
        Assert.Equal(usesProtocolOverload, ExtensionMethods.TryGetProtocols(config.Clone(), out _));
    }

    [Fact]
    public void ExplicitTrueFromTheConfigurationString()
        => Assert.True(ExtensionMethods.TryGetProtocols(ConfigurationOptions.Parse("localhost,checkCertificateRevocation=true"), out _));

    // Against the TLS test server, whose certificate publishes no revocation endpoint: a handshake that checks
    // revocation hands the validation callback a chain saying it could not find out; one that does not, does not.
    [Theory]
    [InlineData(null, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task RevocationIsCheckedOnlyWhenAsked(bool? revocation, bool expectChecked)
    {
        fixture.SkipIfNoServer();

        var statuses = new List<X509ChainStatusFlags>();
        var config = new ConfigurationOptions
        {
            EndPoints = { TestConfig.Current.SslServerAndPort },
            Ssl = true,
            AbortOnConnectFail = false,
            CommandMap = CommandMap.Create(new HashSet<string> { "config", "cluster" }, available: false),
        };
        if (revocation is { } set) config.CheckCertificateRevocation = set;
        config.CertificateValidation += (_, _, chain, _) =>
        {
            lock (statuses)
            {
                foreach (var status in chain?.ChainStatus ?? []) statuses.Add(status.Status);
            }

            return true;
        };

        await using var conn = await ConnectionMultiplexer.ConnectAsync(config, Writer);
        await conn.GetDatabase().PingAsync();

        List<X509ChainStatusFlags> seen;
        lock (statuses) seen = [.. statuses];
        Log("chain status: " + string.Join(", ", seen));

        var revocationReported = seen.Exists(s => (s & (X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation)) != 0);
        Assert.Equal(expectChecked, revocationReported);
    }
}
