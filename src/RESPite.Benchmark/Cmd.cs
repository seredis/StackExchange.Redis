#if NEWCORE
using RESPite.Messages;
using StackExchange.Redis.Protocol;

namespace RESPite.Benchmark;

/// <summary>The commands the raw path sends, declared once, as an extension library would declare its own.</summary>
internal static partial class Cmd
{
    [Resp("PING")]
    public static partial RespCommand Ping { get; }

    [Resp("SET")]
    public static partial RespCommand Set { get; }

    [Resp("GET")]
    public static partial RespCommand Get { get; }

    [Resp("INCR")]
    public static partial RespCommand Incr { get; }

    [Resp("LPUSH")]
    public static partial RespCommand LPush { get; }

    [Resp("RPUSH")]
    public static partial RespCommand RPush { get; }

    [Resp("LPOP")]
    public static partial RespCommand LPop { get; }

    [Resp("RPOP")]
    public static partial RespCommand RPop { get; }

    [Resp("SADD")]
    public static partial RespCommand SAdd { get; }

    [Resp("HSET")]
    public static partial RespCommand HSet { get; }

    [Resp("SPOP")]
    public static partial RespCommand SPop { get; }

    [Resp("ZADD")]
    public static partial RespCommand ZAdd { get; }

    [Resp("ZPOPMIN")]
    public static partial RespCommand ZPopMin { get; }

    [Resp("LRANGE")]
    public static partial RespCommand LRange { get; }

    [Resp("MSET")]
    public static partial RespCommand MSet { get; }

    [Resp("XADD")]
    public static partial RespCommand XAdd { get; }

    /// <summary>The <c>*</c> of <c>XADD key * field value</c>: the server picks the id.</summary>
    [Resp("*")]
    public static partial RespFragment AutoId { get; }
}

/// <summary>
/// A reply handler for the raw path that reads nothing it does not have to: it measures the round trip, not the
/// materialisation of a reply nobody looks at.
/// </summary>
internal sealed class SkipReply : IRespHandler<int>
{
    public static SkipReply Instance { get; } = new();

    public int Parse(ref RespReader reader)
    {
        // a server error never gets here: the library raises it before any handler runs
        if (reader.IsAggregate) reader.SkipChildren();
        return 0;
    }
}
#endif
