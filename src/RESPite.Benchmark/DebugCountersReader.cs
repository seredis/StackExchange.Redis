using System;
using System.Collections.Generic;
using System.Reflection;

namespace RESPite.Benchmark;

/// <summary>
/// RESPite's DEBUG-only counters (reads, discards, buffers), read by reflection so the library needs no
/// <c>InternalsVisibleTo</c> for a tool. Constructing a <c>DebugCounters</c> takes a snapshot and resets the tallies.
/// </summary>
internal static class DebugCountersReader
{
    private static readonly Type? CountersType = Type.GetType("RESPite.Internal.DebugCounters, RESPite", throwOnError: false);

    /// <summary>Whether the RESPite loaded is a DEBUG build, whose counters are live.</summary>
    public static bool IsAvailable
    {
        get
        {
#if NEWCORE
            return CountersType?.Assembly.GetCustomAttribute<System.Diagnostics.DebuggableAttribute>()?.IsJITOptimizerDisabled == true;
#else
            return false;
#endif
        }
    }

    /// <summary>Take a snapshot, resetting the counters; empty when they are not available.</summary>
    public static List<KeyValuePair<string, object?>> Snapshot()
    {
        List<KeyValuePair<string, object?>> values = [];
        if (!IsAvailable || CountersType is null) return values;
        var snapshot = Activator.CreateInstance(CountersType, nonPublic: true);
        foreach (var property in CountersType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            values.Add(new(property.Name, property.GetValue(snapshot)));
        }

        return values;
    }
}
