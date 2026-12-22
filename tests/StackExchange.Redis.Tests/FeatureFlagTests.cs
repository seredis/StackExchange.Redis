using System.Net;
using System.Runtime.InteropServices;
using StackExchange.Redis.KeyspaceIsolation;
using Xunit;

namespace StackExchange.Redis.Tests;

[Collection(NonParallelCollection.Name)]
public class FeatureFlagTests
{
    [Fact]
    public void UnknownFlagToggle()
    {
        Assert.False(ConnectionMultiplexer.GetFeatureFlag("nope"));
        ConnectionMultiplexer.SetFeatureFlag("nope", true);
        Assert.False(ConnectionMultiplexer.GetFeatureFlag("nope"));
    }

    [Fact]
    public void KnownFlagToggle()
    {
        Assert.False(ConnectionMultiplexer.GetFeatureFlag("preventthreadtheft"));
        ConnectionMultiplexer.SetFeatureFlag("preventthreadtheft", true);
        Assert.True(ConnectionMultiplexer.GetFeatureFlag("preventthreadtheft"));
        ConnectionMultiplexer.SetFeatureFlag("preventthreadtheft", false);
        Assert.False(ConnectionMultiplexer.GetFeatureFlag("preventthreadtheft"));
    }

    [Fact]
    public void InlineSendsIsOnByDefault()
    {
        // the environment overrides the default (SEREDIS_INLINESENDS=0 turns it off), so only assert without it
        if (System.Environment.GetEnvironmentVariable("SEREDIS_INLINESENDS") is not null) return;
        Assert.True(ConnectionMultiplexer.GetFeatureFlag("inlinesends"));
    }

    [Fact]
    public void LargeReceiveBufferIsOnByDefaultOnlyOnWindows()
    {
        // as above: the environment overrides the default
        if (System.Environment.GetEnvironmentVariable("SEREDIS_LARGERECEIVEBUFFER") is not null) return;
        Assert.Equal(RuntimeInformation.IsOSPlatform(OSPlatform.Windows), ConnectionMultiplexer.GetFeatureFlag("largereceivebuffer"));
    }

    [Fact]
    public void ANumberEnablesAFlagWithAValue()
    {
        var before = ConnectionMultiplexer.GetFeatureFlag("largereceivebuffer");
        try
        {
            ConnectionMultiplexer.SetFeatureFlag("LargeReceiveBuffer", 4L * 1024 * 1024);
            Assert.True(ConnectionMultiplexer.GetFeatureFlag("largereceivebuffer"));
            Assert.Equal(4 * 1024 * 1024, ConnectionMultiplexer.LargeReceiveBufferSize);

            // on, at the default: the bool overload drops the value
            ConnectionMultiplexer.SetFeatureFlag("LargeReceiveBuffer", true);
            Assert.Equal(ConnectionMultiplexer.LargeReceiveBufferBytes, ConnectionMultiplexer.LargeReceiveBufferSize);

            // negative: no size is set, which is the behaviour without the flag
            ConnectionMultiplexer.SetFeatureFlag("LargeReceiveBuffer", -1L);
            Assert.Equal(0, ConnectionMultiplexer.LargeReceiveBufferSize);
#pragma warning disable CS0618 // SocketManager the type is obsolete for callers; CreateSocket is the live path
            using (var socket = SocketManager.CreateSocket(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 6379), tcpKeepAlive: false))
#pragma warning restore CS0618
            {
                Assert.NotEqual(ConnectionMultiplexer.LargeReceiveBufferBytes, socket.ReceiveBufferSize);
            }

            ConnectionMultiplexer.SetFeatureFlag("LargeReceiveBuffer", 0L);
            Assert.False(ConnectionMultiplexer.GetFeatureFlag("largereceivebuffer"));

            // a flag that takes no value treats any non-zero as enabled
            var theft = ConnectionMultiplexer.GetFeatureFlag("preventthreadtheft");
            ConnectionMultiplexer.SetFeatureFlag("preventthreadtheft", 7L);
            Assert.True(ConnectionMultiplexer.GetFeatureFlag("preventthreadtheft"));
            ConnectionMultiplexer.SetFeatureFlag("preventthreadtheft", theft);
        }
        finally
        {
            ConnectionMultiplexer.SetFeatureFlag("largereceivebuffer", before);
        }
    }

    [Fact]
#pragma warning disable CS0618 // SocketManager the type is obsolete for callers; CreateSocket is the live path
    public void LargeReceiveBufferSizesTcpSockets()
    {
        var before = ConnectionMultiplexer.GetFeatureFlag("largereceivebuffer");
        var endpoint = new IPEndPoint(IPAddress.Loopback, 6379);
        try
        {
            ConnectionMultiplexer.SetFeatureFlag("largereceivebuffer", true);
            using (var socket = SocketManager.CreateSocket(endpoint, tcpKeepAlive: false))
            {
                // Linux doubles what it is given and caps it at net.core.rmem_max, so only Windows reports it exactly
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    Assert.Equal(ConnectionMultiplexer.LargeReceiveBufferBytes, socket.ReceiveBufferSize);
                }
            }

            ConnectionMultiplexer.SetFeatureFlag("largereceivebuffer", false);
            using (var socket = SocketManager.CreateSocket(endpoint, tcpKeepAlive: false))
            {
                Assert.NotEqual(ConnectionMultiplexer.LargeReceiveBufferBytes, socket.ReceiveBufferSize);
            }
        }
        finally
        {
            ConnectionMultiplexer.SetFeatureFlag("largereceivebuffer", before);
        }
    }
#pragma warning restore CS0618

    [Fact]
    public void KeyPrefixChannelsRestoresTheLegacyPublishPrefix()
    {
        var before = ConnectionMultiplexer.GetFeatureFlag("keyprefixchannels");
        try
        {
            static string[] PublishThrough(bool flag)
            {
                ConnectionMultiplexer.SetFeatureFlag("KeyPrefixChannels", flag);
                var executor = new FakeExecutor(":0\r\n");
                IDatabase db = new RedisDatabase(new RespDatabaseContext(new RespContext().WithExecutor(executor)), null!, null);
                db.WithKeyPrefix("p:").Publish(RedisChannel.Literal("ch"), "msg");
                return executor.Sent.ToArray();
            }

            Assert.Equal(["*3|$7|PUBLISH|$2|ch|$3|msg|"], PublishThrough(false));
            Assert.Equal(["*3|$7|PUBLISH|$4|p:ch|$3|msg|"], PublishThrough(true));
        }
        finally
        {
            ConnectionMultiplexer.SetFeatureFlag("KeyPrefixChannels", before);
        }
    }
}
