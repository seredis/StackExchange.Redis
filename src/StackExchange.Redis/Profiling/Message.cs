using System;
using System.Text;
using RESPite.Messages;
using StackExchange.Redis.Protocol;

namespace StackExchange.Redis
{
    /// <summary>
    /// What a profiled command was, as the v3 core's request type described it: kept, by name and shape, for the
    /// OpenTelemetry contrib Redis instrumentation, which reads it by reflection.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A compatibility shape, not a request type.</b> v3 profiled its <c>Message</c> - the request object
    /// itself - and <c>OpenTelemetry.Instrumentation.StackExchangeRedis</c> reads a private field called
    /// <c>Message</c> off <see cref="Profiling.ProfiledCommand"/> and then a <c>CommandAndKey</c> property off
    /// whatever it holds, to name each span (<c>db.statement</c> / <c>db.query.text</c>). The v4 core has no
    /// such object, so without this the field is missing and every span is named by the bare command (#2897).
    /// The type's full name matters too: the contrib asks the trimmer to keep
    /// <c>StackExchange.Redis.Message.CommandAndKey</c>.
    /// </para>
    /// <para>
    /// <b>Only exists while profiling.</b> One is captured per profiled command, before the request is handed
    /// to a connection (after which its buffer can be recycled), by copying the first key's bytes. The string
    /// is only built if something asks for it.
    /// </para>
    /// </remarks>
    internal class Message
    {
        private readonly RedisCommand _command;
        private readonly byte[]? _key;
        private string? _commandAndKey;

        /// <summary>The first key (or, for pub/sub, the channel), as sent; null when there was none.</summary>
        internal byte[]? Key => _key;

        /// <summary>Whether <see cref="Key"/> is a channel rather than a key.</summary>
        internal bool KeyIsChannel => IsPubSub(_command);

        /// <summary>The script text, for a script evaluation whose text is known; otherwise null.</summary>
        internal virtual string? Script => null;

        protected Message(RedisCommand command, byte[]? key)
        {
            _command = command;
            _key = key;
        }

        /// <summary>The command and its first key, as v3 reported it: <c>GET mykey</c>.</summary>
        /// <remarks>Public, on an internal type, because the contrib's property lookup falls back to public members.</remarks>
        public string CommandAndKey
        {
            get
            {
                if (_commandAndKey is null)
                {
                    var command = _command == RedisCommand.NONE ? string.Empty : _command.ToString();
                    var key = _key;
                    _commandAndKey = key is null ? command : command + " " + Encoding.UTF8.GetString(key);
                }

                return _commandAndKey;
            }
        }

        /// <inheritdoc/>
        public override string ToString() => CommandAndKey;

        /// <summary>Describe a request for profiling, from its rendered bytes.</summary>
        /// <param name="command">The command.</param>
        /// <param name="request">The request as rendered; empty when it is not available.</param>
        /// <param name="keyMarks">Which of its arguments are keys, relative to its start, as the request builder recorded them.</param>
        /// <param name="scripts">Where an EVALSHA's script text can be found, by hash.</param>
        /// <remarks>
        /// <para>
        /// The key is the first argument the builder marked as a key - not the first argument, which for a
        /// script is its text, for <c>CLIENT SETNAME</c> a subcommand, and so on. A command with no key reports
        /// the bare command, as v3 did. Pub/sub reports the channel, as v3 did, although a channel is not a key.
        /// </para>
        /// <para>
        /// Scripts also carry their text, reported separately (<see cref="RedisDatabase.ScriptEvalMessage"/>), as
        /// v3 did.
        /// </para>
        /// </remarks>
        internal static Message Capture(RedisCommand command, ReadOnlySpan<byte> request, ulong keyMarks, Caching.RedisScriptCache? scripts = null)
        {
            byte[]? key = null;
            string? script = null;
            if (!request.IsEmpty)
            {
                try
                {
                    key = IsPubSub(command) ? ReadArgument(request, 1) : FirstKey(request, keyMarks);
                    if (command is RedisCommand.EVAL or RedisCommand.EVAL_RO)
                    {
                        script = ReadArgument(request, 1) is { } text ? Encoding.UTF8.GetString(text) : null;
                    }
                    else if (command is RedisCommand.EVALSHA or RedisCommand.EVALSHA_RO)
                    {
                        // EVALSHA sends only the hash; the script cache can usually turn it back into the text, which
                        // is what v3 reported (it held the script, whichever command it sent)
                        script = ReadArgument(request, 1) is { } hash ? scripts?.FindScript(Encoding.UTF8.GetString(hash)) : null;
                    }
                }
                catch
                {
                    // a profile that throws is worse than a profile that is vague
                }
            }

            if (key is { Length: 0 }) key = null;
            return script is null ? new Message(command, key) : new RedisDatabase.ScriptEvalMessage(command, key, script);
        }

        private static bool IsPubSub(RedisCommand command) => command is RedisCommand.PUBLISH or RedisCommand.SPUBLISH
            or RedisCommand.SUBSCRIBE or RedisCommand.SSUBSCRIBE or RedisCommand.PSUBSCRIBE
            or RedisCommand.UNSUBSCRIBE or RedisCommand.SUNSUBSCRIBE or RedisCommand.PUNSUBSCRIBE;

        private static byte[]? FirstKey(ReadOnlySpan<byte> request, ulong keyMarks)
        {
            if (keyMarks == 0) return null;

            if ((keyMarks & RespRequestFrame.OverflowFlag) == 0)
            {
                // one or two keys: the first one's offset, pointing at its '$'
                var offset = (int)(keyMarks & RespRequestFrame.SlotMask);
                if (offset <= 0 || offset >= request.Length) return null;
                var reader = new RespReader(request.Slice(offset));
                return reader.TryMoveNext() && reader.IsScalar ? reader.ReadByteArray() : null;
            }

            // more: a bitmap of argument indices; bit 0 is the truncation flag (argument 0 is the command)
            var bitmap = keyMarks & ~(RespRequestFrame.OverflowFlag | RespRequestFrame.TruncatedFlag);
            if (bitmap == 0) return null;
            var index = 0;
            while ((bitmap & 1) == 0)
            {
                bitmap >>= 1;
                index++;
            }

            return ReadArgument(request, index);
        }

        /// <summary>The argument at <paramref name="index"/> (0 is the command), or null.</summary>
        private static byte[]? ReadArgument(ReadOnlySpan<byte> request, int index)
        {
            var reader = new RespReader(request);
            if (!reader.TryMoveNext() || !reader.IsAggregate || reader.AggregateLength() <= index) return null;
            for (int i = 0; i <= index; i++)
            {
                if (!reader.TryMoveNext() || !reader.IsScalar) return null;
            }

            return reader.ReadByteArray();
        }
    }
}
