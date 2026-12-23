using System;
using System.Collections.Generic;

namespace StackExchange.Redis
{
    /// <summary>
    /// Sending a command that answers about a node's whole keyspace to every shard of a database: <c>DBSIZE</c>,
    /// <c>FLUSHDB</c>, <c>SCAN</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// On one server, or behind one endpoint, these are one command and answer for the whole database. In a cluster each
    /// node answers only for its own slots, so the database's answer is one per shard, combined. <b>One node per
    /// shard</b>, never every node: a replica holds its primary's keys, so asking both would count them twice. Which node
    /// of a shard is chosen by the caller's flags, exactly as a keyed command in that shard would be.
    /// </para>
    /// <para>
    /// Each shard's context is pinned to the node chosen for it, as <see cref="RespContext.WithServerFor"/> pins: a
    /// <c>SCAN</c> cursor means nothing to any other node, and the parts are only meaningful together if each one
    /// answered for the shard it was sent to.
    /// </para>
    /// </remarks>
    internal static class RespShards
    {
        /// <summary>
        /// One context per shard, each pinned to the node <paramref name="flags"/> choose; or null when the database is
        /// a single shard, and the command should be sent through <paramref name="context"/> as it is.
        /// </summary>
        /// <param name="context">The database context.</param>
        /// <param name="command">The command, which decides whether a replica may serve it.</param>
        /// <param name="flags">The caller's flags.</param>
        /// <param name="slot">The one slot every key in question is known to be in; or -1 for all of them.</param>
        /// <exception cref="NotSupportedException">The context is a batch or transaction.</exception>
        /// <exception cref="RedisConnectionException">The slot map is not known, has a gap, or no node can serve a shard.</exception>
        /// <exception cref="RedisCommandException">A replica was demanded for a write.</exception>
        internal static RespContext[]? Resolve(RespContext context, RedisCommand command, CommandFlags flags, int slot = -1)
        {
            // nothing to route, so the send fails the same way it always would
            if (context.Executor is not { } executor) return null;

            // a fan-out is several commands to several nodes, which a batch cannot send as one run and MULTI cannot
            // hold at all; refused everywhere, standalone included, so code does not pass in development and fail
            // against a cluster
            if (executor.Accumulates)
            {
                throw new NotSupportedException(
                    $"{command} is sent to every shard of the database, so it cannot be part of a batch or transaction.");
            }

            CommandFlagsInternal.ThrowIfPreferAnyCombined(flags);
            if (CommandFlagsInternal.GetPrimaryReplicaFlags(flags) == CommandFlags.DemandReplica && command.IsPrimaryOnly())
            {
                throw new RedisCommandException($"Command cannot be issued to a replica: {command}");
            }

            var topology = context.Topology;
            if (topology is null || topology.State == RespClusterState.No) return null; // one shard

            // a cluster (or not yet known not to be one) with no map to route by: asking whichever node is to hand
            // would answer for one shard and look like the whole database
            if (!topology.RoutesBySlot) throw NoSlotMap(command);

            List<int>? slots;
            if (slot >= 0)
            {
                if (topology.Owners(slot) is null) throw NoSlotMap(command);
                slots = [slot];
            }
            else
            {
                slots = topology.ShardSlots() ?? throw NoSlotMap(command);
            }

            var shards = new RespContext[slots.Count];
            for (var i = 0; i < shards.Length; i++)
            {
                var target = executor.ResolveForSlot(slots[i], command, flags) ?? throw NoEndpoint();

                // resolving went through the database layer to the server underneath, so put the database back
                if (context.Database >= 0 && target.Database != context.Database)
                {
                    target = target.WithDatabase(context.Database) ?? throw new NotSupportedException(
                        $"The executor for this server ({target.GetType().Name}) cannot be pointed at database {context.Database}.");
                }

                shards[i] = context.WithExecutor(target);
            }

            return shards;
        }

        private static RedisConnectionException NoSlotMap(RedisCommand command)
            => new(
                ConnectionFailureType.UnableToResolvePhysicalConnection,
                CommandFlags.CommandRetryNever,
                $"{command} must be sent to every shard, and the cluster's slot map is not known or does not cover every slot.",
                null,
                CommandStatus.WaitingToBeSent);

        private static RedisConnectionException NoEndpoint()
            => new(
                ConnectionFailureType.UnableToResolvePhysicalConnection,
                CommandFlags.CommandRetryNever,
                "No endpoint is available to serve this command.",
                null,
                CommandStatus.WaitingToBeSent);

        /// <summary>
        /// <paramref name="prefix"/> with every glob metacharacter escaped, followed by <paramref name="pattern"/>
        /// (or <c>*</c>): a <c>MATCH</c> that matches the caller's pattern within the prefix, and nothing else.
        /// </summary>
        /// <param name="prefix">The key prefix, matched literally.</param>
        /// <param name="pattern">The caller's glob, kept as a glob; nil for everything.</param>
        /// <remarks>
        /// <c>\</c>, <c>*</c>, <c>?</c>, <c>[</c> and <c>]</c> each get a <c>\</c> in front. Unescaped, a prefix of
        /// <c>tenant[1]:</c> is a character class matching <c>tenant1:</c> - another tenant's keys - and a prefix ending
        /// in <c>\</c> escapes the caller's first character. <c>^</c> and <c>-</c> only mean anything inside brackets,
        /// which escaping <c>[</c> rules out.
        /// </remarks>
        internal static byte[] PrefixPattern(ReadOnlySpan<byte> prefix, in RedisValue pattern)
        {
            byte[]? tail = RedisBase.CursorUtils.IsNil(pattern) ? null : (byte[]?)pattern;
            var escapes = 0;
            foreach (var b in prefix)
            {
                if (IsGlobSpecial(b)) escapes++;
            }

            var result = new byte[prefix.Length + escapes + (tail?.Length ?? 1)];
            var at = 0;
            foreach (var b in prefix)
            {
                if (IsGlobSpecial(b)) result[at++] = (byte)'\\';
                result[at++] = b;
            }

            if (tail is null)
            {
                result[at] = (byte)'*';
            }
            else
            {
                tail.CopyTo(result, at);
            }

            return result;
        }

        private static bool IsGlobSpecial(byte b) => b is (byte)'\\' or (byte)'*' or (byte)'?' or (byte)'[' or (byte)']';

        /// <summary>
        /// The one cluster slot every key matching <paramref name="pattern"/> must be in; or -1 if keys in more than one
        /// slot could match.
        /// </summary>
        /// <param name="pattern">The whole <c>MATCH</c> pattern, prefix included.</param>
        /// <remarks>
        /// <para>
        /// A key's slot is decided by its first <c>{</c> and the first <c>}</c> after it, when there is anything between
        /// them, and by the whole key otherwise. So the slot is fixed when the pattern's <i>literal</i> start - everything
        /// before its first unescaped <c>*</c>, <c>?</c> or <c>[</c>, escapes undone - holds that whole tag, or when the
        /// pattern has no wildcard at all and so matches one key. Anything else could match keys anywhere.
        /// </para>
        /// <para>
        /// Escapes are undone as the server's matcher reads them: <c>\x</c> is a literal <c>x</c>, and a <c>\</c> at the
        /// very end is a literal <c>\</c>.
        /// </para>
        /// </remarks>
        internal static int SlotOfPattern(ReadOnlySpan<byte> pattern)
        {
            var literal = new byte[pattern.Length];
            var length = 0;
            var wildcard = false;
            for (var i = 0; i < pattern.Length; i++)
            {
                var b = pattern[i];
                if (b is (byte)'*' or (byte)'?' or (byte)'[')
                {
                    wildcard = true;
                    break;
                }

                if (b == (byte)'\\' && i + 1 < pattern.Length) b = pattern[++i];
                literal[length++] = b;
            }

            var key = literal.AsSpan(0, length);
            if (!wildcard) return ServerSelectionStrategy.GetHashSlot(new RedisKey(null, key.ToArray()));

            var open = key.IndexOf((byte)'{');
            if (open < 0) return -1;
            var close = key.Slice(open + 1).IndexOf((byte)'}');
            if (close <= 0) return -1; // no closing brace yet, or an empty tag, which hashes the whole key
            return ServerSelectionStrategy.GetHashSlot(new RedisKey(null, key.Slice(0, open + close + 2).ToArray()));
        }
    }
}
