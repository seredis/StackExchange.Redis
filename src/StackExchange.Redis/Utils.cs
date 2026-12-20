using System;
using System.Reflection;

namespace StackExchange.Redis;

internal static class Utils
{
    private static string? _libVersion;
    internal static string GetLibVersion()
    {
        if (_libVersion == null)
        {
            _libVersion = GetAssemblyVersion(typeof(ConnectionMultiplexer).Assembly);
        }
        return _libVersion;
    }

    // the file version, else the assembly version; for this library and for those reported over it (ClientLibrary)
    internal static string GetAssemblyVersion(Assembly assembly)
        => ((AssemblyFileVersionAttribute?)Attribute.GetCustomAttribute(assembly, typeof(AssemblyFileVersionAttribute)))?.Version
            ?? assembly.GetName().Version?.ToString()
            ?? "";
}
