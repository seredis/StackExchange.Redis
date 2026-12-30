using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using StackExchange.Redis.Tests.Helpers;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// Post-quantum (hybrid ML-KEM) key exchange is chosen by the platform's TLS stack, not by this library: SChannel on
/// Windows and .NET Framework, the system OpenSSL on Linux. These tests record what the platform does, and check that
/// the library does not get in the way. The 6385 test server accepts only TLS 1.3 with the X25519MLKEM768 group, so a
/// handshake that completes there has negotiated a hybrid post-quantum key exchange.
/// </summary>
public class PostQuantumTlsTests(ITestOutputHelper output) : TestBase(output)
{
    [Fact]
    public async Task HybridOnlyServerConnectsWherePlatformOffersHybridKeyExchange()
    {
        var server = TestConfig.Current.SslServer;
        Skip.IfNoConfig(nameof(TestConfig.Config.SslServer), server);
        await SkipUnlessListeningAsync(server!, TestConfig.Current.PostQuantumTlsPort);

        var platform = $"{RuntimeInformation.FrameworkDescription} on {RuntimeInformation.OSDescription}{OpenSslDescription()}";
        Log("Platform: " + platform);

        var config = TlsConfig(TestConfig.Current.PostQuantumTlsServerAndPort);
        try
        {
            await using var conn = await ConnectionMultiplexer.ConnectAsync(config, Writer);
            await conn.GetDatabase().PingAsync();
            Log("Hybrid post-quantum key exchange negotiated");
        }
        catch (RedisConnectionException ex) when (!PlatformShouldOfferHybrid())
        {
            Assert.Skip($"This platform did not negotiate a hybrid post-quantum key exchange ({platform}): {ex.Message}");
        }
    }

    private static ConfigurationOptions TlsConfig(string endpoint)
    {
        var config = new ConfigurationOptions
        {
            EndPoints = { endpoint },
            AbortOnConnectFail = true,
            ConnectRetry = 0,
            ConnectTimeout = 5000,
            Ssl = true,
        };
        // the test certificates are self-signed; what is under test here is the key exchange, not the chain
        config.CertificateValidation += static (_, _, _, _) => true;
        return config;
    }

    private static async Task SkipUnlessListeningAsync(string server, int port)
    {
        try
        {
            using var tcp = new TcpClient();
            var connect = tcp.ConnectAsync(server, port);
            if (await Task.WhenAny(connect, Task.Delay(2000)) != connect) throw new TimeoutException();
            await connect;
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException)
        {
            Assert.Skip($"Nothing listening on {server}:{port}; rebuild the docker test servers");
        }
    }

    // Linux with OpenSSL 3.5 or later offers X25519MLKEM768 by default. Nothing else is known to, so elsewhere a
    // failure is recorded rather than failed.
    private static bool PlatformShouldOfferHybrid()
    {
#if NET
        if (OperatingSystem.IsLinux())
        {
            try
            {
                return System.Security.Cryptography.SafeEvpPKeyHandle.OpenSslVersion >= 0x30500000L;
            }
            catch (PlatformNotSupportedException)
            {
            }
        }
#endif
        return false;
    }

    private static string OpenSslDescription()
    {
#if NET
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var v = System.Security.Cryptography.SafeEvpPKeyHandle.OpenSslVersion;
                return $", OpenSSL {(v >> 28) & 0xF}.{(v >> 20) & 0xFF}.{(v >> 4) & 0xFF}";
            }
            catch (PlatformNotSupportedException)
            {
            }
        }
#endif
        return "";
    }
}
