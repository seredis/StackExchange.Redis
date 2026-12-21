using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// <see cref="ConfigurationOptions.RequestBufferPool"/>: v3 buffered every request in it, and v4 staged requests in
/// <see cref="ArrayPool{T}.Shared"/> regardless (raised on #3364). The copy an operation holds until it is written
/// comes from the configured pool, and every rental goes back to it exactly once.
/// </summary>
[RunPerProtocol]
public class RequestBufferPoolTests(ITestOutputHelper log)
{
    private sealed class CountingPool : MemoryPool<byte>
    {
        private int _rented, _returned, _doubleReturns, _requestSized, _requestSizedReturned;
        private readonly int _requestMin, _requestMax;

        public CountingPool(int requestMin, int requestMax)
        {
            _requestMin = requestMin;
            _requestMax = requestMax;
        }

        public int Rented => Volatile.Read(ref _rented);

        public int Returned => Volatile.Read(ref _returned);

        public int DoubleReturns => Volatile.Read(ref _doubleReturns);

        // rentals sized like the large request itself, rather than like a transport buffer block
        public int RequestSized => Volatile.Read(ref _requestSized);

        public int RequestSizedReturned => Volatile.Read(ref _requestSizedReturned);

        private bool IsRequestSized(int size) => size >= _requestMin && size <= _requestMax;

        public override int MaxBufferSize => int.MaxValue;

        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            Interlocked.Increment(ref _rented);
            if (IsRequestSized(minBufferSize)) Interlocked.Increment(ref _requestSized);
            var owner = new Owner(this, Shared.Rent(minBufferSize), minBufferSize);
            lock (_outstanding) _outstanding.Add(owner);
            return owner;
        }

        protected override void Dispose(bool disposing) { }

        private readonly System.Collections.Generic.HashSet<Owner> _outstanding = new();

        public string Outstanding()
        {
            lock (_outstanding)
            {
                var sb = new System.Text.StringBuilder();
                foreach (var o in _outstanding) sb.Append(o.Requested).Append(' ');
                return sb.ToString();
            }
        }

        private sealed class Owner(CountingPool pool, IMemoryOwner<byte> inner, int requested) : IMemoryOwner<byte>
        {
            private int _disposed;

            public int Requested => requested;

            public Memory<byte> Memory => inner.Memory;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Increment(ref pool._returned);
                    if (pool.IsRequestSized(requested)) Interlocked.Increment(ref pool._requestSizedReturned);
                    lock (pool._outstanding) pool._outstanding.Remove(this);
                    inner.Dispose();
                }
                else
                {
                    Interlocked.Increment(ref pool._doubleReturns);
                }
            }
        }
    }

    [Fact]
    public async Task LargeRequestsAreBufferedInTheConfiguredPoolAndReturnedOnce()
    {
        const int ValueLength = 10_000; // well past the operation's inline limit, so the request needs a buffer of its own
        var pool = new CountingPool(ValueLength, ValueLength + 128);

        using var server = new InProcessTestServer(log);
        var config = server.GetClientConfig();
        config.RequestBufferPool = pool;
        var conn = await ConnectionMultiplexer.ConnectAsync(config);
        try
        {
            var db = conn.GetDatabase();
            var key = Me();
            var value = new byte[ValueLength];
            new Random(42).NextBytes(value);

            for (var i = 0; i < 5; i++)
            {
                Assert.True(await db.StringSetAsync(key, value));
                db.StringSet(key, value); // the sync surface too
            }

            Assert.Equal(value, (byte[]?)await db.StringGetAsync(key));
            Assert.True(pool.RequestSized >= 10, $"expected each large SET to stage in the configured pool; saw {pool.RequestSized} request-sized rentals of {pool.Rented}");
        }
        finally
        {
            await conn.DisposeAsync();
        }

        // every request copy went back, and nothing - request or transport block - went back twice. The transport's
        // write buffer is deliberately NOT returned on teardown (BufferedStreamWriter recycles only on a clean exit,
        // rather than risk returning memory a write may still touch), so it is not part of the "all back" check.
        Assert.True(
            await Poll.UntilAsync(() => pool.RequestSizedReturned == pool.RequestSized),
            $"request copies: rented {pool.RequestSized}, returned {pool.RequestSizedReturned}; outstanding sizes: {pool.Outstanding()}");
        Assert.Equal(0, pool.DoubleReturns);
    }

    [Fact]
    public async Task SmallBatchedAndTransactedRequestsAreCopiedIntoTheOperation()
    {
        // a small request is copied into the operation's own buffer whichever executor attaches it - not rented, from
        // the configured pool or the shared one - as a single send already was; a rental here was made on the composing
        // thread and returned on the writer's, which is what made a batched command several times dearer to compose
        var pool = new CountingPool(1, 512);

        using var server = new InProcessTestServer(log);
        var config = server.GetClientConfig();
        config.RequestBufferPool = pool;
        var conn = await ConnectionMultiplexer.ConnectAsync(config);
        try
        {
            var db = conn.GetDatabase();
            var key = Me();
            await db.KeyDeleteAsync(key);
            var before = pool.RequestSized;

            var batch = db.CreateBatch();
            var pending = new Task<long>[16];
            for (var i = 0; i < pending.Length; i++) pending[i] = batch.StringIncrementAsync(key);
            batch.Execute();
            var results = await Task.WhenAll(pending);
            Assert.Equal(16, results[results.Length - 1]);

            var transaction = db.CreateTransaction();
            var transacted = transaction.StringIncrementAsync(key);
            Assert.True(await transaction.ExecuteAsync());
            Assert.Equal(17, await transacted);

            var context = conn.GetDatabaseContext();
            using var contextBatch = context.BeginBatch();
            var last = contextBatch.Strings.IncrementAsync(key);
            await contextBatch.ExecuteAsync();
            Assert.Equal(18, await last);

            Assert.Equal(before, pool.RequestSized);
        }
        finally
        {
            await conn.DisposeAsync();
        }
    }

    [Fact]
    public async Task LargeBatchedRequestsAreBufferedInTheConfiguredPoolAndReturnedOnce()
    {
        const int ValueLength = 10_000;
        var pool = new CountingPool(ValueLength, ValueLength + 128);

        using var server = new InProcessTestServer(log);
        var config = server.GetClientConfig();
        config.RequestBufferPool = pool;
        var conn = await ConnectionMultiplexer.ConnectAsync(config);
        try
        {
            var db = conn.GetDatabase();
            var key = Me();
            var value = new byte[ValueLength];
            new Random(42).NextBytes(value);

            var batch = db.CreateBatch();
            var pending = new Task<bool>[4];
            for (var i = 0; i < pending.Length; i++) pending[i] = batch.StringSetAsync(key, value);
            batch.Execute();
            Assert.All(await Task.WhenAll(pending), Assert.True);

            Assert.Equal(value, (byte[]?)await db.StringGetAsync(key));
            Assert.True(pool.RequestSized >= 4, $"expected each large batched SET to stage in the configured pool; saw {pool.RequestSized}");
        }
        finally
        {
            await conn.DisposeAsync();
        }

        Assert.True(
            await Poll.UntilAsync(() => pool.RequestSizedReturned == pool.RequestSized),
            $"request copies: rented {pool.RequestSized}, returned {pool.RequestSizedReturned}; outstanding sizes: {pool.Outstanding()}");
        Assert.Equal(0, pool.DoubleReturns);
    }

    private static string Me([System.Runtime.CompilerServices.CallerMemberName] string caller = "") => caller;
}
