using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace StackExchange.Redis;

public partial class ConnectionMultiplexer : ILibraryRegistry
{
    private readonly HashSet<string> _libraryNameSuffixHash = new();
    private string _libraryNameSuffixCombined = "";

    // Both are meant to be called on every use, so a repeat is answered by a lock-free lookup, before any sanitising
    // (a regex) or locking: of the instance, for a library (already clean, and compared by reference), or of the
    // text the caller passed, for a suffix. Only a new value takes the lock, and the combined text is rebuilt there,
    // so that the name and the version can never disagree.
    private readonly ConcurrentDictionary<string, bool> _suffixesSeen = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ClientLibrary, bool> _librariesSeen = new();

    // the libraries layered over this one, by name (see AddLibrary); combined in name order on each change, so that
    // the name and the version list them in the same order
    private readonly Dictionary<string, string> _libraries = new(StringComparer.Ordinal);
    private string _librariesNames = "", _librariesVersions = "";

    /// <summary>Report a library layered over this one on every connection; see <see cref="RespConnectionExtensions.TryAddLibrary"/>.</summary>
    /// <remarks>The first version reported for a name is the one kept: another, later, changes nothing.</remarks>
    bool ILibraryRegistry.AddLibrary(ClientLibrary library)
    {
        if (library is null) return false;
        if (_librariesSeen.ContainsKey(library)) return true; // the fast path: this instance, already reported

        lock (_libraries)
        {
            _librariesSeen.TryAdd(library, true);

            // another instance with the same name, whatever its version: the first one reported wins
            if (_libraries.ContainsKey(library.Name)) return true;
            _libraries.Add(library.Name, library.Version);

            var names = _libraries.Keys.OrderBy(static n => n, StringComparer.Ordinal).ToArray();
            Volatile.Write(ref _librariesNames, "/" + string.Join("/", names));
            Volatile.Write(ref _librariesVersions, "/" + string.Join("/", names.Select(n => _libraries[n])));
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
                ((ILibraryRegistry)this).AddLibrary(library);
            }
        }
        catch
        {
            // a diagnostic; see DefaultOptionsProvider.AdditionalLibraries
        }
    }

    /// <inheritdoc cref="IConnectionMultiplexer.AddLibraryNameSuffix(string)" />
    public void AddLibraryNameSuffix(string suffix)
    {
        if (string.IsNullOrWhiteSpace(suffix)) return; // trivial
        if (_suffixesSeen.ContainsKey(suffix)) return; // the fast path: already cited

        // sanitize and re-check
        var raw = suffix;
        suffix = ServerEndPoint.ClientInfoSanitize(suffix ?? "").Trim();
        if (string.IsNullOrWhiteSpace(suffix))
        {
            _suffixesSeen.TryAdd(raw, true); // nothing left once sanitized: remember that, rather than sanitize it again
            return;
        }

        lock (_libraryNameSuffixHash)
        {
            _suffixesSeen.TryAdd(raw, true);
            if (!_libraryNameSuffixHash.Add(suffix)) return; // already cited; nothing to do

            // ordinal, as for the libraries: the current culture must not decide what the server is told
            _libraryNameSuffixCombined = "-" + string.Join("-", _libraryNameSuffixHash.OrderBy(static s => s, StringComparer.Ordinal));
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
    bool AddLibrary(ClientLibrary library);
}
