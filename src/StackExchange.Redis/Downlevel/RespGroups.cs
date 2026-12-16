using System.Diagnostics.CodeAnalysis;
using RESPite;

namespace StackExchange.Redis.Downlevel
{
    /// <summary>
    /// The command groups as <b>methods</b>, for compilers older than C# 14.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>db.Strings</c> is an extension <i>property</i>, which needs C# 14. The commands themselves are
    /// ordinary extension methods and bind anywhere, so only the group accessors are out of reach - and
    /// <c>db.Strings().GetAsync(key)</c> puts them back. Verified against real toolchains: Mono/net472 at
    /// C# 7.3, the .NET 6 SDK at C# 10 and the .NET 8 SDK at C# 12 all compile this with the property in
    /// scope at the same time, because extension-block metadata is <b>invisible</b> to a compiler that
    /// predates it, rather than merely unusable.
    /// </para>
    /// <para>
    /// <b>Do not import this on C# 14 or later.</b> There the property is visible, and having both in scope
    /// makes <c>db.Strings</c> ambiguous (<c>CS9339</c>). That is a compile error rather than a silent
    /// misbind, and it cannot misbehave at run time - both spellings construct the same value over the same
    /// context - but it is why this is a separate namespace you opt into rather than something always in
    /// scope.
    /// </para>
    /// <para>
    /// A down-level consumer imports <i>both</i> namespaces: this one for the groups, and
    /// <c>StackExchange.Redis</c> itself for the commands that hang off them. (That used to say
    /// <c>StackExchange.Redis.Interpolated</c>, which no longer exists - the context surface moved to the
    /// root, because it is the primary API.)
    /// </para>
    /// </remarks>
    public static class RespGroups
    {
        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).Arrays"/>
        public static RedisArrays Arrays<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisArrays(target.Raw);

        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).Bitmaps"/>
        public static RedisBitmaps Bitmaps<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisBitmaps(target.Raw);

        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).Geospatial"/>
        public static RedisGeospatial Geospatial<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisGeospatial(target.Raw);

        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).Hashes"/>
        public static RedisHashes Hashes<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisHashes(target.Raw);

        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).HyperLogLog"/>
        public static RedisHyperLogLog HyperLogLog<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisHyperLogLog(target.Raw);

        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).Keys"/>
        public static RedisKeys Keys<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisKeys(target.Raw);

        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).Lists"/>
        public static RedisLists Lists<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisLists(target.Raw);

        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).Scripts"/>
        public static RedisScripts Scripts<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisScripts(target.Raw);

        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).PubSub"/>
        /// <remarks>
        /// Only the database form: publishing is not keyspace-scoped, so there is no
        /// <c>IRespKeyspaceTarget</c> accessor for the shim to mirror.
        /// </remarks>
        public static RedisPubSub PubSub<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisPubSub(target.Raw);

        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).Sets"/>
        public static RedisSets Sets<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisSets(target.Raw);

        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).SortedSets"/>
        public static RedisSortedSets SortedSets<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisSortedSets(target.Raw);

        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).Streams"/>
        public static RedisStreams Streams<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisStreams(target.Raw);

        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).Strings"/>
        public static RedisStrings Strings<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisStrings(target.Raw);

        /// <inheritdoc cref="RespDatabaseExtensions.extension{TTarget}(TTarget).VectorSets"/>
        public static RedisVectorSets VectorSets<TTarget>(this TTarget target) where TTarget : IRespKeyspaceTarget => new RedisVectorSets(target.Raw);
    }
}
