using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using StackExchange.Redis;
#if NEWCORE
using StackExchange.Redis.Protocol;
#endif

namespace RESPite.Benchmark;

/// <summary>How a key template is tagged in a cluster.</summary>
internal enum KeyRole
{
    /// <summary>Random keys: they spread across shards by themselves, so they are tagged only under a lease.</summary>
    Spread,

    /// <summary>A fixed key (<c>mylist</c>): tagged per client in a cluster, so clients land on different shards.</summary>
    Fixed,

    /// <summary>Keys that must share a slot (<c>MSET</c>'s): always tagged in a cluster.</summary>
    SameSlot,
}

/// <summary>One test: its name, its keys, its setup, and the command for each API.</summary>
internal sealed class BenchTest(string name, string? description = null)
{
    public string Name { get; } = name;

    public string? Description { get; } = description;

    public List<(KeyTemplate Template, KeyRole Role)> KeyTemplates { get; } = [];

    public List<KeyTemplate> MemberTemplates { get; } = [];

    /// <summary>Untimed setup, once per client, through the classic API (which every build has).</summary>
    public Func<Client, Task>? Prepare { get; init; }

    public IRunner? Group { get; init; }

    public IRunner? Raw { get; init; }

    public IRunner? Classic { get; init; }

    public IRunner? For(ApiMode api) => api switch
    {
        ApiMode.Group => Group,
        ApiMode.Raw => Raw,
        _ => Classic,
    };

    public BenchTest Key(string template, KeyRole role = KeyRole.Spread)
    {
        KeyTemplates.Add((new KeyTemplate(template), role));
        return this;
    }

    public BenchTest Member(string template)
    {
        MemberTemplates.Add(new KeyTemplate(template));
        return this;
    }
}

internal static partial class Tests
{
    public const string ListKey = "mylist", SetKey = "myset", HashKey = "myhash", SortedSetKey = "myzset", StreamKey = "mystream";

    private static readonly RedisValue MyField = "myfield";

    /// <summary>The <c>redis-benchmark</c> default suite, in its order.</summary>
    public static List<BenchTest> Create(Options options)
    {
        bool randomScore = options.KeyspaceLength is not null;
        long scoreRange = options.KeyspaceLength is > 0 and var r ? r : long.MaxValue;
        List<BenchTest> tests =
        [
            new BenchTest("PING_MBULK")
            {
#if NEWCORE
                Group = new VoidRunner(static c => c.Target.PingAsync()),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.Ping}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<TimeSpan>(static c => new(c.ClassicTarget.PingAsync())),
            },
            new BenchTest("SET")
            {
#if NEWCORE
                Group = new Runner<bool>(static c => c.Target.Strings.SetAsync(c.Key(0), c.Payload)),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.Set}{c.Key(0)}{c.Payload}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<bool>(static c => new(c.ClassicTarget.StringSetAsync(c.Key(0), c.Payload))),
            }.Key("key:__rand_int__"),
            new BenchTest("GET")
            {
#if NEWCORE
                Group = new Runner<RedisValue>(static c => c.Target.Strings.GetAsync(c.Key(0))),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.Get}{c.Key(0)}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<RedisValue>(static c => new(c.ClassicTarget.StringGetAsync(c.Key(0)))),
            }.Key("key:__rand_int__"),
            new BenchTest("INCR")
            {
#if NEWCORE
                Group = new Runner<long>(static c => c.Target.Strings.IncrementAsync(c.Key(0))),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.Incr}{c.Key(0)}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<long>(static c => new(c.ClassicTarget.StringIncrementAsync(c.Key(0)))),
            }.Key("counter:__rand_int__"),
            new BenchTest("LPUSH")
            {
#if NEWCORE
                Group = new Runner<long>(static c => c.Target.Lists.LeftPushAsync(c.Key(0), c.Payload)),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.LPush}{c.Key(0)}{c.Payload}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<long>(static c => new(c.ClassicTarget.ListLeftPushAsync(c.Key(0), c.Payload))),
            }.Key(ListKey, KeyRole.Fixed),
            new BenchTest("RPUSH")
            {
#if NEWCORE
                Group = new Runner<long>(static c => c.Target.Lists.RightPushAsync(c.Key(0), c.Payload)),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.RPush}{c.Key(0)}{c.Payload}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<long>(static c => new(c.ClassicTarget.ListRightPushAsync(c.Key(0), c.Payload))),
            }.Key(ListKey, KeyRole.Fixed),
            new BenchTest("LPOP")
            {
#if NEWCORE
                Group = new Runner<RedisValue>(static c => c.Target.Lists.LeftPopAsync(c.Key(0))),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.LPop}{c.Key(0)}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<RedisValue>(static c => new(c.ClassicTarget.ListLeftPopAsync(c.Key(0)))),
            }.Key(ListKey, KeyRole.Fixed),
            new BenchTest("RPOP")
            {
#if NEWCORE
                Group = new Runner<RedisValue>(static c => c.Target.Lists.RightPopAsync(c.Key(0))),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.RPop}{c.Key(0)}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<RedisValue>(static c => new(c.ClassicTarget.ListRightPopAsync(c.Key(0)))),
            }.Key(ListKey, KeyRole.Fixed),
            new BenchTest("SADD")
            {
#if NEWCORE
                Group = new Runner<bool>(static c => c.Target.Sets.AddAsync(c.Key(0), c.Member(0))),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.SAdd}{c.Key(0)}{c.Member(0)}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<bool>(static c => new(c.ClassicTarget.SetAddAsync(c.Key(0), c.Member(0)))),
            }.Key(SetKey, KeyRole.Fixed).Member("element:__rand_int__"),
            new BenchTest("HSET")
            {
#if NEWCORE
                Group = new Runner<bool>(static c => c.Target.Hashes.SetAsync(c.Key(0), c.Member(0), c.Payload)),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.HSet}{c.Key(0)}{c.Member(0)}{c.Payload}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<bool>(static c => new(c.ClassicTarget.HashSetAsync(c.Key(0), c.Member(0), c.Payload))),
            }.Key(HashKey, KeyRole.Fixed).Member("element:__rand_int__"),
            new BenchTest("SPOP")
            {
#if NEWCORE
                Group = new Runner<RedisValue>(static c => c.Target.Sets.PopAsync(c.Key(0))),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.SPop}{c.Key(0)}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<RedisValue>(static c => new(c.ClassicTarget.SetPopAsync(c.Key(0)))),
            }.Key(SetKey, KeyRole.Fixed),
            randomScore ? ZAdd(scoreRange) : ZAdd(null),
            new BenchTest("ZPOPMIN")
            {
#if NEWCORE
                Group = new Runner<SortedSetEntry?>(static c => c.Target.SortedSets.PopAsync(c.Key(0))),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.ZPopMin}{c.Key(0)}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<SortedSetEntry?>(static c => new(c.ClassicTarget.SortedSetPopAsync(c.Key(0)))),
            }.Key(SortedSetKey, KeyRole.Fixed),
            LRange(100),
            LRange(300),
            LRange(500),
            LRange(600),
            new BenchTest("MSET", "10 keys")
            {
#if NEWCORE
                Group = new Runner<bool>(static c => c.Target.Strings.SetAsync(c.FillPairs())),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.MSet}{(ReadOnlySpan<KeyValuePair<RedisKey, RedisValue>>)c.FillPairs()}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<bool>(static c => new(c.ClassicTarget.StringSetAsync(c.FillPairs()))),
            }.Key("key:__rand_int__", KeyRole.SameSlot),
            new BenchTest("XADD")
            {
#if NEWCORE
                Group = new Runner<RedisValue>(static c => c.Target.Streams.AddAsync(c.Key(0), MyField, c.Payload)),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.XAdd}{c.Key(0)}{Cmd.AutoId}{MyField}{c.Payload}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<RedisValue>(static c => new(c.ClassicTarget.StreamAddAsync(c.Key(0), MyField, c.Payload))),
            }.Key(StreamKey, KeyRole.Fixed),
        ];
        return tests;
    }

    private static BenchTest ZAdd(long? scoreRange)
    {
        // redis-benchmark sends a score of 0, or __rand_int__ under -r
        if (scoreRange is not { } range)
        {
            return new BenchTest("ZADD")
            {
#if NEWCORE
                Group = new Runner<bool>(static c => c.Target.SortedSets.AddAsync(c.Key(0), c.Member(0), 0)),
                Raw = new Runner<int>(static c => c.Target.SendAsync($"{Cmd.ZAdd}{c.Key(0)}{0}{c.Member(0)}", handler: SkipReply.Instance)),
#endif
                Classic = new Runner<bool>(static c => new(c.ClassicTarget.SortedSetAddAsync(c.Key(0), c.Member(0), 0))),
            }.Key(SortedSetKey, KeyRole.Fixed).Member("element:__rand_int__");
        }

        return new BenchTest("ZADD")
        {
#if NEWCORE
            Group = new Runner<bool>(c => c.Target.SortedSets.AddAsync(c.Key(0), c.Member(0), c.Random(range))),
            Raw = new Runner<int>(c => c.Target.SendAsync($"{Cmd.ZAdd}{c.Key(0)}{c.Random(range)}{c.Member(0)}", handler: SkipReply.Instance)),
#endif
            Classic = new Runner<bool>(c => new(c.ClassicTarget.SortedSetAddAsync(c.Key(0), c.Member(0), c.Random(range)))),
        }.Key(SortedSetKey, KeyRole.Fixed).Member("element:__rand_int__");
    }

    private static BenchTest LRange(int count)
    {
        long stop = count - 1;
        return new BenchTest($"LRANGE_{count}", $"first {count} elements")
        {
            Prepare = static async c =>
            {
                // redis-benchmark fills the list with a timed LPUSH run; here it is filled, untimed, to 600
                RedisKey key = c.Key(0);
                long length = await c.ClassicDb.ListLengthAsync(key).ConfigureAwait(false);
                if (length >= 600) return;
                var values = new RedisValue[600 - length];
                for (int i = 0; i < values.Length; i++) values[i] = c.Payload;
                await c.ClassicDb.ListLeftPushAsync(key, values).ConfigureAwait(false);
            },
#if NEWCORE
            Group = new Runner<ReadOnlyLease<RESPite.Messages.RespValue>>(c => c.Target.Lists.RangeAsync(c.Key(0), 0, stop), static lease => lease.Dispose()),
            Raw = new Runner<int>(c => c.Target.SendAsync($"{Cmd.LRange}{c.Key(0)}{0}{stop}", handler: SkipReply.Instance)),
#endif
            Classic = new Runner<RedisValue[]>(c => new(c.ClassicTarget.ListRangeAsync(c.Key(0), 0, stop))),
        }.Key(ListKey, KeyRole.Fixed);
    }

#if NEWCORE
    /// <summary>A custom command from the command line, sent through the raw path.</summary>
    public static BenchTest Custom(Options options)
    {
        var parts = options.Custom!;
        var command = parts[0].Command(preform: true);
        int argCount = parts.Length - 1;
        int? keyArg = options.KeyArgument;
        if (keyArg is { } k && (k < 0 || k >= argCount)) throw new ArgumentException($"--key-arg {k}: the command has {argCount} arguments");

        IRunner raw = keyArg is { } key
            ? new Runner<int>(c =>
            {
                var args = c.FillCustom();
                ReadOnlySpan<RedisValue> before = args.AsSpan(0, key), after = args.AsSpan(key + 1);
                RedisKey redisKey = (string?)args[key];
                return c.Target.SendAsync($"{command}{before}{redisKey}{after}", handler: SkipReply.Instance);
            })
            : new Runner<int>(c => c.Target.SendAsync($"{command}{(ReadOnlySpan<RedisValue>)c.FillCustom()}", handler: SkipReply.Instance));

        // there is no group method for an arbitrary command: group and raw both send it this way
        var test = new BenchTest(string.Join(" ", parts), "custom") { Group = raw, Raw = raw };

        // every argument is a template: __rand_int__ is replaced, and __data__ stands for the payload
        for (int i = 0; i < argCount; i++)
        {
            if (keyArg == i) test.Key(parts[i + 1]);
            else test.Member(parts[i + 1]);
        }

        return test;
    }
#endif
}
