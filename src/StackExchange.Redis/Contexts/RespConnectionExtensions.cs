using System;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using StackExchange.Redis.Caching;

namespace StackExchange.Redis
{
    /// <summary>
    /// Reaches a <see cref="RespContext"/> directly from a connection.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A front door, not a shortcut.</b> <c>GetDatabase().Context</c> has always worked and still does;
    /// these exist so that the context surface is findable from the object everybody already has, without
    /// having to know that a database is the thing that carries one.
    /// </para>
    /// <para>
    /// <b>Extension methods rather than interface members</b>, deliberately. <see cref="IConnectionMultiplexer"/>
    /// is the most widely implemented type in this library's ecosystem - test doubles, wrappers, decorators -
    /// and adding a member to it is a binary break for every one of them. An extension breaks nobody and
    /// works on all of them, including implementations this library has never seen.
    /// </para>
    /// <para>
    /// <b>And no type test.</b> The obvious optimisation - sniff for the concrete multiplexer and take a
    /// direct path - would buy nothing: <see cref="IConnectionMultiplexer.GetDatabase"/> hands back a
    /// <i>cached</i> instance for databases 0-16 with no async-state, and that instance memoises its own
    /// context, so the route below is already two cached lookups and no allocation. It would also have to
    /// duplicate the default-database resolution and the proxy check that these methods inherit for free by
    /// going through the real ones - two paths that must agree, which is the failure this whole design
    /// keeps removing. If a genuinely cheaper route ever exists, it can be type-tested here without the
    /// signature changing; nothing is given up by not doing it now.
    /// </para>
    /// </remarks>
    // RS0026 warns that overloads carrying optional parameters can become ambiguous later. Not here: the
    // GetServerContext overloads are told apart by their FIRST parameter - an EndPoint or a host string -
    // and neither has a default, so a call can only bind to one of them however many optionals follow.
    [SuppressMessage("ApiDesign", "RS0026:Do not add multiple overloads with optional parameters", Justification = "Overloads differ in a leading parameter that has no default; see the comment above")]
    public static class RespConnectionExtensions
    {
        /// <summary>
        /// The context for a database on this connection: the entry point to the command groups.
        /// </summary>
        /// <param name="multiplexer">The connection.</param>
        /// <param name="db">The database index; the connection's default when omitted.</param>
        /// <param name="asyncState">The async-state to carry on tasks this context produces.</param>
        /// <remarks>Equivalent to <c>multiplexer.GetDatabase(db, asyncState).Context</c>, which remains available.</remarks>
        public static RespDatabaseContext GetDatabaseContext(this IConnectionMultiplexer multiplexer, int db = -1, object? asyncState = null)
        {
            if (multiplexer is null) throw new ArgumentNullException(nameof(multiplexer));
            return multiplexer.GetDatabase(db, asyncState).Context;
        }

        /// <summary>
        /// The client-side cache of this connection, or <see langword="null"/> if
        /// <see cref="ConfigurationOptions.ClientCache"/> did not ask for one.
        /// </summary>
        /// <param name="multiplexer">The connection.</param>
        /// <remarks>
        /// <para>
        /// Resolved through the default database's context - the same route as
        /// <see cref="GetDatabaseContext"/>, for the same reasons - so on a connection group it is the active
        /// member's cache. That is the right one to hold: an invalidation through it reaches every member, as a
        /// write from this process does, and its counters are the member currently answering reads.
        /// </para>
        /// <para>
        /// On a plain connection, the same instance every time, for the life of the connection. On a group it is
        /// the active member's cache <i>at the time of the call</i>: a view held across a failover still names
        /// the member that was active when it was obtained - its invalidations still reach every member, but its
        /// counters describe that member, not the one now answering reads. There is nothing to dispose.
        /// </para>
        /// </remarks>
        public static ClientCache? GetClientCache(this IConnectionMultiplexer multiplexer)
        {
            if (multiplexer is null) throw new ArgumentNullException(nameof(multiplexer));
            return multiplexer.GetDatabase().Context.Raw.Cache?.View;
        }

        /// <summary>
        /// Report a library that is layered over this one - its name and version - in the client metadata of every
        /// connection (<c>CLIENT SETINFO</c>, as shown by <c>CLIENT LIST</c>).
        /// </summary>
        /// <param name="multiplexer">The connection.</param>
        /// <param name="name">The library's name, for example <c>"NRedisStack"</c>.</param>
        /// <param name="version">The library's version.</param>
        /// <returns>
        /// Whether the library is reported: <see langword="false"/> when this multiplexer cannot report one (an
        /// implementation other than this library's own, such as a test double), or the name is empty. A repeat call
        /// for a name already reported returns <see langword="true"/> whatever its version, and the first version
        /// stays the one reported.
        /// </returns>
        /// <remarks>
        /// <para>
        /// Each library is added to this library's name and version, never in place of them: after
        /// <c>TryAddLibrary("ANOtherLib", "4.21")</c> the connection reports <c>lib-name SE.Redis/ANOtherLib</c> and
        /// <c>lib-ver 4.0.0/4.21</c>. Several libraries are listed in name order, with their versions in the same
        /// order; suffixes from <see cref="IConnectionMultiplexer.AddLibraryNameSuffix"/> follow the names
        /// (<c>SE.Redis/A/B-DC</c>). <c>/</c> separates them, so a <c>/</c> inside a name or version becomes <c>-</c>.
        /// </para>
        /// <para>
        /// Every connection is told, including those made later and those that reconnect, on a connection group every
        /// member. The first version given for a name is kept: a repeat call is a lookup and nothing else, so it is
        /// cheap enough to make on every use. Nothing is reported if
        /// <see cref="ConfigurationOptions.SetClientLibrary"/> is off; and as with suffixes, a RESP2 subscription
        /// connection keeps what it was told when it connected.
        /// </para>
        /// <para>
        /// An extension method rather than an interface member for the reason given on this type: implementing
        /// <see cref="IConnectionMultiplexer"/> outside this library must not break.
        /// </para>
        /// </remarks>
        public static bool TryAddLibrary(this IConnectionMultiplexer multiplexer, string name, string version)
        {
            if (multiplexer is null) throw new ArgumentNullException(nameof(multiplexer));
            return multiplexer is ILibraryRegistry registry && registry.AddLibrary(name, version);
        }

        /// <summary>
        /// The context for one server on this connection: the entry point to the server-scoped groups.
        /// </summary>
        /// <param name="multiplexer">The connection.</param>
        /// <param name="endpoint">The server to pin to.</param>
        /// <param name="asyncState">The async-state to carry on tasks this context produces.</param>
        /// <remarks>
        /// Equivalent to <c>multiplexer.GetServer(endpoint, asyncState).Context</c>, and inherits its rules:
        /// an endpoint this connection does not know is an error, and so is asking a proxy that has no
        /// server API.
        /// </remarks>
        public static RespServerContext GetServerContext(this IConnectionMultiplexer multiplexer, EndPoint endpoint, object? asyncState = null)
        {
            if (multiplexer is null) throw new ArgumentNullException(nameof(multiplexer));
            return multiplexer.GetServer(endpoint, asyncState).Context;
        }

        /// <inheritdoc cref="GetServerContext(IConnectionMultiplexer, EndPoint, object?)"/>
        /// <param name="multiplexer">The connection.</param>
        /// <param name="host">The server's host.</param>
        /// <param name="port">The server's port.</param>
        /// <param name="asyncState">The async-state to carry on tasks this context produces.</param>
        public static RespServerContext GetServerContext(this IConnectionMultiplexer multiplexer, string host, int port, object? asyncState = null)
        {
            if (multiplexer is null) throw new ArgumentNullException(nameof(multiplexer));
            return multiplexer.GetServer(host, port, asyncState).Context;
        }
    }
}
