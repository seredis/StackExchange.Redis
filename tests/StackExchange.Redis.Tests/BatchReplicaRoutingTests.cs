using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using StackExchange.Redis.Server;
using Xunit;

namespace StackExchange.Redis.Tests;

/// <summary>
/// The commands in a batch keep their own <see cref="CommandFlags.DemandReplica"/>, <see cref="CommandFlags.PreferReplica"/>
/// and <see cref="CommandFlags.PreferAny"/>, as they do when sent on their own.
/// </summary>
[RunPerProtocol]
public class BatchReplicaRoutingTests(ITestOutputHelper log)
{
    /// <summary>A primary and a replica that both serve every key, recording which one was sent each keyed command.</summary>
    private sealed class PrimaryAndReplicaServer : InProcessTestServer
    {
        private readonly Server.RedisServer.Node _replicaNode;
        private readonly List<string> _primary = [], _replica = [];

        public PrimaryAndReplicaServer(ITestOutputHelper log) : base(log)
        {
            Replica = AddEmptyNode();
            SetReplicaOf(Replica, DefaultEndPoint);
            Assert.True(TryGetNode(Replica, out _replicaNode!));
        }

        public EndPoint Replica { get; }

        public bool ReplicaIsLoading
        {
            set => _replicaNode.IsLoading = value;
        }

        public string[] SentToPrimary => Snapshot(_primary);

        public string[] SentToReplica => Snapshot(_replica);

        private static string[] Snapshot(List<string> sent)
        {
            lock (sent) return sent.ToArray();
        }

        public override TypedRedisValue Execute(RedisClient client, in RedisRequest request)
        {
            if (request.KnownCommand is RedisCommand.GET or RedisCommand.SET)
            {
                var sent = ReferenceEquals(client.Node, _replicaNode) ? _replica : _primary;
                lock (sent) sent.Add($"{request.KnownCommand} {request.GetString(1)}");
            }

            return base.Execute(client, in request);
        }
    }

    private static Task Within(Task task) => task.WithTimeout(10_000);

    [Theory]
    [InlineData(CommandFlags.DemandReplica)]
    [InlineData(CommandFlags.PreferReplica)]
    public async Task ReplicaReadsGoToTheReplica(CommandFlags flags)
    {
        using var server = new PrimaryAndReplicaServer(log);
        await using var conn = await server.ConnectAsync();

        var batch = conn.GetDatabase().CreateBatch();
        var reads = new[] { batch.StringGetAsync("a", flags), batch.StringGetAsync("b", flags), batch.StringGetAsync("c", flags) };
        batch.Execute();
        await Within(Task.WhenAll(reads));

        Assert.Equal(["GET a", "GET b", "GET c"], server.SentToReplica);
        Assert.Empty(server.SentToPrimary);
    }

    [Theory]
    [InlineData(CommandFlags.DemandReplica)]
    [InlineData(CommandFlags.PreferReplica)]
    public async Task TheContextSurfaceDoesTheSame(CommandFlags flags)
    {
        using var server = new PrimaryAndReplicaServer(log);
        await using var conn = await server.ConnectAsync();

        using var batch = conn.GetDatabase().BeginBatch();
        var read = batch.Strings.GetAsync("a", flags).AsTask();
        await batch.ExecuteAsync();
        await Within(read);

        Assert.Equal(["GET a"], server.SentToReplica);
        Assert.Empty(server.SentToPrimary);
    }

    [Fact]
    public async Task AMixedBatchIsSplitByPreference()
    {
        using var server = new PrimaryAndReplicaServer(log);
        await using var conn = await server.ConnectAsync();

        var batch = conn.GetDatabase().CreateBatch();
        var pending = new Task[]
        {
            batch.StringGetAsync("a", CommandFlags.PreferReplica),
            batch.StringSetAsync("b", "1"),
            batch.StringGetAsync("c", CommandFlags.DemandMaster),
            batch.StringSetAsync("d", "2", flags: CommandFlags.PreferReplica), // a write: the preference cannot apply
            batch.StringGetAsync("e", CommandFlags.PreferReplica),
        };
        batch.Execute();
        await Within(Task.WhenAll(pending));

        Assert.Equal(["GET a", "GET e"], server.SentToReplica);
        Assert.Equal(["SET b", "GET c", "SET d"], server.SentToPrimary);
    }

    [Fact]
    public async Task PreferAnyUsesBoth()
    {
        using var server = new PrimaryAndReplicaServer(log);
        await using var conn = await server.ConnectAsync();
        var db = conn.GetDatabase();

        for (var i = 0; i < 20; i++)
        {
            var batch = db.CreateBatch();
            var read = batch.StringGetAsync("a", CommandFlags.PreferAny);
            batch.Execute();
            await Within(read);
        }

        Assert.NotEmpty(server.SentToReplica);
        Assert.NotEmpty(server.SentToPrimary);
    }

    [Fact]
    public async Task AWriteThatDemandsAReplicaIsRefusedAndTheRestIsSent()
    {
        using var server = new PrimaryAndReplicaServer(log);
        await using var conn = await server.ConnectAsync();
        var db = conn.GetDatabase();

        // what the same write gets when it is not in a batch
        var single = await Assert.ThrowsAsync<RedisCommandException>(() => db.StringSetAsync("a", "1", flags: CommandFlags.DemandReplica));

        var batch = db.CreateBatch();
        var refused = batch.StringSetAsync("a", "1", flags: CommandFlags.DemandReplica);
        var sent = batch.StringSetAsync("b", "2");
        batch.Execute();
        await Within(sent);

        var ex = await Assert.ThrowsAsync<RedisCommandException>(() => Within(refused));
        Assert.Equal(single.Message, ex.Message);
        Assert.Equal(["SET b"], server.SentToPrimary);
        Assert.Empty(server.SentToReplica);
    }

    [Fact]
    public async Task APreferReplicaReadMovesOffALoadingReplica()
    {
        using var server = new PrimaryAndReplicaServer(log);
        await using var conn = await server.ConnectAsync();
        var db = conn.GetDatabase();
        await db.StringSetAsync("a", "1");
        server.ReplicaIsLoading = true;

        var batch = db.CreateBatch();
        var preferred = batch.StringGetAsync("a", CommandFlags.PreferReplica);
        var demanded = batch.StringGetAsync("a", CommandFlags.DemandReplica);
        batch.Execute();
        await Within(preferred);

        Assert.Equal("1", await preferred);
        Assert.Contains("GET a", server.SentToReplica); // it did try there first

        // there is no other replica, and the primary is not what was asked for
        await Assert.ThrowsAnyAsync<RedisException>(() => Within(demanded));
    }

    [Fact]
    public async Task ABatchPinnedToALoadingReplicaStaysThere()
    {
        using var server = new PrimaryAndReplicaServer(log);
        await using var conn = await server.ConnectAsync();
        var pinned = conn.GetDatabase().Context.WithServerFor("a", CommandFlags.DemandReplica);
        server.ReplicaIsLoading = true;

        using var batch = pinned.BeginBatch();
        var read = batch.Strings.GetAsync("a", CommandFlags.PreferReplica).AsTask();
        await batch.ExecuteAsync();

        var ex = await Assert.ThrowsAsync<RedisServerException>(() => Within(read));
        Assert.Equal(RedisErrorKind.Loading, ex.Kind);
        Assert.Empty(server.SentToPrimary);
    }

    [Fact]
    public async Task PreferAnyWithAnotherOptionIsRefused()
    {
        using var server = new PrimaryAndReplicaServer(log);
        await using var conn = await server.ConnectAsync();

        var batch = conn.GetDatabase().CreateBatch();
        var refused = batch.StringGetAsync("a", CommandFlags.PreferAny | CommandFlags.PreferReplica);
        batch.Execute();

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Within(refused));
        Assert.Equal("flags", ex.ParamName);
    }
}

/// <summary>The same rules at the executor, where a cluster slot and a preamble pair can be seen being routed.</summary>
public class BatchReplicaRoutingUnitTests
{
    /// <summary>An endpoint that records the runs it is given.</summary>
    private sealed class Endpoint : FakeExecutor
    {
        public List<string> Runs { get; } = [];

        /// <summary>Whether it has a connection; null for "yes".</summary>
        public Task<bool>? Connected { get; set; }

        internal override bool CanWriteRuns => true;

        internal override ValueTask<bool> PrepareRunAsync() => Connected is null ? new(true) : new(Connected);

        internal override bool TrySendBatch(List<QueuedOperation> operations)
        {
            Runs.Add(string.Join(" ", operations.Select(static op =>
                Encoding.UTF8.GetString(((IProfiledOperation)op.Operation).ProfiledRequest.ToArray()).Replace("\r\n", "|"))));
            return true;
        }
    }

    private sealed class Cluster
    {
        private readonly RespTopology _topology = new(RespClusterState.Yes);

        public Cluster()
        {
            _topology.OnServerType(ServerType.Cluster);
            _topology.SetSlotRange(0, ServerSelectionStrategy.TotalSlots - 1, new IPEndPoint(IPAddress.Loopback, 6379)); // "there is a map"
            var router = new RespMultiplexerExecutor(
                _topology, (slot, _, flags) => Resolve(slot, flags), (_, flags) => Resolve(ServerSelectionStrategy.NoSlot, flags));
            Batch = new RespOperationBatchExecutor(router);
            Context = ContextOver(Batch);
            Single = ContextOver(router);
        }

        private RespDatabaseContext ContextOver(RespExecutorBase executor)
            => new(new RespContext(serverType: ServerType.Cluster).WithTopology(_topology).WithExecutor(executor));

        public RespOperationBatchExecutor Batch { get; }

        /// <summary>Queues into <see cref="Batch"/>.</summary>
        public RespDatabaseContext Context { get; }

        /// <summary>The same cluster without the batch.</summary>
        public RespDatabaseContext Single { get; }

        /// <summary>Whether there is no replica to select, so that one that is demanded resolves to nothing.</summary>
        public bool NoReplicas { get; set; }

        public Dictionary<string, Endpoint> Endpoints { get; } = [];

        private Endpoint? Resolve(int slot, CommandFlags flags)
            => NoReplicas && CommandFlagsInternal.GetPrimaryReplicaFlags(flags) == CommandFlags.DemandReplica ? null : At(slot, flags);

        // an endpoint per slot and preference
        public Endpoint At(int slot, CommandFlags flags)
        {
            var name = $"{slot}/{CommandFlagsInternal.GetPrimaryReplicaFlags(flags)}";
            if (!Endpoints.TryGetValue(name, out var endpoint)) Endpoints.Add(name, endpoint = new Endpoint());
            return endpoint;
        }

        public string RunFor(RedisKey key, CommandFlags flags)
            => Assert.Single(Endpoints[$"{ServerSelectionStrategy.GetHashSlot(key)}/{flags}"].Runs);
    }

    [Fact]
    public async Task InAClusterEachSlotIsSplitByPreference()
    {
        var cluster = new Cluster();
        _ = cluster.Context.Strings.GetAsync("a", CommandFlags.PreferReplica);
        _ = cluster.Context.Strings.SetAsync("a", "1");
        _ = cluster.Context.Strings.GetAsync("b", CommandFlags.PreferReplica);
        _ = cluster.Context.Strings.GetAsync("{a}x", CommandFlags.PreferReplica);
        await cluster.Batch.ExecuteAsync();

        Assert.Equal(3, cluster.Endpoints.Count);
        Assert.Equal("*2|$3|GET|$1|a| *2|$3|GET|$4|{a}x|", cluster.RunFor("a", CommandFlags.PreferReplica));
        Assert.Equal("*2|$3|GET|$1|b|", cluster.RunFor("b", CommandFlags.PreferReplica));
        Assert.Equal("*3|$3|SET|$1|a|$1|1|", cluster.RunFor("a", CommandFlags.None));
    }

    [Fact]
    public async Task AReplicaThatIsNotConnectedDoesNotHoldUpThePrimary()
    {
        var cluster = new Cluster();
        var connected = new TaskCompletionSource<bool>();
        cluster.At(ServerSelectionStrategy.GetHashSlot("a"), CommandFlags.DemandReplica).Connected = connected.Task;

        _ = cluster.Context.Strings.GetAsync("a", CommandFlags.DemandReplica);
        _ = cluster.Context.Strings.SetAsync("a", "1");
        var execute = cluster.Batch.ExecuteAsync();

        Assert.Equal("*3|$3|SET|$1|a|$1|1|", cluster.RunFor("a", CommandFlags.None));
        Assert.False(execute.IsCompleted);

        connected.SetResult(true);
        await execute;
        Assert.Equal("*2|$3|GET|$1|a|", cluster.RunFor("a", CommandFlags.DemandReplica));
    }

    [Fact]
    public async Task ADemandedReplicaThatIsNotThereIsReportedAsForASingleSend()
    {
        var cluster = new Cluster { NoReplicas = true };
        var single = await Assert.ThrowsAsync<RedisConnectionException>(async () => await cluster.Single.Strings.GetAsync("a", CommandFlags.DemandReplica));

        var read = cluster.Context.Strings.GetAsync("a", CommandFlags.DemandReplica).AsTask();
        _ = cluster.Context.Strings.SetAsync("a", "1");
        await cluster.Batch.ExecuteAsync();

        var ex = await Assert.ThrowsAsync<RedisConnectionException>(() => read.WithTimeout(10_000));
        Assert.Equal(single.Message, ex.Message);
        Assert.Equal(single.FailureType, ex.FailureType);
        Assert.Equal("*3|$3|SET|$1|a|$1|1|", cluster.RunFor("a", CommandFlags.None)); // the rest is still sent
    }

    [Fact]
    public async Task AReplicaThatCannotTakeTheRunIsNotReportedAsMissing()
    {
        var cluster = new Cluster();
        cluster.At(ServerSelectionStrategy.GetHashSlot("a"), CommandFlags.DemandReplica).Connected = Task.FromResult(false);

        var read = cluster.Context.Strings.GetAsync("a", CommandFlags.DemandReplica).AsTask();
        await cluster.Batch.ExecuteAsync();

        var ex = await Assert.ThrowsAsync<RedisConnectionException>(() => read.WithTimeout(10_000));
        Assert.Contains("cannot write a batch as one contiguous run", ex.Message);
    }

    [Fact]
    public async Task AnUntypedCommandThatIsRefusedIsNotQueued()
    {
        var cluster = new Cluster();
        using var request = cluster.Context.Raw.Render($"{RedisCommand.SET}{(RedisKey)"a"}{(RedisValue)"1"}").Detach();

        await Assert.ThrowsAsync<RedisCommandException>(async () => await cluster.Batch.SendAsync(request.WithFlags(CommandFlags.DemandReplica)));
        Assert.Equal(0, cluster.Batch.Count);
    }

    [Theory]
    [InlineData(CommandFlags.None)]
    [InlineData(CommandFlags.PreferReplica)] // a write, so still the primary - and the pair is not split over it
    public async Task APreambleStaysWithItsCommand(CommandFlags flags)
    {
        var cluster = new Cluster();
        await using var fields = HashImport.Create("f");
        _ = cluster.Context.Hashes.ImportAsync("a", fields, ["1"], flags);
        await cluster.Batch.ExecuteAsync();

        Assert.Single(cluster.Endpoints);
        var run = cluster.RunFor("a", CommandFlags.None);
        Assert.Contains("PREPARE", run);
        Assert.Contains("|SET|", run);
    }
}
