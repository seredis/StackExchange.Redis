using System;
using System.Threading.Tasks;

namespace StackExchange.Redis;

/// <summary>Removing a context's key prefix from the keys a reply names, so a prefixed context stays invisible to its caller.</summary>
/// <remarks>
/// Applied by the group methods after the reply is parsed, and only when the context has a prefix: the handlers stay
/// shared and stateless, and an unprefixed caller pays nothing. <see cref="IDatabase"/> reaches these through the groups,
/// so it strips too - which v3's <c>WithKeyPrefix</c> never did.
/// </remarks>
internal static class KeyPrefixReplies
{
    /// <summary>A key the server named, with <paramref name="prefix"/> removed if it starts with it.</summary>
    /// <remarks>
    /// A key that does not carry the prefix is returned as it is: the server named something outside the context's
    /// keyspace, and saying so truthfully beats inventing a key.
    /// </remarks>
    internal static RedisKey Unprefix(RedisKey key, byte[]? prefix)
    {
        if (prefix is not { Length: > 0 } || key.IsNull) return key;
        byte[]? bytes = key;
        if (bytes is null || bytes.Length < prefix.Length || !new ReadOnlySpan<byte>(bytes, 0, prefix.Length).SequenceEqual(prefix)) return key;
        return new RedisKey(null, new ReadOnlySpan<byte>(bytes, prefix.Length, bytes.Length - prefix.Length).ToArray());
    }

    /// <summary>Every stream's key, unprefixed in place.</summary>
    internal static RedisStream[] Unprefix(RedisStream[] streams, byte[]? prefix)
    {
        if (prefix is not { Length: > 0 }) return streams;
        for (var i = 0; i < streams.Length; i++)
        {
            streams[i] = new RedisStream(Unprefix(streams[i].Key, prefix), streams[i].Entries);
        }

        return streams;
    }

    internal static ValueTask<ListPopResult> Unprefix(this ValueTask<ListPopResult> pending, RespContext context)
    {
        if (!context.HasKeyPrefix) return pending;
        return pending.IsCompletedSuccessfully ? new(Strip(pending.Result, context)) : Awaited(pending, context);

        static async ValueTask<ListPopResult> Awaited(ValueTask<ListPopResult> pending, RespContext context)
            => Strip(await pending.ConfigureAwait(false), context);

        static ListPopResult Strip(ListPopResult result, RespContext context)
            => result.IsNull ? result : new ListPopResult(context.UnprefixKey(result.Key), result.Values);
    }

    internal static ValueTask<SortedSetPopResult> Unprefix(this ValueTask<SortedSetPopResult> pending, RespContext context)
    {
        if (!context.HasKeyPrefix) return pending;
        return pending.IsCompletedSuccessfully ? new(Strip(pending.Result, context)) : Awaited(pending, context);

        static async ValueTask<SortedSetPopResult> Awaited(ValueTask<SortedSetPopResult> pending, RespContext context)
            => Strip(await pending.ConfigureAwait(false), context);

        static SortedSetPopResult Strip(SortedSetPopResult result, RespContext context)
            => result.IsNull ? result : new SortedSetPopResult(context.UnprefixKey(result.Key), result.Entries);
    }

    internal static ValueTask<RedisStream[]> Unprefix(this ValueTask<RedisStream[]> pending, RespContext context)
    {
        if (!context.HasKeyPrefix) return pending;
        return pending.IsCompletedSuccessfully ? new(Strip(pending.Result, context)) : Awaited(pending, context);

        static async ValueTask<RedisStream[]> Awaited(ValueTask<RedisStream[]> pending, RespContext context)
            => Strip(await pending.ConfigureAwait(false), context);

        static RedisStream[] Strip(RedisStream[] streams, RespContext context) => Unprefix(streams, context.KeyPrefixBytes);
    }
}
