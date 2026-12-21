using System;
using RESPite.Messages;

namespace StackExchange.Redis;

/// <summary>A sorted-set member's rank and score, as <c>ZRANK ... WITHSCORE</c> reports them.</summary>
public readonly struct SortedSetRank : IEquatable<SortedSetRank>
{
    internal SortedSetRank(long rank, double score)
    {
        Rank = rank;
        Score = score;
    }

    /// <summary>The member's zero-based position, counted from the end the request named.</summary>
    public long Rank { get; }

    /// <summary>The member's score.</summary>
    public double Score { get; }

    /// <summary>The <c>[rank, score]</c> pair, or <see langword="false"/> for anything else.</summary>
    /// <param name="reader">Positioned on the reply.</param>
    /// <param name="parsed">The rank and score.</param>
    /// <remarks>RESP2 sends the score as a bulk string and RESP3 as a double; <c>TryReadDouble</c> reads both.</remarks>
    internal static bool TryParse(ref RespReader reader, out SortedSetRank parsed)
    {
        if (reader.IsAggregate && reader.AggregateLength() == 2
            && reader.TryMoveNext() && reader.IsScalar && reader.TryReadInt64(out var rank)
            && reader.TryMoveNext() && reader.IsScalar && reader.TryReadDouble(out var score))
        {
            parsed = new SortedSetRank(rank, score);
            return true;
        }

        parsed = default;
        return false;
    }

    /// <inheritdoc/>
    public override string ToString() => $"{Rank}: {Score}";

    /// <inheritdoc/>
    public override int GetHashCode() => Rank.GetHashCode() ^ Score.GetHashCode();

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is SortedSetRank other && Equals(other);

    /// <summary>Whether two entries have the same rank and score.</summary>
    /// <param name="other">The entry to compare to.</param>
    public bool Equals(SortedSetRank other) => Rank == other.Rank && Score.Equals(other.Score);

    /// <summary>Whether two entries have the same rank and score.</summary>
    /// <param name="x">The first entry.</param>
    /// <param name="y">The second entry.</param>
    public static bool operator ==(SortedSetRank x, SortedSetRank y) => x.Equals(y);

    /// <summary>Whether two entries differ in rank or score.</summary>
    /// <param name="x">The first entry.</param>
    /// <param name="y">The second entry.</param>
    public static bool operator !=(SortedSetRank x, SortedSetRank y) => !x.Equals(y);
}
