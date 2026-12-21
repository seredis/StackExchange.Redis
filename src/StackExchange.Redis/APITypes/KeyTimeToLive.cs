using System;

namespace StackExchange.Redis;

/// <summary>
/// How long a key has left, as <c>PTTL</c> reports it: whether the key exists, and if so whether it has a
/// deadline and how far off that is.
/// </summary>
/// <remarks>
/// <c>PTTL</c> answers <c>-2</c> for "no such key" and <c>-1</c> for "no deadline"; both are kept apart
/// here, so one command answers what used to need an <c>EXISTS</c> as well. The default value is a key
/// that does not exist.
/// </remarks>
public readonly struct KeyTimeToLive : IEquatable<KeyTimeToLive>
{
    private KeyTimeToLive(bool exists, TimeSpan? timeToLive)
    {
        Exists = exists;
        TimeToLive = timeToLive;
    }

    /// <summary>The reply for a key that does not exist.</summary>
    internal static KeyTimeToLive Missing => default;

    /// <summary>The reply for a key with no deadline.</summary>
    internal static KeyTimeToLive Persistent => new(true, null);

    /// <summary>Read a <c>PTTL</c> (milliseconds) or <c>TTL</c> (seconds) reply: <c>-2</c>, <c>-1</c>, or what is left.</summary>
    /// <param name="value">The reply.</param>
    /// <param name="ticksPerUnit">The unit of <paramref name="value"/>, in ticks.</param>
    internal static KeyTimeToLive FromReply(long value, long ticksPerUnit) => value switch
    {
        -2 => Missing,
        < 0 => Persistent, // -1; anything else negative is not a duration either
        _ => new(true, TimeSpan.FromTicks(value * ticksPerUnit)),
    };

    /// <summary>Whether the key exists.</summary>
    public bool Exists { get; }

    /// <summary>Whether the key exists and has a deadline.</summary>
    public bool HasExpiry => TimeToLive.HasValue;

    /// <summary>How long the key has left; <see langword="null"/> if it does not exist or has no deadline.</summary>
    public TimeSpan? TimeToLive { get; }

    /// <inheritdoc/>
    public override string ToString() => !Exists ? "(no key)" : TimeToLive is { } ttl ? ttl.ToString() : "(no expiry)";

    /// <inheritdoc/>
    public override int GetHashCode() => Exists.GetHashCode() ^ TimeToLive.GetHashCode();

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is KeyTimeToLive other && Equals(other);

    /// <summary>Whether two answers are the same.</summary>
    /// <param name="other">The answer to compare to.</param>
    public bool Equals(KeyTimeToLive other) => Exists == other.Exists && TimeToLive == other.TimeToLive;

    /// <summary>Whether two answers are the same.</summary>
    /// <param name="x">The first answer.</param>
    /// <param name="y">The second answer.</param>
    public static bool operator ==(KeyTimeToLive x, KeyTimeToLive y) => x.Equals(y);

    /// <summary>Whether two answers differ.</summary>
    /// <param name="x">The first answer.</param>
    /// <param name="y">The second answer.</param>
    public static bool operator !=(KeyTimeToLive x, KeyTimeToLive y) => !x.Equals(y);
}
