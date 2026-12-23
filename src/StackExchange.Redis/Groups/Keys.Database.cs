using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using RESPite;
using RESPite.Messages;

namespace StackExchange.Redis;

/// <content>
/// The commands that answer about the whole database rather than a key: <c>DBSIZE</c>, <c>FLUSHDB</c>, <c>SCAN</c>.
/// </content>
/// <remarks>
/// <para>
/// On the wire each of these is answered by one node, for its own keys. On a standalone server (or one endpoint, or a
/// sentinel-managed primary and its replicas) that is the whole database, and each method here is one command. In a
/// cluster each node holds only its shard, so each method sends to one node per shard and combines the answers; see
/// <see cref="RespShards"/>. The server-scoped forms on <see cref="RedisKeyspace"/> stay, for "this one node".
/// </para>
/// <para>
/// <b>None of them can be part of a batch or transaction</b>, on any deployment: in a cluster they are several
/// commands to several nodes, which neither can hold, and refusing everywhere means code that passes against one
/// server does not then fail against a cluster.
/// </para>
/// </remarks>
public static partial class Keys
{
    /// <summary>DBSIZE: how many keys the database holds.</summary>
    /// <param name="keys">The key command group.</param>
    /// <param name="flags">Command flags. In a cluster, the replica preference chooses the node asked in each shard.</param>
    /// <param name="cancellationToken">Cancels the request: one not yet written is never sent; one already written still runs on the server, and its reply is discarded.</param>
    /// <remarks>
    /// <para>
    /// <b>In a cluster this is not one snapshot.</b> Each shard is asked separately, over its own connection, and the
    /// counts are added up; keys written or deleted meanwhile may or may not be counted, and a slot that is migrating
    /// between nodes may be counted on both or neither. If any shard cannot answer, the call fails rather than returning
    /// a partial total.
    /// </para>
    /// <para>
    /// Not available in a batch or transaction, or when a key prefix is in force: <c>DBSIZE</c> counts every key in
    /// the database, and cannot be limited to the prefixed ones.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">The context is a batch or transaction, or has a key prefix.</exception>
    public static ValueTask<long> CountAsync(this RedisKeys keys, CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default)
    {
        var context = keys.Context;
        ThrowIfPrefixed(context, RedisCommand.DBSIZE);
        var shards = RespShards.Resolve(context.NonBlocking(), RedisCommand.DBSIZE, flags);
        if (shards is null) return context.SendAsync<long>($"{RedisCommand.DBSIZE}", flags, cancellationToken: cancellationToken);

        var pending = new ValueTask<long>[shards.Length];
        var started = 0;
        try
        {
            for (; started < pending.Length; started++)
            {
                pending[started] = shards[started].SendAsync<long>($"{RedisCommand.DBSIZE}", flags, cancellationToken: cancellationToken);
            }
        }
        catch
        {
            RespSlotSplit.Abandon(pending, started, null);
            throw;
        }

        return RespSlotSplit.Complete(context, SumAsync(pending));

        static async ValueTask<long> SumAsync(ValueTask<long>[] pending)
        {
            long total = 0;
            foreach (var count in await RespSlotSplit.GatherAsync(pending, null).ConfigureAwait(false))
            {
                total += count;
            }

            return total;
        }
    }

    /// <summary>FLUSHDB: remove every key from the database.</summary>
    /// <param name="keys">The key command group.</param>
    /// <param name="lazy">
    /// <see langword="true"/> to free the memory in the background (<c>ASYNC</c>, Redis 4.0 or later),
    /// <see langword="false"/> to free it before replying (<c>SYNC</c>, Redis 6.2 or later), or <see langword="null"/>
    /// to send neither and leave it to the server's <c>lazyfree-lazy-user-flush</c> setting. Servers differ there:
    /// Redis defaults to <c>SYNC</c>, and Valkey from 8.0 to <c>ASYNC</c>.
    /// </param>
    /// <param name="flags">Command flags.</param>
    /// <param name="cancellationToken">Cancels the request: one not yet written is never sent; one already written still runs on the server, and its reply is discarded.</param>
    /// <remarks>
    /// <para>
    /// <b>In a cluster this is one <c>FLUSHDB</c> per shard, not one operation.</b> They are sent to every primary
    /// together, and if any fails the call fails with the first error - but the shards that succeeded are already
    /// empty, and nothing can undo that. Keys in a slot that is migrating between nodes may survive on the node
    /// receiving them.
    /// </para>
    /// <para>
    /// An admin command: it needs <see cref="ConfigurationOptions.AllowAdmin"/>. Not available in a batch or
    /// transaction, or when a key prefix is in force: <c>FLUSHDB</c> empties the whole database, not just the prefixed
    /// keys.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">The context is a batch or transaction, or has a key prefix.</exception>
    public static ValueTask FlushAsync(this RedisKeys keys, bool? lazy = null, CommandFlags flags = CommandFlags.None, CancellationToken cancellationToken = default)
    {
        var context = keys.Context;
        ThrowIfPrefixed(context, RedisCommand.FLUSHDB);
        var shards = RespShards.Resolve(context.NonBlocking(), RedisCommand.FLUSHDB, flags);
        if (shards is null) return context.SendAsync($"{RedisCommand.FLUSHDB}{Keyspace.FlushMode(lazy)}", flags, cancellationToken: cancellationToken);

        var pending = new ValueTask<bool>[shards.Length];
        var started = 0;
        try
        {
            for (; started < pending.Length; started++)
            {
                pending[started] = Flag(shards[started].SendAsync($"{RedisCommand.FLUSHDB}{Keyspace.FlushMode(lazy)}", flags, cancellationToken: cancellationToken));
            }
        }
        catch
        {
            RespSlotSplit.Abandon(pending, started, null);
            throw;
        }

        var all = RespSlotSplit.Complete(context, AllAsync(pending));
        return all.IsCompletedSuccessfully ? default : new ValueTask(all.AsTask());

        static async ValueTask<bool> AllAsync(ValueTask<bool>[] pending)
        {
            await RespSlotSplit.GatherAsync(pending, null).ConfigureAwait(false);
            return true;
        }

        // GatherAsync is written for parts with results; a flush has none, so each part reports "done"
        static ValueTask<bool> Flag(ValueTask pending)
        {
            if (pending.IsCompletedSuccessfully) return new(true);
            return Awaited(pending);

            static async ValueTask<bool> Awaited(ValueTask pending)
            {
                await pending.ConfigureAwait(false);
                return true;
            }
        }
    }

    /// <summary>SCAN: every key in the database, driving the cursor for you.</summary>
    /// <param name="keys">The key command group.</param>
    /// <param name="pattern">Only return keys matching this glob; all of them when omitted. With a key prefix, the glob is matched after the prefix.</param>
    /// <param name="pageSize">The <c>COUNT</c> hint; the server's default when omitted.</param>
    /// <param name="type">
    /// Only return keys of this type (<c>TYPE</c>, Redis 6.0 or later): the name the <c>TYPE</c> command reports, such as
    /// <c>string</c>, <c>hash</c> or <c>zset</c>. All types when omitted.
    /// </param>
    /// <param name="flags">Command flags. In a cluster, the replica preference chooses the node scanned in each shard.</param>
    /// <param name="cancellationToken">Cancels the scan <b>between pages</b>.</param>
    /// <remarks>
    /// <para>
    /// <b>In a cluster this is one scan per shard, one after another</b>, each on the node it started on, and the keys
    /// are yielded as each shard returns them. <c>SCAN</c>'s guarantee - a key present for the whole scan is returned
    /// at least once - holds within each shard; a key that moves between shards while they are scanned (resharding, or
    /// a slot migration) may be returned twice or not at all. If any shard cannot be scanned, the sequence fails at that
    /// point; keys already yielded stay yielded.
    /// </para>
    /// <para>
    /// When the pattern (with any key prefix) can only match keys in one hash slot - it starts with a whole hash tag,
    /// such as <c>{user:1}:*</c>, or has no wildcard at all - only the shard holding that slot is scanned.
    /// </para>
    /// <para>
    /// <b>With a key prefix</b>, only keys under it are returned, and they are returned without it. The prefix is
    /// matched literally: any glob characters in it are escaped.
    /// </para>
    /// <para>
    /// There is no page-at-a-time form and no resume cursor here, because no single cursor spans several shards; for
    /// those, scan one server with <see cref="Keyspace.ScanPageAsync"/>. Not available in a batch or transaction.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">The context is a batch or transaction.</exception>
    public static IAsyncEnumerable<RedisKey> ScanAsync(
        this RedisKeys keys,
        RedisValue pattern = default,
        int? pageSize = null,
        string? type = null,
        CommandFlags flags = CommandFlags.None,
        CancellationToken cancellationToken = default)
    {
        if (pageSize <= 0) throw new ArgumentOutOfRangeException(nameof(pageSize));
        var context = keys.Context;
        var prefix = context.KeyPrefixBytes;
        RedisValue match = prefix is null
            ? (RedisBase.CursorUtils.IsNil(pattern) ? RedisValue.Null : pattern)
            : RespShards.PrefixPattern(prefix, pattern);
        var slot = match.IsNull ? -1 : RespShards.SlotOfPattern((byte[])match!);

        var send = context.NonBlocking();
        var shards = RespShards.Resolve(send, RedisCommand.SCAN, flags, slot) ?? [send];
        var handler = prefix is null
            ? Keyspace.KeyScanHandler
            : new RespScanPageHandler<RedisKey>((ref RespReader reader) => StripPrefix(reader.ReadRedisKey(), prefix));
        return ScanShardsAsync(shards, match, pageSize, type, flags, handler, cancellationToken);
    }

    private static async IAsyncEnumerable<RedisKey> ScanShardsAsync(
        RespContext[] shards,
        RedisValue match,
        int? pageSize,
        string? type,
        CommandFlags flags,
        RespScanPageHandler<RedisKey> handler,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var shard in shards)
        {
            long cursor = 0;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var page = await Page(shard, cursor, match, pageSize, type, flags, handler, cancellationToken).ConfigureAwait(false);
                var items = page.Items;
                for (var i = 0; i < items.Length; i++)
                {
                    yield return items.Span[i];
                }

                cursor = page.Cursor;
            }
            while (cursor != 0);
        }

        // the frame is a ref struct, so it is rendered and sent here rather than in the iterator
        static ValueTask<RespScanPage<RedisKey>> Page(
            RespContext shard, long cursor, RedisValue match, int? pageSize, string? type, CommandFlags flags, RespScanPageHandler<RedisKey> handler, CancellationToken cancellationToken)
        {
            var frame = Keyspace.ScanFrame(shard, cursor, match, pageSize, type);
            return shard.SendAsync(ref frame, flags.WithScanCursorCategory(cursor), handler, RespScan.ForSend(shard, cancellationToken));
        }
    }

    /// <summary>A scanned key without the prefix the <c>MATCH</c> required of it.</summary>
    /// <remarks>
    /// Every key the server returns matched the escaped prefix, so one that does not start with it means the pattern
    /// was built wrongly - and returning it, prefix and all, would hand out a key from outside the caller's keyspace.
    /// </remarks>
    private static RedisKey StripPrefix(RedisKey key, byte[] prefix)
    {
        byte[]? bytes = key;
        if (bytes is null || bytes.Length < prefix.Length || !new ReadOnlySpan<byte>(bytes, 0, prefix.Length).SequenceEqual(prefix))
        {
            throw new RedisException("SCAN returned a key outside the key prefix.");
        }

        return new RedisKey(null, new ReadOnlySpan<byte>(bytes, prefix.Length, bytes.Length - prefix.Length).ToArray());
    }

    private static void ThrowIfPrefixed(RespContext context, RedisCommand command)
    {
        // as RANDOMKEY: these act on the WHOLE database, which a prefixed context cannot narrow to its own keys
        if (context.HasKeyPrefix)
        {
            throw new NotSupportedException(
                $"{command} is not supported when a key prefix is in force: it acts on the entire database, not the prefixed keys.");
        }
    }
}
