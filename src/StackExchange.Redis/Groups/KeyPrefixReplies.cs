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

        static RedisStream[] Strip(RedisStream[] streams, RespContext context)
        {
            for (var i = 0; i < streams.Length; i++)
            {
                streams[i] = new RedisStream(context.UnprefixKey(streams[i].Key), streams[i].Entries);
            }

            return streams;
        }
    }
}
