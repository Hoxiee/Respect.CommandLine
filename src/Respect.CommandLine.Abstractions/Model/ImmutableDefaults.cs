using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Guards against the <see cref="ImmutableArray{T}"/> default-value trap.
/// </summary>
/// <remarks>
/// A default-constructed <see cref="ImmutableArray{T}"/> throws on enumeration rather than
/// behaving as an empty array. Descriptors are hand-written by plugin authors, so every
/// collection property normalizes through here instead of trusting the caller.
/// </remarks>
internal static class ImmutableDefaults
{
    internal static ImmutableArray<T> OrEmpty<T>(this ImmutableArray<T> value)
        => value.IsDefault ? ImmutableArray<T>.Empty : value;

    internal static ImmutableDictionary<string, string> OrEmpty(this ImmutableDictionary<string, string>? value)
        => value ?? ImmutableDictionary<string, string>.Empty;
}
