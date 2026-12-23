using System.Diagnostics.CodeAnalysis;

namespace StackExchange.Redis.Profiling
{
    /// <summary>
    /// What a profiled command was asked to do, for tracing: its key, and the script it ran.
    /// </summary>
    /// <remarks>
    /// These read what the library recorded about the request when it was profiled. They return <see langword="false"/>
    /// for an <see cref="IProfiledCommand"/> the library did not create, and when the request had nothing of that kind.
    /// </remarks>
    public static class ProfiledCommandExtensions
    {
        /// <summary>
        /// Get the command and its first key, as a trace would name it: <c>GET mykey</c>.
        /// </summary>
        /// <param name="command">The profiled command.</param>
        /// <param name="commandAndKey">The command and its first key; just the command, when it had no key.</param>
        /// <returns><see langword="true"/> when the request was recorded.</returns>
        /// <remarks>
        /// The key is as sent, so it includes any key prefix (<see cref="KeyspaceIsolation.DatabaseExtensions.WithKeyPrefix(IDatabase, RedisKey)"/>).
        /// For pub/sub the channel is reported instead.
        /// </remarks>
        public static bool TryGetCommandAndKey(this IProfiledCommand command, [NotNullWhen(true)] out string? commandAndKey)
        {
            commandAndKey = (command as ProfiledCommand)?.Request?.CommandAndKey;
            return commandAndKey is not null;
        }

        /// <summary>
        /// Get the first key the command named.
        /// </summary>
        /// <param name="command">The profiled command.</param>
        /// <param name="key">The first key, as sent, including any key prefix.</param>
        /// <returns><see langword="true"/> when the command named a key; <see langword="false"/> for a command with no key, and for pub/sub, which names a channel.</returns>
        public static bool TryGetKey(this IProfiledCommand command, out RedisKey key)
        {
            if ((command as ProfiledCommand)?.Request is { Key: { } bytes, KeyIsChannel: false })
            {
                key = bytes;
                return true;
            }

            key = default;
            return false;
        }

        /// <summary>
        /// Get the text of the script a script evaluation ran.
        /// </summary>
        /// <param name="command">The profiled command.</param>
        /// <param name="script">The script text.</param>
        /// <returns>
        /// <see langword="true"/> for <c>EVAL</c>, and for <c>EVALSHA</c> when this client loaded the script and still
        /// knows its text; <see langword="false"/> otherwise.
        /// </returns>
        public static bool TryGetScript(this IProfiledCommand command, [NotNullWhen(true)] out string? script)
        {
            script = (command as ProfiledCommand)?.Request?.Script;
            return script is not null;
        }
    }
}
