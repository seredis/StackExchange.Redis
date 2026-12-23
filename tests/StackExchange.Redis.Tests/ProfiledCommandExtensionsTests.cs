using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using StackExchange.Redis.KeyspaceIsolation;
using StackExchange.Redis.Profiling;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// The supported way to read what a profiled command was asked to do (#1448, #2897), so that tracing does not have to
/// reach into private fields by reflection.
/// </summary>
public class ProfiledCommandExtensionsTests(ITestOutputHelper log)
{
    [Fact]
    public async Task KeysCommandsAndChannelsAreReported()
    {
        using var server = new InProcessTestServer(log);
        await using var conn = await ConnectionMultiplexer.ConnectAsync(server.GetClientConfig());
        var db = conn.GetDatabase();
        var session = new ProfilingSession();
        conn.RegisterProfiler(() => session);

        await db.StringSetAsync("ext:key", "value");
        await db.WithKeyPrefix("p:").StringGetAsync("prefixed");
        await conn.GetSubscriber().PublishAsync(RedisChannel.Literal("news"), "hello");
        await db.PingAsync();

        var commands = session.FinishProfiling().ToList();
        IProfiledCommand Find(string name) => Assert.Single(commands, c => c.Command == name);

        var set = Find("SET");
        Assert.True(set.TryGetCommandAndKey(out var commandAndKey));
        Assert.Equal("SET ext:key", commandAndKey);
        Assert.True(set.TryGetKey(out var key));
        Assert.Equal("ext:key", (string?)key);
        Assert.False(set.TryGetScript(out _));

        // as sent: the prefix is part of the key on the wire
        Assert.True(Find("GET").TryGetKey(out key));
        Assert.Equal("p:prefixed", (string?)key);

        // a channel is not a key, but it does name the command
        var publish = Find("PUBLISH");
        Assert.False(publish.TryGetKey(out _));
        Assert.True(publish.TryGetCommandAndKey(out commandAndKey));
        Assert.Equal("PUBLISH news", commandAndKey);

        // no key: the command alone
        var ping = Find("PING");
        Assert.False(ping.TryGetKey(out _));
        Assert.True(ping.TryGetCommandAndKey(out commandAndKey));
        Assert.Equal("PING", commandAndKey);
    }

    [Fact]
    public async Task ScriptTextIsReported()
    {
        // a real server: the in-process one has no scripting
        const string Script = "return redis.call('get', KEYS[1])";
        ConnectionMultiplexer conn;
        try
        {
            conn = await ConnectionMultiplexer.ConnectAsync(TestConfig.Current.PrimaryServerAndPort);
        }
        catch (RedisConnectionException ex)
        {
            Assert.Skip($"Unable to connect to server: {ex.Message}");
            throw;
        }

        await using (conn)
        {
            var db = conn.GetDatabase();
            var session = new ProfilingSession();
            conn.RegisterProfiler(() => session);

            await db.StringSetAsync("ext:script", "value");
            await db.ScriptEvaluateAsync(Script, ["ext:script"]);

            var script = Assert.Single(session.FinishProfiling(), c => c.Command.StartsWith("EVAL"));
            Assert.True(script.TryGetScript(out var text));
            Assert.Equal(Script, text);
            Assert.True(script.TryGetKey(out var key));
            Assert.Equal("ext:script", (string?)key);
        }
    }

    [Fact]
    public void ACommandThisLibraryDidNotProfileReportsNothing()
    {
        IProfiledCommand foreign = new Foreign();
        Assert.False(foreign.TryGetCommandAndKey(out _));
        Assert.False(foreign.TryGetKey(out _));
        Assert.False(foreign.TryGetScript(out _));
    }

    private sealed class Foreign : IProfiledCommand
    {
        public System.Net.EndPoint EndPoint => null!;
        public int Db => 0;
        public string Command => "GET";
        public CommandFlags Flags => CommandFlags.None;
        public System.DateTime CommandCreated => default;
        public System.TimeSpan CreationToEnqueued => default;
        public System.TimeSpan EnqueuedToSending => default;
        public System.TimeSpan SentToResponse => default;
        public System.TimeSpan ResponseToCompletion => default;
        public System.TimeSpan ElapsedTime => default;
        public IProfiledCommand? RetransmissionOf => null;
        public RetransmissionReasonType? RetransmissionReason => null;
    }
}
