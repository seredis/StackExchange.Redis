using System;

namespace StackExchange.Redis;

/// <summary>
/// When a key expires, as <c>PEXPIRETIME</c> reports it: whether the key exists, and if so whether it has
/// a deadline and when that is.
/// </summary>
/// <remarks>
/// <c>PEXPIRETIME</c> answers <c>-2</c> for "no such key" and <c>-1</c> for "no deadline"; both are kept
/// apart here. The default value is a key that does not exist.
/// </remarks>
public readonly struct KeyExpireTime : IEquatable<KeyExpireTime>
{
    private KeyExpireTime(bool exists, DateTime? expireTime)
    {
        Exists = exists;
        ExpireTime = expireTime;
    }

    /// <summary>Read a <c>PEXPIRETIME</c> reply: <c>-2</c>, <c>-1</c>, or Unix time in milliseconds.</summary>
    /// <param name="milliseconds">The reply.</param>
    internal static KeyExpireTime FromReply(long milliseconds) => milliseconds switch
    {
        -2 => default,
        < 0 => new(true, null),
        _ => new(true, DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime),
    };

    /// <summary>Whether the key exists.</summary>
    public bool Exists { get; }

    /// <summary>Whether the key exists and has a deadline.</summary>
    public bool HasExpiry => ExpireTime.HasValue;

    /// <summary>When the key expires, in UTC; <see langword="null"/> if it does not exist or has no deadline.</summary>
    public DateTime? ExpireTime { get; }

    /// <inheritdoc/>
    public override string ToString() => !Exists ? "(no key)" : ExpireTime is { } when ? when.ToString("O") : "(no expiry)";

    /// <inheritdoc/>
    public override int GetHashCode() => Exists.GetHashCode() ^ ExpireTime.GetHashCode();

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is KeyExpireTime other && Equals(other);

    /// <summary>Whether two answers are the same.</summary>
    /// <param name="other">The answer to compare to.</param>
    public bool Equals(KeyExpireTime other) => Exists == other.Exists && ExpireTime == other.ExpireTime;

    /// <summary>Whether two answers are the same.</summary>
    /// <param name="x">The first answer.</param>
    /// <param name="y">The second answer.</param>
    public static bool operator ==(KeyExpireTime x, KeyExpireTime y) => x.Equals(y);

    /// <summary>Whether two answers differ.</summary>
    /// <param name="x">The first answer.</param>
    /// <param name="y">The second answer.</param>
    public static bool operator !=(KeyExpireTime x, KeyExpireTime y) => !x.Equals(y);
}
