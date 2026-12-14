using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Respect.CommandLine;

/// <summary>
/// One element of the original argument array, together with the position it came from.
/// </summary>
/// <param name="Index">The zero-based index in the arguments the process was given.</param>
/// <param name="Text">The argument, verbatim.</param>
/// <remarks>
/// The index is carried everywhere rather than recomputed, because routing removes the leading
/// command names before parsing begins: by the time an option turns out to be wrong, its position
/// in the array the user typed is no longer derivable from where it sits in the list being parsed.
/// Diagnostics that point at the argument at fault depend on it.
/// </remarks>
public readonly record struct InputToken(int Index, string Text)
{
    /// <summary>
    /// Wraps an argument array, pairing every element with its index.
    /// </summary>
    /// <param name="arguments">The arguments, as handed to <c>Main</c>.</param>
    /// <returns>The tokens, in order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is <see langword="null"/>.</exception>
    /// <remarks>A <see langword="null"/> element is treated as an empty argument rather than rejected.</remarks>
    public static ImmutableArray<InputToken> From(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        if (arguments.Count == 0)
        {
            return [];
        }

        var tokens = new InputToken[arguments.Count];

        for (var index = 0; index < tokens.Length; index++)
        {
            tokens[index] = new InputToken(index, arguments[index] ?? string.Empty);
        }

        return ImmutableCollectionsMarshal.AsImmutableArray(tokens);
    }

    /// <inheritdoc/>
    public override string ToString() => Text;
}

/// <summary>
/// A value the parser extracted, remembering which argument it came out of.
/// </summary>
/// <param name="Text">The value, still unconverted.</param>
/// <param name="TokenIndex">The index of the argument it came from.</param>
/// <remarks>
/// Values stay strings until conversion, so that the parser has no opinion about types and the
/// same result can be bound by different converter sets. One argument can yield a value whose
/// text is not the argument itself — <c>--jobs=4</c> and <c>-j4</c> both yield <c>4</c> — which is
/// why the index is kept alongside rather than inferred later.
/// </remarks>
public readonly record struct ParsedValue(string Text, int TokenIndex)
{
    /// <inheritdoc/>
    public override string ToString() => Text;
}
