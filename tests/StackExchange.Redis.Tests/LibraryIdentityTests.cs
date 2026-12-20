using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NSubstitute;
using StackExchange.Redis.Availability;
using StackExchange.Redis.Configuration;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <see cref="RespConnectionExtensions.TryAddLibrary"/> and <see cref="DefaultOptionsProvider.AdditionalLibraries"/>:
/// libraries layered over this one, reported beside it in every connection's <c>lib-name</c> and <c>lib-ver</c>.
/// </summary>
public class LibraryIdentityTests(ITestOutputHelper output) : TestBase(output)
{
    private static readonly string Version = Utils.GetLibVersion();

    private async Task<ConnectionMultiplexer> ConnectAsync(string configuration, DefaultOptionsProvider? defaults = null, bool setClientLibrary = true)
    {
        var options = ConfigurationOptions.Parse(configuration);
        options.AllowAdmin = true;
        options.ClientName = "lib-" + Guid.NewGuid().ToString("N");
        options.SetClientLibrary = setClientLibrary;
        if (defaults is not null) options.Defaults = defaults;
        var conn = await ConnectionMultiplexer.ConnectAsync(options, Writer);
        ThrowIfBelowMinVersion(conn, RedisFeatures.v7_2_0_rc1); // CLIENT SETINFO
        return conn;
    }

    // every connection this multiplexer has, on every server, with what it reports
    private static async Task<List<ClientInfo>> OursAsync(ConnectionMultiplexer conn)
    {
        var ours = new List<ClientInfo>();
        foreach (var endpoint in conn.GetEndPoints())
        {
            var server = conn.GetServer(endpoint);
            if (!server.IsConnected) continue;
            ours.AddRange((await server.ClientListAsync()).Where(c => c.Name == conn.ClientName));
        }
        return ours;
    }

    private static async Task ReportsAsync(ConnectionMultiplexer conn, string? name, string? version, int atLeast = 1)
    {
        // the retro-fix is fire-and-forget on each connection, and CLIENT LIST may go out on another: poll
        List<ClientInfo> ours = [];
        await UntilAsync(async () =>
        {
            ours = await OursAsync(conn);
            return ours.Count >= atLeast && ours.All(c => c.LibraryName == name && c.LibraryVersion == version);
        });
        Assert.True(ours.Count >= atLeast, $"only {ours.Count} connections");
        Assert.All(ours, c => Assert.Equal(name, c.LibraryName));
        Assert.All(ours, c => Assert.Equal(version, c.LibraryVersion));
    }

    private static async Task UntilAsync(Func<Task<bool>> predicate)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until && !await predicate()) await Task.Delay(25);
    }

    [Fact]
    public async Task LibrariesAreListedBesideThisOne()
    {
        await using var conn = await ConnectAsync(GetConfiguration());
        await conn.GetDatabase().PingAsync();
        await conn.GetSubscriber().SubscribeAsync(RedisChannel.Literal(Me()), (_, _) => { }); // the subscription connection too
        await ReportsAsync(conn, "SE.Redis", Version);

        Assert.True(conn.TryAddLibrary("Zeta", "2.0"));
        Assert.True(conn.TryAddLibrary("Alpha", "1.5"));
        await ReportsAsync(conn, "SE.Redis/Alpha/Zeta", $"{Version}/1.5/2.0", atLeast: 2);

        // the first version given is kept; a repeat is not a change
        Assert.True(conn.TryAddLibrary("Alpha", "9.9"));
        conn.AddLibraryNameSuffix("dc");
        await ReportsAsync(conn, "SE.Redis/Alpha/Zeta-dc", $"{Version}/1.5/2.0", atLeast: 2);

        // '/' separates them, so it cannot appear inside one; a name with nothing left is refused
        Assert.True(conn.TryAddLibrary("Nested/Lib", "3/4"));
        Assert.False(conn.TryAddLibrary("  ", "1"));
        await ReportsAsync(conn, "SE.Redis/Alpha/Nested-Lib/Zeta-dc", $"{Version}/1.5/3-4/2.0", atLeast: 2);
    }

    [Fact]
    public async Task AReconnectReportsThemAgain()
    {
        await using var conn = await ConnectAsync(GetConfiguration());
        Assert.True(conn.TryAddLibrary("Lib", "1.0"));
        var server = GetAnyPrimary(conn);
        await server.PingAsync();
        await ReportsAsync(conn, "SE.Redis/Lib", $"{Version}/1.0");

        var before = (await OursAsync(conn)).Select(c => c.Id).ToHashSet();
        foreach (var id in before) await server.ClientKillAsync(id, skipMe: false);
        await UntilAsync(async () =>
        {
            try
            {
                await server.PingAsync();
                return (await OursAsync(conn)).Any(c => !before.Contains(c.Id));
            }
            catch (RedisException)
            {
                return false;
            }
        });
        await ReportsAsync(conn, "SE.Redis/Lib", $"{Version}/1.0");
    }

    public sealed class LayeredProvider : DefaultOptionsProvider
    {
        public override IEnumerable<KeyValuePair<string, string>> AdditionalLibraries
            => [.. base.AdditionalLibraries, new("Provided", "7.1")];
    }

    // a provider's libraries are there from the first handshake: no call, no retro-fix
    [Fact]
    public async Task AProviderReportsItsLibraries()
    {
        await using var conn = await ConnectAsync(GetConfiguration(), new LayeredProvider());
        await conn.GetDatabase().PingAsync();
        var ours = await OursAsync(conn);
        Assert.NotEmpty(ours);
        Assert.All(ours, c => Assert.Equal("SE.Redis/Provided", c.LibraryName));
        Assert.All(ours, c => Assert.Equal($"{Version}/7.1", c.LibraryVersion));

        Assert.True(conn.TryAddLibrary("Later", "1"));
        await ReportsAsync(conn, "SE.Redis/Later/Provided", $"{Version}/1/7.1");
    }

    // as in 3.x: SetClientLibrary off sends neither the name nor the version, and nothing added changes that
    [Fact]
    public async Task NothingIsReportedWhenSetClientLibraryIsOff()
    {
        await using var conn = await ConnectAsync(GetConfiguration(), setClientLibrary: false);
        await conn.GetDatabase().PingAsync();
        Assert.True(conn.TryAddLibrary("Lib", "1.0"));
        var ours = await OursAsync(conn);
        Assert.NotEmpty(ours);
        Assert.All(ours, c => Assert.True(string.IsNullOrEmpty(c.LibraryName), c.LibraryName));
        Assert.All(ours, c => Assert.True(string.IsNullOrEmpty(c.LibraryVersion), c.LibraryVersion));
    }

    [Fact]
    public async Task EveryClusterNodeIsTold()
    {
        await using var conn = await ConnectAsync(TestConfig.Current.ClusterServersAndPorts);
        foreach (var endpoint in conn.GetEndPoints()) await conn.GetServer(endpoint).PingAsync();
        Assert.True(conn.TryAddLibrary("Lib", "1.0"));
        await ReportsAsync(conn, "SE.Redis/Lib", $"{Version}/1.0", atLeast: conn.GetEndPoints().Length);
    }

    // a connection group tells every member, and replays what it was told to a member added later
    [Fact]
    public async Task AGroupTellsMembersAddedLater()
    {
        using var server0 = new InProcessTestServer(Output);
        using var server1 = new InProcessTestServer(Output);
        var m0 = new ConnectionGroupMember(server0.GetClientConfig(), "m0");
        await using var group = await ConnectionMultiplexer.ConnectGroupAsync([m0]);

        Assert.True(group.TryAddLibrary("Lib", "1.0"));
        group.AddLibraryNameSuffix("dc");
        Assert.True(group.TryAddLibrary("Lib", "2.0")); // a repeat: true, and the first version stays

        var m1 = new ConnectionGroupMember(server1.GetClientConfig(), "m1");
        await group.AddAsync(m1);

        foreach (var member in new[] { m0, m1 })
        {
            var muxer = (ConnectionMultiplexer)member.Multiplexer;
            Assert.Equal("SE.Redis/Lib-dc", muxer.GetFullLibraryName());
            Assert.Equal($"{Version}/1.0", muxer.GetFullLibraryVersion());
        }
    }

    // a multiplexer this library did not make cannot report one, and says so rather than throwing
    [Fact]
    public void AnotherImplementationSaysNo()
    {
        var other = Substitute.For<IConnectionMultiplexer>();
        Assert.False(other.TryAddLibrary("Lib", "1.0"));
        Assert.Throws<ArgumentNullException>(() => ((IConnectionMultiplexer)null!).TryAddLibrary("Lib", "1.0"));
    }
}
