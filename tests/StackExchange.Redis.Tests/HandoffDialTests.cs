using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using StackExchange.Redis.Server;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// A <c>MOVING</c> that names a successor must change where the replacement connection is <i>dialled</i> (#3456).
/// </summary>
/// <remarks>
/// The in-process transport routes by endpoint, not by socket address, so it cannot see this: these tests put the
/// in-process server behind two real loopback listeners and connect without a tunnel, so the only way to reach the
/// second listener is to dial it.
/// </remarks>
public class HandoffDialTests(ITestOutputHelper log)
{
    [Fact]
    public async Task MovingDialsTheNamedSuccessorThenFallsBack()
    {
        var configured = new IPEndPoint(IPAddress.Loopback, TcpForwarder.GetFreePort());
        var successor = new IPEndPoint(IPAddress.Loopback, TcpForwarder.GetFreePort());

        using var server = new InProcessTestServer(log, endpoint: configured);
        using var frontA = new LoopbackFront(server, configured);
        using var frontB = new LoopbackFront(server, successor);

        var config = server.GetClientConfig(defaultOnly: true);
        config.Tunnel = null; // real sockets: the point of the test
        config.Protocol = RedisProtocol.Resp3; // a MOVING is a push frame
        config.MaintenanceNotifications = MaintenanceNotificationMode.Enabled;
        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
        await conn.GetDatabase().PingAsync();

        Assert.True(frontA.Accepted > 0, "the configured endpoint should have been dialled");
        Assert.Equal(0, frontB.Accepted);

        var endpoint = ((IInternalConnectionMultiplexer)conn).GetServerEndPoint(configured);
        server.SendMoving(null, timeSeconds: 6, newEndpoint: successor, sequenceId: 0);

        // the replacement goes to the successor, not back to the node being retired...
        Assert.True(
            await Poll.UntilAsync(() => frontB.Accepted > 0, timeoutMilliseconds: 20_000),
            $"the handoff should dial the named successor; target={endpoint.HandoffTarget?.ToString() ?? "(none)"}, recycles={endpoint.HandoffRecycles}");
        log.WriteLine($"accepted: configured={frontA.Accepted}, successor={frontB.Accepted}");

        // ...under the same logical endpoint: the successor is a socket target, not a new server
        Assert.Equal(configured, Assert.Single(conn.GetEndPoints()));
        await conn.GetDatabase().PingAsync();

        // Once the window is over, the target expires and a reconnect resolves the configured endpoint again:
        // otherwise a successor that later goes away would pin this endpoint to a dead address for good.
        Assert.True(
            await Poll.UntilAsync(() => endpoint.HandoffTarget is null, timeoutMilliseconds: 20_000),
            "the handoff target should expire with its window");
        var beforeFallback = frontA.Accepted;
        frontB.DropAll();
        Assert.True(
            await Poll.UntilAsync(() => frontA.Accepted > beforeFallback, timeoutMilliseconds: 20_000),
            "after the window, a reconnect should dial the configured endpoint again");
        await conn.GetDatabase().PingAsync();
    }

    /// <summary>Accepts real loopback connections and serves each from the in-process server's default node.</summary>
    private sealed class LoopbackFront : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly InProcessTestServer _server;
        private readonly List<Socket> _sockets = [];
        private int _accepted;

        public LoopbackFront(InProcessTestServer server, IPEndPoint endpoint)
        {
            _server = server;
            _listener = new TcpListener(endpoint);
            _listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Accepted => Volatile.Read(ref _accepted);

        private async Task AcceptLoopAsync()
        {
            while (true)
            {
                Socket socket;
                try
                {
                    socket = await _listener.AcceptSocketAsync().ConfigureAwait(false);
                }
                catch
                {
                    return; // stopped
                }
                socket.NoDelay = true;
                lock (_sockets) _sockets.Add(socket);
                Interlocked.Increment(ref _accepted);
                _server.TryGetNode(_server.DefaultEndPoint, out var node);
                var stream = new NetworkStream(socket, ownsSocket: true);
                var pipe = new StreamPipe(PipeReader.Create(stream), PipeWriter.Create(stream));
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _server.RunClientAsync(pipe, node: node).ConfigureAwait(false);
                    }
                    catch
                    {
                        // a dropped connection ends its client; nothing to report
                    }
                    finally
                    {
                        socket.Dispose();
                    }
                });
            }
        }

        /// <summary>Closes every connection this front has accepted, as a node going away would.</summary>
        public void DropAll()
        {
            lock (_sockets)
            {
                foreach (var socket in _sockets)
                {
                    try
                    {
                        socket.Shutdown(SocketShutdown.Both);
                    }
                    catch
                    {
                        // already gone
                    }
                    socket.Dispose();
                }
                _sockets.Clear();
            }
        }

        public void Dispose()
        {
            _listener.Stop();
            DropAll();
        }

        private sealed class StreamPipe(PipeReader input, PipeWriter output) : IDuplexPipe
        {
            public PipeReader Input => input;
            public PipeWriter Output => output;
        }
    }
}
