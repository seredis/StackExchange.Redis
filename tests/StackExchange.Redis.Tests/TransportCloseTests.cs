using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using RESPite.Transports;
using StackExchange.Redis.Configuration;
using Xunit;

namespace StackExchange.Redis.Tests;

[RunPerProtocol]
public class TransportCloseTests(ITestOutputHelper output)
{
    [Fact]
    public async Task PeerCloseFailsOutstandingCommandsAndRaisesConnectionFailed()
    {
        using var server = new InProcessTestServer(output);
        var tunnel = new StreamTransportTunnel(server.Tunnel);
        var config = server.GetClientConfig(withPubSub: false, defaultOnly: true);
        config.Tunnel = tunnel;

        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
        var failed = new TaskCompletionSource<ConnectionFailedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.ConnectionFailed += (_, e) => failed.TrySetResult(e);

        var db = conn.GetDatabase();
        await db.PingAsync();

        // The next command is written to the transport but never reaches the server, so it is still
        // awaiting its reply when the server closes the connection.
        var transport = tunnel.Interactive!;
        transport.DropWrites();
        var pending = db.PingAsync();
        await transport.Dropped.WaitAsync(TimeSpan.FromSeconds(5));
        transport.CloseAsIfByPeer();

        var ex = await Assert.ThrowsAsync<RedisConnectionException>(() => pending);
        Assert.Equal(ConnectionFailureType.SocketClosed, ex.FailureType);

        var args = await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ConnectionFailureType.SocketClosed, args.FailureType);
    }

    /// <summary>
    /// A write that fails after its command was queued for a reply must take the connection out of use; carrying on
    /// would give every later caller somebody else's reply (#2919).
    /// </summary>
    [Theory]
    [InlineData(typeof(OutOfMemoryException), ConnectionFailureType.InternalFailure)]
    [InlineData(typeof(IOException), ConnectionFailureType.SocketFailure)]
    [InlineData(typeof(EndOfStreamException), ConnectionFailureType.SocketClosed)]
    public async Task AFailedWriteRecyclesTheConnectionRatherThanMisroutingReplies(Type faultType, ConnectionFailureType expected)
    {
        const int Keys = 8;
        using var server = new InProcessTestServer(output);
        var tunnel = new StreamTransportTunnel(server.Tunnel);
        var config = server.GetClientConfig(withPubSub: false, defaultOnly: true);
        config.Tunnel = tunnel;

        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
        var failed = new TaskCompletionSource<ConnectionFailedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.ConnectionFailed += (_, e) => failed.TrySetResult(e);

        var db = conn.GetDatabase();
        for (var i = 0; i < Keys; i++) await db.StringSetAsync("k" + i, "v" + i);

        var first = tunnel.Interactive!;
        var fault = (Exception)Activator.CreateInstance(faultType)!;
        first.FailNextWrite(fault);
        var ex = await Assert.ThrowsAsync<RedisConnectionException>(() => db.StringGetAsync("k0"));
        Assert.Same(fault, ex.GetBaseException());
        Assert.Equal(expected, ex.FailureType);
        Assert.Same(fault, (await failed.Task.WaitAsync(TimeSpan.FromSeconds(5))).Exception?.GetBaseException());

        // failing while it reconnects is fine; the wrong answer is not
        var answered = 0;
        for (var round = 0; round < 10; round++)
        {
            var pending = new Task<RedisValue>[Keys];
            for (var i = 0; i < Keys; i++) pending[i] = db.StringGetAsync("k" + i);
            for (var i = 0; i < Keys; i++)
            {
                RedisValue actual;
                try
                {
                    actual = await pending[i];
                }
                catch (RedisException)
                {
                    continue;
                }

                Assert.Equal("v" + i, (string?)actual);
                answered++;
            }
        }

        Assert.NotEqual(0, answered);
        Assert.NotSame(first, tunnel.Interactive);
    }

    /// <summary>
    /// A read that fails is a connection failure to the caller, whatever the stream threw - as in v3. A cancellation in
    /// particular is not the caller's own.
    /// </summary>
    [Theory]
    [InlineData(typeof(OperationCanceledException), ConnectionFailureType.SocketClosed)]
    [InlineData(typeof(EndOfStreamException), ConnectionFailureType.SocketClosed)]
    [InlineData(typeof(IOException), ConnectionFailureType.SocketFailure)]
    [InlineData(typeof(InvalidOperationException), ConnectionFailureType.InternalFailure)]
    public async Task AFailedReadIsAConnectionFailure(Type faultType, ConnectionFailureType expected)
    {
        using var server = new InProcessTestServer(output);
        var tunnel = new StreamTransportTunnel(server.Tunnel);
        var config = server.GetClientConfig(withPubSub: false, defaultOnly: true);
        config.Tunnel = tunnel;

        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
        var failed = new TaskCompletionSource<ConnectionFailedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.ConnectionFailed += (_, e) => failed.TrySetResult(e);

        var first = tunnel.Interactive!;
        first.DropWrites();
        var pending = conn.GetDatabase().StringGetAsync("key");
        await first.Dropped.WaitAsync(TimeSpan.FromSeconds(5));

        var fault = (Exception)Activator.CreateInstance(faultType)!;
        first.FailRead(fault);
        var ex = await Assert.ThrowsAsync<RedisConnectionException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Same(fault, ex.GetBaseException());
        Assert.Equal(expected, ex.FailureType);
        Assert.Equal(expected, (await failed.Task.WaitAsync(TimeSpan.FromSeconds(5))).FailureType);
    }

    /// <summary>
    /// One lost connection fails many commands, and each is told about itself: its own flags and sent status, which are
    /// what retries are decided on, and its own exception, so that one caller's additions are not seen by another.
    /// </summary>
    [Fact]
    public async Task EachCommandGetsItsOwnExceptionWhenTheConnectionIsLost()
    {
        using var server = new InProcessTestServer(output);
        var tunnel = new StreamTransportTunnel(server.Tunnel);
        var config = server.GetClientConfig(withPubSub: false, defaultOnly: true);
        config.Tunnel = tunnel;

        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
        var db = conn.GetDatabase();
        tunnel.Interactive!.DropWrites();
        var get = db.StringGetAsync("key");
        var incr = db.StringIncrementAsync("key");
        await tunnel.Interactive.Dropped.WaitAsync(TimeSpan.FromSeconds(5));
        tunnel.Interactive.CloseAsIfByPeer();

        var read = await Assert.ThrowsAsync<RedisConnectionException>(() => get.WaitAsync(TimeSpan.FromSeconds(5)));
        var write = await Assert.ThrowsAsync<RedisConnectionException>(() => incr.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotSame(read, write);
        Assert.Equal(read.Message, write.Message);
        Assert.Equal(CommandFlags.CommandRetryReadOnly, read.Flags & CommandFlagsInternal.MaskRetryCategory);
        Assert.Equal(CommandFlags.CommandRetryWriteAccumulating, write.Flags & CommandFlagsInternal.MaskRetryCategory);
        Assert.Equal(CommandStatus.Sent, read.CommandStatus);
        Assert.Equal(CommandStatus.Sent, read.Data["request-sent-status"]);

        read.Data["mine"] = "only mine";
        Assert.False(write.Data.Contains("mine"));
    }

    /// <summary>
    /// A batch or transaction whose write fails part-way: what was already written may have run, nothing after the
    /// failure can have, and every command is told, rather than left waiting for a reply that cannot come (#3282).
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task EveryCommandCompletesWhenTheWriteFailsPartWay(bool transaction, bool queueWhileDisconnected)
    {
        using var server = new InProcessTestServer(output);
        var tunnel = new StreamTransportTunnel(server.Tunnel);
        var config = server.GetClientConfig(withPubSub: false, defaultOnly: true);
        config.Tunnel = tunnel;
        config.BacklogPolicy = queueWhileDisconnected ? BacklogPolicy.Default : BacklogPolicy.FailFast;

        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
        var db = conn.GetDatabase();
        RedisKey key = "counter";
        await db.KeyDeleteAsync(key);

        var first = tunnel.Interactive!;
        IBatch batch = transaction ? db.CreateTransaction() : db.CreateBatch();
        var commands = new Task<long>[4];
        for (var i = 0; i < commands.Length; i++) commands[i] = batch.StringIncrementAsync(key);

        var fault = new OutOfMemoryException("simulated: no buffer");
        first.FailNextWrite(fault, after: 2); // each command is one write
        if (batch is ITransaction tran)
        {
            var ex = await Assert.ThrowsAsync<RedisConnectionException>(() => tran.ExecuteAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Same(fault, ex.GetBaseException());
        }
        else
        {
            batch.Execute();
        }

        var succeeded = 0;
        for (var i = 0; i < commands.Length; i++)
        {
            try
            {
                await commands[i].WaitAsync(TimeSpan.FromSeconds(5)); // a TimeoutException here is the bug
                succeeded++;
                Assert.True(i < 2 && !transaction, $"command {i} was never written, so it cannot have succeeded");
            }
            catch (Exception ex) when (ex is RedisConnectionException || (transaction && ex is OperationCanceledException))
            {
                output.WriteLine($"{i}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // and the client recovers, with nothing having run that could not have
        await UntilReconnected(conn);
        Assert.NotSame(first, tunnel.Interactive);
        Assert.InRange((long)await db.StringGetAsync(key), succeeded, transaction ? 0 : 2);
    }

    [Fact]
    public async Task AConnectTimeoutNamesTheHostPlainly()
    {
        var config = new ConfigurationOptions
        {
            EndPoints = { new DnsEndPoint("redis.example.com", 6379) },
            AbortOnConnectFail = false,
            ConnectTimeout = 100,
            Tunnel = new HangingTunnel(),
        };
        await using var conn = await ConnectionMultiplexer.ConnectAsync(config);
        Exception? fault = null;
        for (var i = 0; i < 100 && fault is null; i++)
        {
            fault = conn.GetServerSnapshot()[0].LastException;
            if (fault is null) await Task.Delay(50);
        }
        Assert.NotNull(fault);
        output.WriteLine(fault.ToString());
        Assert.Contains("redis.example.com:6379", fault.ToString());
        Assert.DoesNotContain("Unspecified/", fault.ToString()); // how a DnsEndPoint describes itself
    }

    private sealed class HangingTunnel : Tunnel
    {
        public override ValueTask<EndPoint?> GetSocketConnectEndpointAsync(EndPoint endpoint, CancellationToken cancellationToken) => default;

        public override async ValueTask<Stream?> BeforeAuthenticateAsync(
            EndPoint endpoint, ConnectionType connectionType, System.Net.Sockets.Socket? socket, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite); // ignores the token, as a stuck connect can
            return null;
        }
    }

    private static async Task UntilReconnected(ConnectionMultiplexer conn)
    {
        for (var i = 0; i < 200 && !conn.IsConnected; i++) await Task.Delay(50);
        Assert.True(conn.IsConnected, "did not reconnect");
    }

    /// <summary>Connects through the in-process server's tunnel, but hands the client a <see cref="DuplexTransport"/>
    /// over that stream instead of the stream itself.</summary>
    private sealed class StreamTransportTunnel(Tunnel inner) : Tunnel
    {
        public StreamTransport? Interactive { get; private set; }

        public override async ValueTask<DuplexTransport?> ConnectTransportAsync(
            EndPoint endpoint, ConnectionType connectionType, TlsOptions tls, CancellationToken cancellationToken)
        {
            var stream = await inner.BeforeAuthenticateAsync(endpoint, connectionType, null, cancellationToken)
                ?? throw new InvalidOperationException($"No in-process node at {endpoint}");
            var transport = new StreamTransport(stream);
            if (connectionType == ConnectionType.Interactive) Interactive = transport;
            return transport;
        }
    }

    /// <summary>A transport over a stream, with two levers for the test: drop what is written, and close the way
    /// a transport does when its peer goes away - <see cref="TransportReceiver.OnClosed"/> with no fault.</summary>
    private sealed class StreamTransport(Stream stream) : DuplexTransport
    {
        private readonly CancellationTokenSource _peerClosed = new();
        private readonly TaskCompletionSource<bool> _dropped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private byte[] _staged = new byte[1024];
        private int _stagedCount, _closed;
        private volatile bool _dropWrites;
        private TransportReceiver? _receiver;

        public Task<bool> Dropped => _dropped.Task;

        public void DropWrites() => _dropWrites = true;

        private Exception? _failNextWrite;

        private int _writesBeforeFailing;

        /// <summary>Fail one write, once this many more have succeeded.</summary>
        public void FailNextWrite(Exception fault, int after = 0)
        {
            Volatile.Write(ref _writesBeforeFailing, after);
            Volatile.Write(ref _failNextWrite, fault);
        }

        public void CloseAsIfByPeer() => _peerClosed.Cancel();

        private Exception? _readFault;

        /// <summary>Close with a fault, as a transport does when reading its stream fails.</summary>
        public void FailRead(Exception fault)
        {
            Volatile.Write(ref _readFault, fault);
            _peerClosed.Cancel();
        }

        public override Memory<byte> GetMemory(int sizeHint = 0)
        {
            if (Volatile.Read(ref _failNextWrite) is { } fault && Interlocked.Decrement(ref _writesBeforeFailing) < 0)
            {
                Volatile.Write(ref _failNextWrite, null);
                throw fault;
            }
            return Reserve(sizeHint).AsMemory(_stagedCount);
        }

        public override void Advance(int count) => _stagedCount += count;

        public override bool Flush()
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                _stagedCount = 0;
                return false;
            }

            if (_stagedCount != 0)
            {
                if (_dropWrites)
                {
                    _dropped.TrySetResult(true);
                }
                else
                {
                    stream.Write(_staged, 0, _stagedCount);
                    stream.Flush();
                }
                _stagedCount = 0;
            }
            return true;
        }

        public override void Start(TransportReceiver receiver)
        {
            _receiver = receiver;
            _ = Task.Run(ReceiveAsync);
        }

        public override ValueTask DisposeAsync()
        {
            _peerClosed.Cancel();
            return default;
        }

        private async Task ReceiveAsync()
        {
            var buffer = new byte[4096];
            Exception? fault = null;
            try
            {
                while (true)
                {
                    int read = await stream.ReadAsync(buffer, 0, buffer.Length, _peerClosed.Token);
                    if (read <= 0 || !_receiver!.OnReceived(new ReadOnlySpan<byte>(buffer, 0, read))) break;
                    _receiver.OnBatchEnd();
                }
            }
            catch (OperationCanceledException) when (_peerClosed.IsCancellationRequested)
            {
                // a clean close, as when the server ends the connection - unless the test asked for a fault
                fault = Volatile.Read(ref _readFault);
            }
            catch (Exception ex)
            {
                fault = ex;
            }

            Volatile.Write(ref _closed, 1);
            stream.Dispose();
            _receiver!.OnClosed(fault);
        }

        private byte[] Reserve(int sizeHint)
        {
            int needed = _stagedCount + Math.Max(sizeHint, 1);
            if (needed > _staged.Length) Array.Resize(ref _staged, Math.Max(needed, _staged.Length * 2));
            return _staged;
        }
    }
}
