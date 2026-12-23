namespace StackExchange.Redis
{
    internal partial class RedisDatabase
    {
        /// <summary>A profiled script command, carrying the script text, for the OpenTelemetry contrib instrumentation.</summary>
        /// <remarks>
        /// Named and nested as the v3 type was, with the field name it used, because the contrib finds the script by
        /// looking for exactly this type and then a <c>script</c> or <c>_script</c> field on it; see <see cref="Message"/>.
        /// </remarks>
        internal sealed class ScriptEvalMessage : Message
        {
            private readonly string _script;

            internal ScriptEvalMessage(RedisCommand command, byte[]? key, string script)
                : base(command, key) => _script = script;

            internal override string? Script => _script;

            /// <inheritdoc/>
            public override string ToString() => CommandAndKey + " " + _script;
        }
    }
}
