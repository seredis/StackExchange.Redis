using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using RESPite;
using RESPite.Messages;
using StackExchange.Redis.Protocol;

namespace StackExchange.Redis
{
    /// <summary>
    /// Declares a method whose body is a Lua script; the StackExchange.Redis source generator implements it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Put this on a <c>static partial</c> extension method in a <c>static partial</c> class. The receiver is the
    /// thing the script runs against: <see cref="RedisScripts"/>, <c>IDatabase</c>, or any other
    /// <see cref="IRespKeyspaceTarget"/>. The return type is <c>ValueTask</c> or <c>ValueTask&lt;T&gt;</c>.
    /// </para>
    /// <para>
    /// <b>The script is plain Lua, and its parameters are the method's.</b> A name the script reads without declaring
    /// it is bound to the method parameter of the same name: <c>RedisKey</c> parameters become <c>KEYS</c>, everything
    /// else <c>ARGV</c>, each converted to a Lua value of the matching kind. <c>CommandFlags</c> and
    /// <c>CancellationToken</c> parameters are recognised by type and never sent.
    /// </para>
    /// <para>
    /// The script is checked when the project builds: a Lua syntax error, a parameter the script never reads, and a
    /// name that is neither a parameter nor a Redis global are all reported then, rather than when the script runs.
    /// </para>
    /// </remarks>
    [Experimental(Experiments.DeclaredScripts, UrlFormat = Experiments.UrlFormat)]
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class RedisScriptAttribute : Attribute
    {
        /// <summary>Declares the method's body as a Lua script.</summary>
        /// <param name="script">The Lua script; it must be a constant.</param>
        public RedisScriptAttribute(string script) => Script = script;

        /// <summary>The Lua script, as declared.</summary>
        public string Script { get; }

        /// <summary>
        /// What the script does, as a retry category: what a retry policy may safely replay, and whether the script
        /// only reads. One of <see cref="CommandFlags.CommandRetryReadOnly"/>,
        /// <see cref="CommandFlags.CommandRetryWriteChecked"/>, <see cref="CommandFlags.CommandRetryWriteLastWins"/>,
        /// <see cref="CommandFlags.CommandRetryWriteAccumulating"/> (the default) or
        /// <see cref="CommandFlags.CommandRetryNever"/>; anything else is a build error.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <see cref="CommandFlags.CommandRetryReadOnly"/> makes it a read-only script: it is sent as <c>EVALSHA_RO</c>
        /// (Redis 7.0 and later), and may be sent to a replica. Any other category sends <c>EVALSHA</c>.
        /// </para>
        /// <para>
        /// The default is the most cautious write, so a script is only retried when it says it is safe to be. A caller
        /// who passes their own retry category in the method's <see cref="CommandFlags"/> parameter overrides this one,
        /// as with any other command.
        /// </para>
        /// </remarks>
        public CommandFlags Retry { get; set; }

        /// <summary>
        /// The reply handler, for a return type the generator has no handler for: a type implementing
        /// <c>IRespHandler&lt;T&gt;</c> for the method's <c>ValueTask&lt;T&gt;</c>, with a public parameterless
        /// constructor.
        /// </summary>
        public Type? Handler { get; set; }
    }

    /// <summary>
    /// A Lua script ready to send: its text, its SHA1 and its retry category.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What a <see cref="RedisScriptAttribute"/> method holds, once, in a static field. It can be used by hand too,
    /// with <see cref="Scripts.EvaluateAsync{TResult}(RedisScripts, RedisScript, ReadOnlySpan{RedisKey}, ReadOnlySpan{RedisValue}, IRespHandler{TResult}, CommandFlags, CancellationToken)"/>.
    /// </para>
    /// <para>
    /// Sending one works as <c>Scripts.EvaluateAsync(string, ...)</c> does: <c>EVALSHA</c>, preceded by
    /// <c>SCRIPT LOAD</c> on an endpoint not yet known to have the script, and repaired with <c>EVAL</c> if the
    /// server has forgotten it.
    /// </para>
    /// <para>
    /// <b>Create one per script, once</b>, typically in a static field, and share it: each multiplexer remembers the
    /// instance, so after the first call it doesn't look the text up again. A new instance per call works, but is
    /// looked up by text every time, and each instance is remembered.
    /// </para>
    /// </remarks>
    [Experimental(Experiments.DeclaredScripts, UrlFormat = Experiments.UrlFormat)]
    public sealed class RedisScript
    {
        /// <summary>Describe a script.</summary>
        /// <param name="script">The Lua script, exactly as it should be sent.</param>
        /// <param name="retry">
        /// What the script does, as a retry category; see <see cref="RedisScriptAttribute.Retry"/>.
        /// <see cref="CommandFlags.None"/> means <see cref="CommandFlags.CommandRetryWriteAccumulating"/>.
        /// </param>
        public RedisScript(string script, CommandFlags retry = CommandFlags.None)
        {
            Script = script ?? throw new ArgumentNullException(nameof(script));
            Retry = retry switch
            {
                CommandFlags.None => CommandFlags.CommandRetryWriteAccumulating,
                CommandFlags.CommandRetryReadOnly or CommandFlags.CommandRetryWriteChecked or CommandFlags.CommandRetryWriteLastWins
                    or CommandFlags.CommandRetryWriteAccumulating or CommandFlags.CommandRetryNever => retry,
                _ => throw new ArgumentOutOfRangeException(nameof(retry), retry, "A script's retry category must be one of CommandRetryReadOnly, CommandRetryWriteChecked, CommandRetryWriteLastWins, CommandRetryWriteAccumulating or CommandRetryNever, with no other flags."),
            };
            Hash = Scripts.Sha1Hex(script);
        }

        /// <summary>The Lua script, exactly as it is sent.</summary>
        public string Script { get; }

        /// <summary>What the script does, as a retry category; never <see cref="CommandFlags.None"/>.</summary>
        public CommandFlags Retry { get; }

        /// <summary>Whether the script only reads: its <see cref="Retry"/> is <see cref="CommandFlags.CommandRetryReadOnly"/>.</summary>
        public bool IsReadOnly => Retry is CommandFlags.CommandRetryReadOnly;

        /// <summary>The script's SHA1, in lower-case hex: what <c>EVALSHA</c> and <c>SCRIPT LOAD</c> use.</summary>
        public string Hash { get; }

        /// <inheritdoc/>
        public override string ToString() => Hash;

        /// <summary>
        /// The script-cache entry of the first multiplexer to run this script, so its calls skip looking the text up;
        /// any other multiplexer keeps its entry in its own cache. See <c>RedisScriptCache.Find</c>.
        /// </summary>
        internal object? CachedEntry;
    }

    /// <content>
    /// Sending a <see cref="RedisScript"/>: what generated <see cref="RedisScriptAttribute"/> methods call.
    /// </content>
    public static partial class Scripts
    {
        /// <summary>Run a script and read its reply with a handler.</summary>
        /// <typeparam name="TResult">What the handler reads the reply as.</typeparam>
        /// <param name="scripts">The scripting command group.</param>
        /// <param name="script">The script.</param>
        /// <param name="keys">The keys the script accesses; these route the command.</param>
        /// <param name="args">Everything else the script needs.</param>
        /// <param name="handler">Reads the reply.</param>
        /// <param name="flags">Command flags.</param>
        /// <param name="cancellationToken">Cancels the request: one not yet written is never sent; one already written still runs on the server, and its reply is discarded.</param>
        /// <remarks>
        /// <c>EVALSHA</c>, or <c>EVALSHA_RO</c> when <see cref="RedisScript.IsReadOnly"/>, preceded by <c>SCRIPT LOAD</c>
        /// when needed: the same path as <c>EvaluateAsync(string, ...)</c>, with a typed reply. The script's
        /// <see cref="RedisScript.Retry"/> category applies unless <paramref name="flags"/> names one.
        /// </remarks>
        [Experimental(Experiments.DeclaredScripts, UrlFormat = Experiments.UrlFormat)]
        public static ValueTask<TResult> EvaluateAsync<TResult>(
            this RedisScripts scripts,
            RedisScript script,
            ReadOnlySpan<RedisKey> keys,
            ReadOnlySpan<RedisValue> args,
            IRespHandler<TResult> handler,
            CommandFlags flags = CommandFlags.None,
            CancellationToken cancellationToken = default)
        {
            if (script is null) throw new ArgumentNullException(nameof(script));
            if (handler is null) throw new ArgumentNullException(nameof(handler));
            return Evaluate(scripts, script.Script, keys, args, flags.WithRetryCategory(script.Retry), script.IsReadOnly, handler, cancellationToken, script);
        }

        /// <summary>Run a script for its effect, discarding its reply.</summary>
        /// <param name="scripts">The scripting command group.</param>
        /// <param name="script">The script.</param>
        /// <param name="keys">The keys the script accesses; these route the command.</param>
        /// <param name="args">Everything else the script needs.</param>
        /// <param name="flags">Command flags.</param>
        /// <param name="cancellationToken">Cancels the request: one not yet written is never sent; one already written still runs on the server, and its reply is discarded.</param>
        /// <remarks>An error reply still fails the task; only a successful reply is discarded.</remarks>
        [Experimental(Experiments.DeclaredScripts, UrlFormat = Experiments.UrlFormat)]
        public static ValueTask ExecuteAsync(
            this RedisScripts scripts,
            RedisScript script,
            ReadOnlySpan<RedisKey> keys,
            ReadOnlySpan<RedisValue> args,
            CommandFlags flags = CommandFlags.None,
            CancellationToken cancellationToken = default)
        {
            if (script is null) throw new ArgumentNullException(nameof(script));
            var pending = Evaluate(scripts, script.Script, keys, args, flags.WithRetryCategory(script.Retry), script.IsReadOnly, IgnoreReply.Instance, cancellationToken, script);
            if (pending.IsCompletedSuccessfully)
            {
                _ = pending.Result;
                return default;
            }

            return new ValueTask(pending.AsTask());
        }

        /// <summary>Accepts any reply that isn't an error; errors never reach a handler.</summary>
        private sealed class IgnoreReply : IRespHandler<bool>
        {
            public static readonly IgnoreReply Instance = new();

            public bool Parse(ref RespReader reader) => true;
        }
    }
}
