using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Element-wise comparison helpers for the collections the model holds.
/// </summary>
/// <remarks>
/// <para>
/// A record's generated <c>Equals</c> compares each member with
/// <see cref="EqualityComparer{T}.Default"/>, and for <see cref="ImmutableArray{T}"/> that is
/// reference equality of the underlying array — for <see cref="ImmutableDictionary{TKey,TValue}"/>
/// it is reference equality of the instance. Two descriptors built from identical data would
/// therefore compare unequal.
/// </para>
/// <para>
/// That is not acceptable for a model whose defining property is being data. Serializing a
/// descriptor and reading it back has to produce something equal to what went in, or the claim
/// that a command can travel between processes is not testable. So every record holding a
/// collection overrides <c>Equals</c> and <c>GetHashCode</c> using these helpers.
/// </para>
/// </remarks>
internal static class StructuralEquality
{
    internal static bool SequenceEqual<T>(ImmutableArray<T> left, ImmutableArray<T> right)
    {
        left = left.OrEmpty();
        right = right.OrEmpty();

        if (left.Length != right.Length)
        {
            return false;
        }

        var comparer = EqualityComparer<T>.Default;
        for (var i = 0; i < left.Length; i++)
        {
            if (!comparer.Equals(left[i], right[i]))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool DictionaryEqual(
        ImmutableDictionary<string, string>? left,
        ImmutableDictionary<string, string>? right)
    {
        left = left.OrEmpty();
        right = right.OrEmpty();

        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || !string.Equals(value, other, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    internal static int Combine<T>(ImmutableArray<T> values)
    {
        values = values.OrEmpty();

        var hash = new HashCode();
        hash.Add(values.Length);

        foreach (var value in values)
        {
            hash.Add(value);
        }

        return hash.ToHashCode();
    }

    internal static int Combine(ImmutableDictionary<string, string>? values)
    {
        values = values.OrEmpty();

        // Order-independent, because a dictionary's enumeration order is not part of its value.
        var hash = values.Count;
        foreach (var (key, value) in values)
        {
            hash ^= HashCode.Combine(key, value);
        }

        return hash;
    }
}
