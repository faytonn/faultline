using System.Text;

namespace Faultline.World.Random;

/// <summary>
/// Deterministic pseudo-random generator: xoshiro256** seeded through SplitMix64.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="System.Random"/> is not used because the sequence it produces for a given seed is an
/// implementation detail of the runtime. Faultline promises that the same seed and generator version
/// produce identical worlds on every machine and every .NET version (ADR-0006), so the algorithm is
/// written out here and pinned by golden tests.
/// </para>
/// <para>
/// Only integer arithmetic is used. Floating-point functions such as <c>Math.Log</c> or <c>Math.Pow</c>
/// are not guaranteed to return bit-identical results on every platform, so nothing in world generation
/// may depend on them.
/// </para>
/// <para>
/// Each part of the world draws from its own stream (<see cref="Create"/>), derived from the seed and a
/// stream name. Adding a random choice to one part of the generator therefore does not shift the values
/// of every other part.
/// </para>
/// </remarks>
public sealed class Prng
{
    private ulong _s0;
    private ulong _s1;
    private ulong _s2;
    private ulong _s3;

    private Prng(ulong seed)
    {
        var sm = seed;
        _s0 = SplitMix64(ref sm);
        _s1 = SplitMix64(ref sm);
        _s2 = SplitMix64(ref sm);
        _s3 = SplitMix64(ref sm);
    }

    /// <summary>Creates a generator from a raw state. Used to check the algorithm against reference vectors.</summary>
    internal Prng(ulong s0, ulong s1, ulong s2, ulong s3) => (_s0, _s1, _s2, _s3) = (s0, s1, s2, s3);

    /// <summary>Creates the generator for one named stream of a seed.</summary>
    public static Prng Create(long seed, string stream) =>
        new(unchecked((ulong)seed) ^ Fnv1a64(stream));

    public ulong NextUInt64()
    {
        var result = RotateLeft(_s1 * 5, 7) * 9;
        var t = _s1 << 17;
        _s2 ^= _s0;
        _s3 ^= _s1;
        _s1 ^= _s2;
        _s0 ^= _s3;
        _s2 ^= t;
        _s3 = RotateLeft(_s3, 45);
        return result;
    }

    /// <summary>Uniform integer in [<paramref name="minInclusive"/>, <paramref name="maxExclusive"/>), without modulo bias.</summary>
    public long NextLong(long minInclusive, long maxExclusive)
    {
        if (maxExclusive <= minInclusive)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExclusive), "The range is empty.");
        }

        var range = unchecked((ulong)(maxExclusive - minInclusive));
        // Reject the lowest (2^64 mod range) values so that every residue is equally likely.
        var threshold = unchecked(0UL - range) % range;
        while (true)
        {
            var r = NextUInt64();
            if (r >= threshold)
            {
                return minInclusive + (long)(r % range);
            }
        }
    }

    public int NextInt(int minInclusive, int maxExclusive) => (int)NextLong(minInclusive, maxExclusive);

    /// <summary>True with probability <paramref name="numerator"/> / <paramref name="denominator"/>.</summary>
    public bool Chance(int numerator, int denominator) => NextInt(0, denominator) < numerator;

    public T Pick<T>(IReadOnlyList<T> items) => items[NextInt(0, items.Count)];

    /// <summary>Fisher–Yates shuffle in place.</summary>
    public void Shuffle<T>(IList<T> items)
    {
        for (var i = items.Count - 1; i > 0; i--)
        {
            var j = NextInt(0, i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    /// <summary><paramref name="count"/> distinct items in random order.</summary>
    public List<T> Sample<T>(IReadOnlyList<T> items, int count)
    {
        if (count > items.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(count), $"Cannot sample {count} of {items.Count} items.");
        }

        var copy = items.ToList();
        Shuffle(copy);
        return copy.GetRange(0, count);
    }

    /// <summary>Picks from <paramref name="items"/> with integer weights.</summary>
    public T Weighted<T>(IReadOnlyList<(T Item, int Weight)> items)
    {
        var total = items.Sum(i => i.Weight);
        var roll = NextInt(0, total);
        foreach (var (item, weight) in items)
        {
            if (roll < weight)
            {
                return item;
            }

            roll -= weight;
        }

        throw new InvalidOperationException("Unreachable: weights did not cover the roll.");
    }

    internal static ulong SplitMix64(ref ulong state)
    {
        var z = state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private static ulong RotateLeft(ulong x, int k) => (x << k) | (x >> (64 - k));

    /// <summary>FNV-1a over UTF-8. Stable across runtimes, unlike <see cref="string.GetHashCode()"/>.</summary>
    internal static ulong Fnv1a64(string text)
    {
        var hash = 0xCBF29CE484222325UL;
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            hash ^= b;
            hash *= 0x100000001B3UL;
        }

        return hash;
    }
}
