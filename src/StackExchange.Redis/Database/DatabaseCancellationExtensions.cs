using System;
using System.Threading;
using StackExchange.Redis.Interfaces;

namespace StackExchange.Redis;

/// <summary>
/// Cancellation for the <see cref="IDatabaseAsync"/> API, whose methods don't take a <see cref="CancellationToken"/>.
/// </summary>
public static class DatabaseCancellationExtensions
{
    // Was considered: returning a public struct that implements IDatabaseAsync, to avoid allocating the wrapper. Not
    // done, because every call allocates a Task anyway, the struct is boxed as soon as it is passed as an
    // IDatabaseAsync, and it would put the whole interface into the public API a second time, frozen. Making
    // RedisDatabase itself the struct fails too: the batch, transaction and group databases derive from it.
    // The interface also leaves room to change what is returned.
    //
    // Was considered: combining with a token that is already there. Not done: the token stands in for an argument, so
    // the last one wins, as it does for WithCancellation on a ConfiguredCancelableAsyncEnumerable<T>. Combining needs a
    // linked CancellationTokenSource, which somebody has to dispose; callers can create one and pass its token.

    /// <summary>
    /// Get a view of this database whose asynchronous commands are sent with <paramref name="cancellationToken"/>.
    /// </summary>
    /// <param name="database">The database to use; this must not be a batch or a transaction.</param>
    /// <param name="cancellationToken">
    /// The token to use, replacing any set by an earlier call; <see cref="CancellationToken.None"/> removes it.
    /// </param>
    /// <remarks>
    /// <para>
    /// This is for code that stays on the <see cref="IDatabaseAsync"/> API. The grouped API (<c>db.Strings</c>,
    /// <c>db.Hashes</c>, etc) takes a token on each method, and is preferred for new code. The groups do not use the
    /// token supplied here, even when they are reached through the returned database.
    /// </para>
    /// <para>
    /// Use the result for one call or one request, as you would the token itself. Don't store it: it would keep using
    /// a token whose request has finished.
    /// </para>
    /// <para>
    /// Cancelling stops waiting for the reply. A command that has already been written is still executed by the server.
    /// </para>
    /// </remarks>
    /// <exception cref="NotSupportedException">If <paramref name="database"/> is not from this library.</exception>
    /// <exception cref="InvalidOperationException">If <paramref name="database"/> is a batch or a transaction.</exception>
    public static IDatabaseAsync WithCancellation(this IDatabaseAsync database, CancellationToken cancellationToken)
    {
        if (database is null) throw new ArgumentNullException(nameof(database));
        if (database.GetCancellationToken() == cancellationToken) return database; // including "none" where there is none

        // ignoring the token would leave the caller believing that they can cancel, so this throws, as WithKeyPrefix does
        if (database.Context is not { Raw.Executor: not null } context)
        {
            throw new NotSupportedException(
                $"WithCancellation requires a database from this library; {database.GetType().Name} exposes no context to send through.");
        }

        // these are sent as a unit, so their commands can't be cancelled individually
        database.RejectFlags(DatabaseFeatureFlags.Batch | DatabaseFeatureFlags.Transaction);

        return new RedisDatabase(context, database.Multiplexer, database.GetAsyncState(), cancellationToken);
    }
}
