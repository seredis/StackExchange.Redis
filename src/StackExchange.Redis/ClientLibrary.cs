using System;
using System.Reflection;

namespace StackExchange.Redis;

/// <summary>
/// A library layered over this one, as reported in each connection's client metadata (<c>lib-name</c> and
/// <c>lib-ver</c>); see <see cref="RespConnectionExtensions.TryAddLibrary"/>.
/// </summary>
/// <remarks>
/// <para>
/// Create one, once, and keep it - typically in a <see langword="static readonly"/> field: the name and version are
/// cleaned up here, when it is created, so that reporting it is only a lookup of this instance however often it
/// happens.
/// </para>
/// <code>
/// private static readonly ClientLibrary Library = new("Contoso", typeof(ContosoClient));
/// // ...
/// db.Multiplexer.TryAddLibrary(Library);
/// </code>
/// </remarks>
public sealed class ClientLibrary
{
    /// <summary>A library with the given name and version.</summary>
    /// <param name="name">The library's name, for example <c>"NRedisStack"</c>.</param>
    /// <param name="version">The library's version; <c>"0"</c> if there is none.</param>
    /// <exception cref="ArgumentException">The name is empty once cleaned up.</exception>
    public ClientLibrary(string name, string? version)
    {
        Name = Clean(name);
        if (Name.Length == 0) throw new ArgumentException("A library needs a name the server can show.", nameof(name));
        Version = Clean(version);
        if (Version.Length == 0) Version = "0";
    }

    /// <summary>A library with the given name, and the version of the assembly that defines <paramref name="type"/>.</summary>
    /// <param name="name">The library's name, for example <c>"NRedisStack"</c>.</param>
    /// <param name="type">Any type from the library's assembly.</param>
    /// <remarks>The version is found as for this library's own: the assembly's file version, else its version.</remarks>
    /// <exception cref="ArgumentException">The name is empty once cleaned up.</exception>
    public ClientLibrary(string name, Type type)
        : this(name, Utils.GetAssemblyVersion((type ?? throw new ArgumentNullException(nameof(type))).Assembly))
    {
    }

    /// <summary>The name as reported: non-printable characters and spaces become <c>-</c>, and so does <c>/</c>, which separates libraries.</summary>
    public string Name { get; }

    /// <summary>The version as reported, cleaned up as <see cref="Name"/> is.</summary>
    public string Version { get; }

    /// <inheritdoc/>
    public override string ToString() => Name + " " + Version;

    private static string Clean(string? value) => ServerEndPoint.ClientInfoSanitize(value).Replace('/', '-');
}
