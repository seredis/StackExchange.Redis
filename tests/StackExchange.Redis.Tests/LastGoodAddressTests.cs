using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis.Configuration;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// #2894: a host name whose lookup is slow or failing - a first DNS server that does not answer - must not stop the
/// client reconnecting to the address it was connected to a moment ago. Each test uses its own host name, since
/// both the test resolvers and the remembered addresses are process-wide.
/// </summary>
public class LastGoodAddressTests(ITestOutputHelper output) : TestBase(output)
{
    private static readonly IPAddress Remembered = IPAddress.Parse("192.0.2.1");
    private static readonly IPAddress Moved = IPAddress.Parse("192.0.2.2");

    private static DnsEndPoint Name(string test) => new($"{test}.lastgood.example", 6379);

    private static DnsEndPoint Remember(string test)
    {
        var name = Name(test);
        RespTransportFactory.LastGoodAddresses[RespTransportFactory.LastGoodKey(name)] = Remembered;
        return name;
    }

    private static IDisposable Resolve(DnsEndPoint name, Func<CancellationToken, Task<IPAddress[]>> resolver)
    {
        RespTransportFactory.TestResolvers[name.Host] = resolver;
        return new Undo(() =>
        {
            RespTransportFactory.TestResolvers.TryRemove(name.Host, out _);
            RespTransportFactory.LastGoodAddresses.TryRemove(RespTransportFactory.LastGoodKey(name), out _);
        });
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    [Fact]
    public async Task AnAnswerInTimeWinsSoAMoveIsFollowed()
    {
        var name = Remember(nameof(AnAnswerInTimeWinsSoAMoveIsFollowed));
        using var _ = Resolve(name, _ => Task.FromResult(new[] { Moved }));

        Assert.Equal([Moved], await RespTransportFactory.ResolveAsync(name, 5000, null, CancellationToken.None));
    }

    [Fact]
    public async Task ASlowLookupFallsBackAtHalfTheConnectTimeout()
    {
        var name = Remember(nameof(ASlowLookupFallsBackAtHalfTheConnectTimeout));
        using var _ = Resolve(name, ct => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => new[] { Moved }));

        var timer = Stopwatch.StartNew();
        Assert.Equal([Remembered], await RespTransportFactory.ResolveAsync(name, 1000, null, CancellationToken.None));
        Assert.InRange(timer.ElapsedMilliseconds, 400, 3000);
    }

    [Fact]
    public async Task AFailedLookupFallsBackAtOnce()
    {
        var name = Remember(nameof(AFailedLookupFallsBackAtOnce));
        using var _ = Resolve(name, _ => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.TryAgain)));

        var timer = Stopwatch.StartNew();
        Assert.Equal([Remembered], await RespTransportFactory.ResolveAsync(name, 10000, null, CancellationToken.None));
        Assert.True(timer.ElapsedMilliseconds < 2000, $"took {timer.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task AnEmptyAnswerFallsBack()
    {
        var name = Remember(nameof(AnEmptyAnswerFallsBack));
        using var _ = Resolve(name, _ => Task.FromResult(Array.Empty<IPAddress>()));

        Assert.Equal([Remembered], await RespTransportFactory.ResolveAsync(name, 5000, null, CancellationToken.None));
    }

    [Fact]
    public async Task AFirstConnectionHasNothingToFallBackTo()
    {
        var name = Name(nameof(AFirstConnectionHasNothingToFallBackTo));
        using var _ = Resolve(name, _ => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)));

        await Assert.ThrowsAsync<SocketException>(() => RespTransportFactory.ResolveAsync(name, 5000, null, CancellationToken.None));
    }

    // both shapes of lookup: one that throws when cancelled (as Dns does), and one that completes with an answer at
    // the moment of cancellation; either way the attempt reports cancellation, never the answer or the fallback
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelledAttemptIsCancelledNotFallenBack(bool lookupThrows)
    {
        var name = Remember(nameof(ACancelledAttemptIsCancelledNotFallenBack) + lookupThrows);
        using var _ = Resolve(name, lookupThrows
            ? async ct => { await Task.Delay(Timeout.Infinite, ct); return [Moved]; }
            : ct => Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => new[] { Moved }, TaskScheduler.Default));
        for (int i = 0; i < 20; i++)
        {
            using var cts = new CancellationTokenSource(10);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RespTransportFactory.ResolveAsync(name, 10000, null, cts.Token));
        }
    }

    // end to end, against the real server: connected by name, then the name goes dark and the connection drops
    [Fact]
    public async Task ReconnectsWhenTheNameStopsResolving()
    {
        var name = new DnsEndPoint(nameof(ReconnectsWhenTheNameStopsResolving) + ".lastgood.example", TestConfig.Current.PrimaryPort);
        var dark = 0;
        using var _ = Resolve(name, ct => Volatile.Read(ref dark) == 0
            ? Task.FromResult(new[] { IPAddress.Loopback })
            : Task.Delay(Timeout.Infinite, ct).ContinueWith(_ => Array.Empty<IPAddress>())); // a lookup that never answers

        var config = new ConfigurationOptions { EndPoints = { name }, ConnectTimeout = 2000, AbortOnConnectFail = false, AllowAdmin = true };
        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
        Assert.SkipUnless(conn.IsConnected, "no server at " + TestConfig.Current.PrimaryServerAndPort);
        var db = conn.GetDatabase();
        RedisKey key = Me();
        await db.StringSetAsync(key, "before");

        Volatile.Write(ref dark, 1);
        conn.GetServerSnapshot()[0].SimulateConnectionFailure(SimulatedFailureType.All);

        var timer = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await db.StringSetAsync(key, "after");
                break;
            }
            catch (RedisConnectionException) when (timer.Elapsed < TimeSpan.FromSeconds(15))
            {
                await Task.Delay(100);
            }
        }
        Log($"reconnected after {timer.ElapsedMilliseconds}ms with the name unresolvable");
        Assert.Equal("after", await db.StringGetAsync(key));
    }
}
