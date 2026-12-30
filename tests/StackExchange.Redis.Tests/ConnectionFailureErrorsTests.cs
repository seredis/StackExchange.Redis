using System;
using System.Linq;
using System.Security.Authentication;
using System.Threading.Tasks;
using StackExchange.Redis.Configuration;
using Xunit;

namespace StackExchange.Redis.Tests;

public class ConnectionFailureErrorsTests(ITestOutputHelper output) : TestBase(output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SSLCertificateValidationError(bool isCertValidationSucceeded)
    {
        Skip.IfNoConfig(nameof(TestConfig.Config.AzureCacheServer), TestConfig.Current.AzureCacheServer);
        Skip.IfNoConfig(nameof(TestConfig.Config.AzureCachePassword), TestConfig.Current.AzureCachePassword);

        var options = new ConfigurationOptions();
        options.EndPoints.Add(TestConfig.Current.AzureCacheServer);
        options.Ssl = true;
        options.Password = TestConfig.Current.AzureCachePassword;
        options.CertificateValidation += (sender, cert, chain, errors) => isCertValidationSucceeded;
        options.AbortOnConnectFail = false;

        await using var conn = await ConnectionMultiplexer.ConnectAsync(options);

        await RunBlockingSynchronousWithExtraThreadAsync(InnerScenario).ForAwait();

        void InnerScenario()
        {
            conn.ConnectionFailed += (sender, e) =>
                Assert.Equal(ConnectionFailureType.AuthenticationFailure, e.FailureType);
            if (!isCertValidationSucceeded)
            {
                // Validate that in this case it throws an certificatevalidation exception
                var outer = Assert.Throws<RedisConnectionException>(() => conn.GetDatabase().Ping());
                Assert.Equal(ConnectionFailureType.UnableToResolvePhysicalConnection, outer.FailureType);

                Assert.NotNull(outer.InnerException);
                var inner = Assert.IsType<RedisConnectionException>(outer.InnerException);
                Assert.Equal(ConnectionFailureType.AuthenticationFailure, inner.FailureType);

                Assert.NotNull(inner.InnerException);
                var innerMost = Assert.IsType<AuthenticationException>(inner.InnerException);
                Assert.Equal("The remote certificate is invalid according to the validation procedure.", innerMost.Message);
            }
            else
            {
                conn.GetDatabase().Ping();
            }
        }

        // wait for a second for connectionfailed event to fire
        await Task.Delay(1000).ForAwait();
    }

    // a failed TLS handshake is not a password problem, and the message no longer says to check passwords
    [Fact]
    public async Task ATlsHandshakeFailureIsDescribedAsTls()
    {
        Skip.IfNoConfig(nameof(TestConfig.Config.SslServer), TestConfig.Current.SslServer);
        if (!TestConfig.IsServerRunning(TestConfig.Current.SslServer, TestConfig.Current.SslPort))
        {
            Assert.Skip($"TLS server not running at {TestConfig.Current.SslServerAndPort}");
        }

        var options = new ConfigurationOptions
        {
            EndPoints = { TestConfig.Current.SslServerAndPort },
            Ssl = true,
            AbortOnConnectFail = true,
            ConnectRetry = 0,
        };
        options.CertificateValidation += static (_, _, _, _) => false; // reject the server: a handshake failure

        var ex = await Assert.ThrowsAsync<RedisConnectionException>(async () =>
        {
            await using var conn = await ConnectionMultiplexer.ConnectAsync(options, Writer);
        });
        Log($"Exception ({ex.FailureType}): {ex.Message}");
        Assert.Equal(ConnectionFailureType.AuthenticationFailure, ex.FailureType);
        Assert.StartsWith("It was not possible to connect to the redis server(s). The TLS handshake failed; ", ex.Message);
        Assert.DoesNotContain("password", ex.Message);
    }

    [Fact]
    public async Task AuthenticationFailureError()
    {
        Skip.IfNoConfig(nameof(TestConfig.Config.AzureCacheServer), TestConfig.Current.AzureCacheServer);

        var options = new ConfigurationOptions();
        options.EndPoints.Add(TestConfig.Current.AzureCacheServer);
        options.Ssl = true;
        options.Password = "";
        options.AbortOnConnectFail = false;
        options.CertificateValidation += SSLTests.ShowCertFailures(Writer);

        await using var conn = await ConnectionMultiplexer.ConnectAsync(options);

        await RunBlockingSynchronousWithExtraThreadAsync(InnerScenario).ForAwait();
        void InnerScenario()
        {
            conn.ConnectionFailed += (sender, e) =>
            {
                if (e.FailureType == ConnectionFailureType.SocketFailure) Assert.Skip("socket fail"); // this is OK too
                Assert.Equal(ConnectionFailureType.AuthenticationFailure, e.FailureType);
            };
            var ex = Assert.Throws<RedisConnectionException>(() => conn.GetDatabase().Ping());

            Assert.NotNull(ex.InnerException);
            var rde = Assert.IsType<RedisConnectionException>(ex.InnerException);
            Assert.Equal(CommandStatus.WaitingToBeSent, ex.CommandStatus);
            Assert.Equal(ConnectionFailureType.AuthenticationFailure, rde.FailureType);
            Assert.NotNull(rde.InnerException);
            Assert.Equal("Error: NOAUTH Authentication required. Verify if the Redis password provided is correct.", rde.InnerException.Message);
        }

        // Wait for a second  for connectionfailed event to fire
        await Task.Delay(1000).ForAwait();
    }

    [Fact]
    public async Task SocketFailureError()
    {
        await RunBlockingSynchronousWithExtraThreadAsync(InnerScenario).ForAwait();
        void InnerScenario()
        {
            var options = new ConfigurationOptions();
            options.EndPoints.Add($"{Guid.NewGuid():N}.redis.cache.windows.net");
            options.Ssl = true;
            options.Password = "";
            options.AbortOnConnectFail = false;
            options.ConnectTimeout = 1000;
            options.BacklogPolicy = BacklogPolicy.FailFast;
            var outer = Assert.Throws<RedisConnectionException>(() =>
            {
                using var conn = ConnectionMultiplexer.Connect(options);

                conn.GetDatabase().Ping();
            });
            Assert.Equal(ConnectionFailureType.UnableToResolvePhysicalConnection, outer.FailureType);

            Assert.NotNull(outer.InnerException);
            if (outer.InnerException is RedisConnectionException rce)
            {
                Assert.Equal(ConnectionFailureType.UnableToConnect, rce.FailureType);
            }
            else if (outer.InnerException is AggregateException ae
                && ae.InnerExceptions.Any(e => e is RedisConnectionException rce2
                && rce2.FailureType == ConnectionFailureType.UnableToConnect))
            {
                // fine; at least *one* of them is the one we were hoping to see
            }
            else
            {
                Log(outer.InnerException.ToString());
                if (outer.InnerException is AggregateException inner)
                {
                    foreach (var ex in inner.InnerExceptions)
                    {
                        Log(ex.ToString());
                    }
                }
                Assert.False(true); // force fail
            }
        }
    }

    [Fact]
    public async Task AbortOnConnectFailFalseConnectTimeoutError()
    {
        await RunBlockingSynchronousWithExtraThreadAsync(InnerScenario).ForAwait();
        void InnerScenario()
        {
            Skip.IfNoConfig(nameof(TestConfig.Config.AzureCacheServer), TestConfig.Current.AzureCacheServer);
            Skip.IfNoConfig(nameof(TestConfig.Config.AzureCachePassword), TestConfig.Current.AzureCachePassword);

            var options = new ConfigurationOptions();
            options.EndPoints.Add(TestConfig.Current.AzureCacheServer);
            options.Ssl = true;
            options.ConnectTimeout = 0;
            options.Password = TestConfig.Current.AzureCachePassword;

            using var conn = ConnectionMultiplexer.Connect(options);

            var ex = Assert.Throws<RedisConnectionException>(() => conn.GetDatabase().Ping());
            Assert.Contains("ConnectTimeout", ex.Message);
        }
    }

    // #3075: tools that group errors by message ignore what is in parentheses, so everything that varies
    // between occurrences - the endpoint, the timeout, the connection's name - goes there, and the same
    // failure on two endpoints or two clients reads as one issue
    [Fact]
    public async Task ConnectFailureKeepsTheEndpointInParentheses()
    {
        // not a failed Connect: its wait and the dial's own timeout are the same length, and on Windows a refused
        // loopback dial retries for longer than both, so whether the endpoint's fault is in yet is a race. A
        // command left in the backlog for well past the connect timeout reports it every time.
        await using var conn = await ConnectionMultiplexer.ConnectAsync(
            "127.0.0.1:1,abortConnect=false,connectTimeout=1000,syncTimeout=4000,asyncTimeout=4000", Writer);
        var ex = await Assert.ThrowsAnyAsync<RedisException>(() => conn.GetDatabase().PingAsync());
        Log(ex.Message);
        var inner = Assert.IsType<RedisConnectionException>(ex.InnerException);
        Log(inner.Message);
        Assert.StartsWith("It was not possible to connect to the redis server(s) (endpoint: 127.0.0.1:1). ", inner.Message);
    }

    [Fact]
    public void ConnectFailureKeepsTheConnectionNameInParentheses()
    {
        var ex = ExceptionFactory.UnableToConnect(null!, connectionName: "worker-host-blue");
        Assert.Equal("It was not possible to connect to the redis server(s) (connection: worker-host-blue).", ex.Message);
    }

    [Fact]
    public void TryGetAzureRoleInstanceIdNoThrow()
    {
        Assert.Null(DefaultOptionsProvider.TryGetAzureRoleInstanceIdNoThrow());
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.SimulatedConnectionFailure)]
    public async Task CheckFailureRecovered()
    {
        var options = ConfigurationOptions.Parse(GetConfiguration());
        ConfigureFailureRecovery(options);

        await using var conn = await ConnectionMultiplexer.ConnectAsync(options, Writer);
        await CheckFailureRecoveredAsync(conn);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.SimulatedConnectionFailure)]
    public async Task CheckFailureRecoveredInProcess()
    {
        using var server = new InProcessTestServer(Output);
        var options = server.GetClientConfig();
        ConfigureFailureRecovery(options);

        await using var conn = await ConnectionMultiplexer.ConnectAsync(options, Writer);
        await CheckFailureRecoveredAsync(conn);
    }

    private static void ConfigureFailureRecovery(ConfigurationOptions options)
    {
        options.ConnectTimeout = 10000;
        options.AllowAdmin = true;
        options.AllowSimulateConnectionFailure = true;
        options.Protocol = TestContext.Current.GetProtocol();
        options.KeepAlive = 1;
        options.HeartbeatInterval = TimeSpan.FromSeconds(1);
        options.ReconnectRetryPolicy = new LinearRetry((int)options.HeartbeatInterval.TotalMilliseconds);
    }

    private async Task CheckFailureRecoveredAsync(ConnectionMultiplexer conn)
    {
        try
        {
            await RunBlockingSynchronousWithExtraThreadAsync(InnerScenario).ForAwait();
            void InnerScenario()
            {
                conn.GetDatabase();
                var server = conn.GetServer(conn.GetEndPoints()[0]);
                Assert.SkipUnless(server.CanSimulateConnectionFailure(), "Skipping because server cannot simulate connection failure");

                conn.AllowConnect = false;

                server.SimulateConnectionFailure(SimulatedFailureType.All);

                var lastFailure = ((RedisConnectionException?)conn.GetServerSnapshot()[0].LastException)!.FailureType;
                // Depending on heartbeat races, the last exception will be a socket failure or an internal (follow-up)
                // failure - or, on the core, which simulates the failure by closing the socket, a closure
                Assert.Contains(lastFailure, new[] { ConnectionFailureType.SocketFailure, ConnectionFailureType.InternalFailure, ConnectionFailureType.SocketClosed });

                // should reconnect within 1 keepalive interval
                conn.AllowConnect = true;
            }
            var recoveryTime = await UntilConditionAsync(TimeSpan.FromSeconds(10), () => conn.GetServerSnapshot()[0].LastException is null).ForAwait();
            Log("Connection failure recovered after {0:N0}ms", recoveryTime.TotalMilliseconds);

            Assert.Null(conn.GetServerSnapshot()[0].LastException);
        }
        finally
        {
            ClearAmbientFailures();
        }
    }
}
