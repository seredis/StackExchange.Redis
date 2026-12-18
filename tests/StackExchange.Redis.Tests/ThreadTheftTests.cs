using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RESPite.Operations;
using RESPite.Transports;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// The <c>preventthreadtheft</c> feature flag, on an await of the operation itself (the grouped API's <see cref="ValueTask{TResult}"/>).
/// </summary>
/// <remarks>
/// <para>
/// <b>The hazard.</b> An await that captures a <see cref="SynchronizationContext"/> is resumed by calling that context's
/// <c>Post</c> from whichever thread completes the operation, and that is normally the read loop. Most contexts queue,
/// but one whose <c>Post</c> runs the callback inline - classic ASP.NET's <c>LegacyAspNetSynchronizationContext</c> is
/// the one that matters - runs the caller's code on the reader, which stalls every reply behind it and deadlocks a
/// synchronous call made from that code. See docs/ThreadTheft.md.
/// </para>
/// <para>
/// The reply is delivered from a dedicated thread here, which stands in for the reader: the fake transport parses and
/// completes on the thread that hands it the bytes.
/// </para>
/// </remarks>
[Collection(NonParallelCollection.Name)] // the flag is process-wide
public class ThreadTheftTests
{
    /// <summary>A context whose <c>Post</c> runs the callback on the posting thread, as classic ASP.NET's does.</summary>
    private sealed class InlinePostContext : SynchronizationContext
    {
        public int Posts;

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref Posts);
            d(state);
        }
    }

    [Fact]
    public async Task WithoutTheFlagAnInlineContextRunsTheContinuationOnTheReader()
    {
        // pins the hazard the flag exists for, so the test below is known to be testing something
        var (replier, continuation, posts) = await ObserveAsync(prevent: false);
        Assert.Equal(replier, continuation);
        Assert.Equal(1, posts);
    }

    [Fact]
    public async Task WithTheFlagTheContinuationLeavesTheReaderButStillUsesTheContext()
    {
        var (replier, continuation, posts) = await ObserveAsync(prevent: true);
        Assert.NotEqual(replier, continuation);
        Assert.Equal(1, posts); // still resumed through the caller's context: only the thread that posts changes
    }

    private static async Task<(int Replier, int Continuation, int Posts)> ObserveAsync(bool prevent)
    {
        var was = ConnectionMultiplexer.GetFeatureFlag("preventthreadtheft");
        ConnectionMultiplexer.SetFeatureFlag("preventthreadtheft", prevent);
        try
        {
            var (endpoint, transport) = await ConnectedAsync();
            var context = new RespDatabaseContext(new RespContext().WithExecutor(endpoint));
            var before = transport.Written.Length;

            var pending = context.Strings.GetAsync("k");
            var sync = new InlinePostContext();
            var continuationThread = -1;
            var ran = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // register the await under the inline context, as a caller on a classic ASP.NET request thread would
            var registrar = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(sync);
                pending.ConfigureAwait(true).GetAwaiter().OnCompleted(() =>
                {
                    continuationThread = Environment.CurrentManagedThreadId;
                    ran.TrySetResult(true);
                });
            });
            registrar.Start();
            registrar.Join();

            await WaitFor(() => transport.Written.Length > before);
            var replierThread = -1;
            var replier = new Thread(() =>
            {
                replierThread = Environment.CurrentManagedThreadId;
                transport.Reply("$1\r\nv\r\n");
            });
            replier.Start();
            replier.Join();

            Assert.True(await Task.WhenAny(ran.Task, Task.Delay(5000)) == ran.Task, "the continuation never ran");
            Assert.Equal("v", (string?)pending.GetAwaiter().GetResult());
            return (replierThread, continuationThread, Volatile.Read(ref sync.Posts));
        }
        finally
        {
            ConnectionMultiplexer.SetFeatureFlag("preventthreadtheft", was);
        }
    }

    private sealed class FakeTransport : DuplexTransport
    {
        private readonly object _sync = new();
        private byte[] _out = new byte[1024];
        private int _length;
        private TransportReceiver? _receiver;

        internal string Written
        {
            get { lock (_sync) return Encoding.UTF8.GetString(_out, 0, _length); }
        }

        public override Memory<byte> GetMemory(int sizeHint = 0)
        {
            lock (_sync)
            {
                if (_length + Math.Max(sizeHint, 1) > _out.Length) Array.Resize(ref _out, _length + sizeHint + 1024);
                return _out.AsMemory(_length);
            }
        }

        public override void Advance(int count)
        {
            lock (_sync) _length += count;
        }

        public override bool Flush() => true;

        public override void Start(TransportReceiver receiver) => _receiver = receiver;

        internal void Reply(string text) => _receiver!.OnReceived(Encoding.UTF8.GetBytes(text));

        public override ValueTask DisposeAsync() => default;
    }

    private static async Task<(RespEndpointExecutor Endpoint, FakeTransport Transport)> ConnectedAsync()
    {
        var transport = new FakeTransport();
        var executor = new RespEndpointExecutor(
            _ => Task.FromResult<RespConnection>(new RespConnection(transport)),
            endpoint: new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 6379));

        var context = new RespDatabaseContext(new RespContext().WithExecutor(executor));
        var warming = context.Strings.GetAsync("warm");
        await WaitFor(() => transport.Written.Length > 0);
        transport.Reply("$4\r\nwarm\r\n");
        await warming;
        return (executor, transport);
    }

    private static async Task WaitFor(Func<bool> condition, int millis = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(millis);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("condition not met");
            await Task.Delay(5);
        }
    }
}
