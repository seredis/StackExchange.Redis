using System;
using System.Collections.Generic;

namespace RESPite.Benchmark;

/// <summary>A key or member template, with <c>__rand_int__</c> placeholders, as <c>redis-benchmark</c> takes them.</summary>
internal sealed class KeyTemplate
{
    public const string Placeholder = "__rand_int__";
    private const int Digits = 12;

    private readonly string[] _parts; // the literal text around each placeholder; placeholders = parts - 1

    public KeyTemplate(string text)
    {
        Text = text;
        _parts = text.Split([Placeholder], StringSplitOptions.None);
    }

    public string Text { get; }

    public bool HasPlaceholder => _parts.Length > 1;

    /// <summary>
    /// The template with a cluster hash tag after its name: <c>key:__rand_int__</c> becomes
    /// <c>key{tag}:__rand_int__</c> and <c>mylist</c> becomes <c>mylist{tag}</c>, as <c>redis-benchmark</c> does.
    /// </summary>
    public KeyTemplate WithTag(string? tag)
    {
        if (tag is null) return this;
        var colon = Text.IndexOf(':');
        return new KeyTemplate(colon < 0 ? Text + "{" + tag + "}" : Text.Insert(colon, "{" + tag + "}"));
    }

    /// <summary>Every placeholder replaced by <paramref name="value"/>, as 12 zero-padded digits.</summary>
    public string Format(long value)
    {
        if (!HasPlaceholder) return Text;
        int length = Text.Length - ((_parts.Length - 1) * (Placeholder.Length - Digits));
        return string.Create(length, (this, value), static (span, state) =>
        {
            var (template, value) = state;
            var parts = template._parts;
            int offset = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                parts[i].AsSpan().CopyTo(span.Slice(offset));
                offset += parts[i].Length;
                if (i == parts.Length - 1) break;
                long v = value;
                for (int d = Digits - 1; d >= 0; d--)
                {
                    span[offset + d] = (char)('0' + (v % 10));
                    v /= 10;
                }

                offset += Digits;
            }
        });
    }
}

/// <summary>Where a client's keys for one template come from: fixed, pooled, or formatted per command.</summary>
internal sealed class KeySource
{
    private static readonly Dictionary<(string, long), string[]> Pools = [];

    private readonly KeyTemplate _template;
    private readonly string? _fixed;
    private readonly string[]? _pool;
    private readonly long _range;

    private KeySource(KeyTemplate template, string? fixedValue, string[]? pool, long range)
    {
        _template = template;
        _fixed = fixedValue;
        _pool = pool;
        _range = range;
    }

    /// <summary>What the banner says about how keys are produced.</summary>
    public string Describe => _fixed is not null ? "fixed" : _pool is not null ? "pooled" : "formatted";

    public static KeySource Create(KeyTemplate template, Options options)
    {
        // without -r, redis-benchmark leaves the placeholder as it is: the key is fixed
        if (!template.HasPlaceholder || options.KeyspaceLength is not { } range) return new(template, template.Text, null, 0);
        if (range == 0) range = long.MaxValue; // -r 0: any number, as redis-benchmark treats it
        if (options.Keys == KeyMode.Pooled && range <= Options.MaxPooledKeys)
        {
            string[] pool;
            lock (Pools)
            {
                // shared by every client using the same template, and across tests
                if (!Pools.TryGetValue((template.Text, range), out pool!))
                {
                    pool = new string[range];
                    for (int i = 0; i < pool.Length; i++) pool[i] = template.Format(i);
                    Pools.Add((template.Text, range), pool);
                }
            }

            return new(template, null, pool, range);
        }

        return new(template, null, null, range);
    }

    public string Next(ref ulong rng)
    {
        if (_fixed is not null) return _fixed;
        var n = NextInt64(ref rng, _range);
        return _pool is not null ? _pool[n] : _template.Format(n);
    }

    /// <summary>xorshift64*: cheap, per client, so clients never contend on a shared generator.</summary>
    public static long NextInt64(ref ulong state, long maxExclusive)
    {
        var x = state;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        state = x;
        var r = x * 0x2545F4914F6CDD1DUL;
        return (long)((r >> 1) % (ulong)maxExclusive);
    }

    public static ulong SeedFor(ulong seed, int client)
    {
        // splitmix64 of seed + client, so neighbouring clients do not start on correlated sequences; never zero
        ulong z = seed + ((ulong)(client + 1) * 0x9E3779B97F4A7C15UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return z == 0 ? 1 : z;
    }
}
