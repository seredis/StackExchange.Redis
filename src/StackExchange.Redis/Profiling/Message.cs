using System;
using System.Text;
using RESPite.Messages;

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
        private byte[]? _key;
        private string? _commandAndKey;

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
                    _key = null;
                }

                return _commandAndKey;
            }
        }

        /// <inheritdoc/>
        public override string ToString() => CommandAndKey;

        /// <summary>Describe a request for profiling, from its rendered bytes.</summary>
        /// <param name="command">The command.</param>
        /// <param name="request">The request as rendered; empty when it is not available.</param>
        /// <param name="scripts">Where an EVALSHA's script text can be found, by hash.</param>
        /// <remarks>
        /// The first key is the first argument for nearly every command, and is what v3 reported. Scripts are
        /// the exception: <c>EVAL script numkeys key ...</c>, so the key is the fourth element, and the script
        /// text itself is reported separately (<see cref="RedisDatabase.ScriptEvalMessage"/>), as v3 did.
        /// </remarks>
        internal static Message Capture(RedisCommand command, ReadOnlySpan<byte> request, Caching.RespScriptCache? scripts = null)
        {
            byte[]? key = null;
            string? script = null;
            var isScript = command is RedisCommand.EVAL or RedisCommand.EVALSHA or RedisCommand.EVAL_RO or RedisCommand.EVALSHA_RO;
            if (!request.IsEmpty)
            {
                try
                {
                    var reader = new RespReader(request);
                    if (reader.TryMoveNext() && reader.IsAggregate && reader.AggregateLength() >= 2
                        && reader.TryMoveNext() // the command itself
                        && reader.TryMoveNext() && reader.IsScalar)
                    {
                        if (!isScript)
                        {
                            key = reader.ReadByteArray();
                        }
                        else
                        {
                            // EVAL sends the script itself; EVALSHA only its hash, which the script cache can usually
                            // turn back into the text v3 reported (it held the script, whichever it sent)
                            script = command is RedisCommand.EVAL or RedisCommand.EVAL_RO
                                ? reader.ReadString()
                                : reader.ReadString() is { } hash ? scripts?.FindScript(hash) : null;
                            if (reader.TryMoveNext() && reader.IsScalar && reader.TryReadInt64(out var keys) && keys > 0
                                && reader.TryMoveNext() && reader.IsScalar)
                            {
                                key = reader.ReadByteArray();
                            }
                        }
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
    }
}
