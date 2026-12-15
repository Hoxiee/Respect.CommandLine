using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Finds near misses for a name the user got wrong.
/// </summary>
/// <remarks>
/// Kept deliberately cheap and dependency-free: an edit distance over a handful of declared names
/// costs nothing next to process start-up, and the alternative — indexes, phonetic keys, fuzzy
/// libraries — buys nothing for inputs this short.
/// </remarks>
internal static class Suggestions
{
    /// <summary>
    /// The longest string worth comparing with edit distance.
    /// </summary>
    /// <remarks>
    /// Names a person is likely to mistype are short. Without a bound, a huge unknown token
    /// compared against a catalog of long names turns "did you mean" into quadratic work driven
    /// entirely by untrusted command-line input. Very long input simply gets no suggestion.
    /// </remarks>
    private const int MaxComparableLength = 256;

    /// <summary>
    /// Ranks the candidates that plausibly meant <paramref name="input"/>.
    /// </summary>
    /// <param name="input">What the user typed.</param>
    /// <param name="candidates">The names that exist.</param>
    /// <param name="max">How many to return.</param>
    /// <returns>The closest candidates, nearest first, or empty when nothing is close.</returns>
    internal static ImmutableArray<string> For(string input, IEnumerable<string> candidates, int max)
    {
        if (max <= 0 || string.IsNullOrEmpty(input) || input.Length > MaxComparableLength)
        {
            return [];
        }

        // A longer word tolerates more typos before the guess stops being a guess.
        var threshold = input.Length switch
        {
            <= 4 => 1,
            <= 8 => 2,
            _ => 3,
        };

        var ranked = new List<(string Name, bool Prefix, int Distance)>();

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrEmpty(candidate)
                || candidate.Length > MaxComparableLength
                || string.Equals(candidate, input, StringComparison.Ordinal))
            {
                continue;
            }

            var prefix = candidate.StartsWith(input, StringComparison.OrdinalIgnoreCase);

            if (!prefix && Math.Abs(candidate.Length - input.Length) > threshold)
            {
                continue;
            }

            var distance = Distance(input, candidate, threshold);

            // A prefix is kept whatever its distance: someone typing the first half of a long name
            // has told you what they meant, however many letters they left off.
            if (prefix || distance <= threshold)
            {
                ranked.Add((candidate, prefix, distance));
            }
        }

        if (ranked.Count == 0)
        {
            return [];
        }

        ranked.Sort(static (left, right) =>
        {
            if (left.Prefix != right.Prefix)
            {
                return left.Prefix ? -1 : 1;
            }

            return left.Distance != right.Distance
                ? left.Distance.CompareTo(right.Distance)
                : string.CompareOrdinal(left.Name, right.Name);
        });

        var result = ImmutableArray.CreateBuilder<string>(Math.Min(max, ranked.Count));

        for (var index = 0; index < ranked.Count && result.Count < max; index++)
        {
            result.Add(ranked[index].Name);
        }

        return result.ToImmutable();
    }

    /// <summary>
    /// Computes the Levenshtein distance, giving up once it is certain to exceed the ceiling.
    /// </summary>
    /// <param name="left">One string.</param>
    /// <param name="right">The other.</param>
    /// <param name="ceiling">The distance beyond which the exact value stops mattering.</param>
    /// <returns>The distance, or a value greater than <paramref name="ceiling"/>.</returns>
    private static int Distance(string left, string right, int ceiling)
    {
        Span<int> previous = right.Length <= 256
            ? stackalloc int[right.Length + 1]
            : new int[right.Length + 1];
        Span<int> current = right.Length <= 256
            ? stackalloc int[right.Length + 1]
            : new int[right.Length + 1];

        for (var column = 0; column <= right.Length; column++)
        {
            previous[column] = column;
        }

        for (var row = 1; row <= left.Length; row++)
        {
            current[0] = row;
            var best = current[0];

            for (var column = 1; column <= right.Length; column++)
            {
                var substitution = char.ToLowerInvariant(left[row - 1]) == char.ToLowerInvariant(right[column - 1])
                    ? previous[column - 1]
                    : previous[column - 1] + 1;

                current[column] = Math.Min(Math.Min(current[column - 1] + 1, previous[column] + 1), substitution);
                best = Math.Min(best, current[column]);
            }

            if (best > ceiling)
            {
                return best;
            }

            var swap = previous;
            previous = current;
            current = swap;
        }

        return previous[right.Length];
    }
}
