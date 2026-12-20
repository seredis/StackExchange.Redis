using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace StackExchange.Redis;

public partial class ConnectionMultiplexer : ILibraryRegistry
{
    private readonly HashSet<string> _libraryNameSuffixHash = new();
    private string _libraryNameSuffixCombined = "";

    // the libraries layered over this one, by name (see AddLibrary); the names and versions are combined once per
    // change, in name order, so that the name and the version always list them in the same order
    private readonly SortedDictionary<string, string> _libraries = new(StringComparer.Ordinal);
    private string _librariesNames = "", _librariesVersions = "";

    /// <summary>Report a library layered over this one, by name and version, on every connection.</summary>
    /// <param name="name">The library's name.</param>
    /// <param name="version">The library's version.</param>
    /// <returns>Whether the library is reported: <see langword="false"/> only if its name is empty once sanitised.</returns>
    /// <remarks>
    /// The first version given for a name is the one kept: adding a name again changes nothing, whatever its
    /// version, so a library can call this on every use for the cost of a lookup. See
    /// <see cref="RespConnectionExtensions.TryAddLibrary"/>.
    /// </remarks>
    bool ILibraryRegistry.AddLibrary(string name, string version)
    {
        name = SanitizeLibraryPart(name);
        if (name.Length == 0) return false;
        version = SanitizeLibraryPart(version);
        if (version.Length == 0) version = "0";

        lock (_libraries)
        {
            if (_libraries.ContainsKey(name)) return true; // already reported; a different version is not a change
            _libraries.Add(name, version);
            Volatile.Write(ref _librariesNames, "/" + string.Join("/", _libraries.Keys));
            Volatile.Write(ref _librariesVersions, "/" + string.Join("/", _libraries.Values));
        }

        AnnounceLibrary(versionChanged: true);
        return true;
    }

    // the provider's libraries, before any connection exists, so that the first handshake reports them
    private void AddProviderLibraries()
    {
        try
        {
            foreach (var library in RawConfig.Defaults.AdditionalLibraries)
            {
                ((ILibraryRegistry)this).AddLibrary(library.Key, library.Value);
            }
        }
        catch
        {
            // a diagnostic; see DefaultOptionsProvider.AdditionalLibraries
        }
    }

    // '/' separates the libraries in both the name and the version, so it cannot appear inside one
    private static string SanitizeLibraryPart(string? value)
        => ServerEndPoint.ClientInfoSanitize(value).Replace('/', '-');

    /// <inheritdoc cref="IConnectionMultiplexer.AddLibraryNameSuffix(string)" />
    public void AddLibraryNameSuffix(string suffix)
    {
        if (string.IsNullOrWhiteSpace(suffix)) return; // trivial

        // sanitize and re-check
        suffix = ServerEndPoint.ClientInfoSanitize(suffix ?? "").Trim();
        if (string.IsNullOrWhiteSpace(suffix)) return; // trivial

        lock (_libraryNameSuffixHash)
        {
            if (!_libraryNameSuffixHash.Add(suffix)) return; // already cited; nothing to do

            _libraryNameSuffixCombined = "-" + string.Join("-", _libraryNameSuffixHash.OrderBy(_ => _));
        }

        // if we get here, we *actually changed something*; we can retroactively fixup the connections
        AnnounceLibrary(versionChanged: false);
    }

    private void AnnounceLibrary(bool versionChanged)
    {
        var libName = GetFullLibraryName(); // note this also checks SetClientLibrary
        if (string.IsNullOrWhiteSpace(libName) || !CommandMap.IsAvailable(RedisCommand.CLIENT)) return; // disabled on no lib name

        // every connection there is; see RespConnectionManager.SetLibraryName
        ConnectionsIfCreated?.SetLibraryName(libName, versionChanged ? GetFullLibraryVersion() : null);
    }

    internal string GetFullLibraryName()
    {
        var config = RawConfig;
        if (!config.SetClientLibrary) return ""; // disabled

        var libName = config.LibraryName;
        if (string.IsNullOrWhiteSpace(libName))
        {
            // defer to provider if missing (note re null vs blank; if caller wants to disable
            // it, they should set SetClientLibrary to false, not set the name to empty string)
            libName = config.Defaults.LibraryName;
        }

        libName = ServerEndPoint.ClientInfoSanitize(libName);
        // if no primary name, return nothing, even if suffixes exist
        if (string.IsNullOrWhiteSpace(libName)) return "";

        // the library, then the libraries layered over it, then the suffixes: SE.Redis/A/B-DC
        return libName + Volatile.Read(ref _librariesNames) + Volatile.Read(ref _libraryNameSuffixCombined);
    }

    /// <summary>The version reported as <c>lib-ver</c>: this library's, then those of the libraries over it, in the same order as the name.</summary>
    /// <remarks>Nothing at all when <see cref="ConfigurationOptions.SetClientLibrary"/> is off, as for the name.</remarks>
    internal string GetFullLibraryVersion()
        => RawConfig.SetClientLibrary
            ? ServerEndPoint.ClientInfoSanitize(Utils.GetLibVersion()) + Volatile.Read(ref _librariesVersions)
            : "";
}

/// <summary>A multiplexer that can report the libraries layered over it; see <see cref="RespConnectionExtensions.TryAddLibrary"/>.</summary>
internal interface ILibraryRegistry
{
    bool AddLibrary(string name, string version);
}
