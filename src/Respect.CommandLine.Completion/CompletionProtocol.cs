using System.Collections.Immutable;
using System.Globalization;

namespace Respect.CommandLine;

/// <summary>
/// The line format a shell reads a completion in.
/// </summary>
/// <remarks>
/// <para>
/// One candidate per line as <c>value</c>, a tab, and a description; then a trailer line beginning
/// with a colon that carries the directives, and after another tab the filename glob when there is
/// one:
/// </para>
/// <code>
/// add     Add an account
/// remove  Remove an account
/// :8
/// </code>
/// <para>
/// The format is deliberately dull. Every shell here can cut a field on a tab and read the last
/// line, and none of them can parse JSON without help; a protocol that needed a parser would move
/// work into four scripts written in four languages, which is exactly where bugs are hardest to
/// find. The trailer is last rather than first so that a writer can stream candidates before it
/// knows the directives.
/// </para>
/// </remarks>
public static class CompletionProtocol
{
    /// <summary>Writes a result in the wire format.</summary>
    /// <param name="writer">The writer to emit to.</param>
    /// <param name="result">The result to write.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="writer"/> or <paramref name="result"/> is <see langword="null"/>.
    /// </exception>
    public static void Write(TextWriter writer, CompletionResult result)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(result);

        foreach (var item in result.Items)
        {
            var value = Flatten(item.Value) ?? string.Empty;

            if (value.Length == 0)
            {
                // A candidate that inserts nothing would show up as a blank row the user can
                // select to no effect.
                continue;
            }

            writer.Write(value);

            if (Flatten(item.Summary) is { Length: > 0 } summary)
            {
                writer.Write('\t');
                writer.Write(summary);
            }

            writer.Write('\n');
        }

        writer.Write(':');
        writer.Write(((int)result.Directives).ToString(CultureInfo.InvariantCulture));

        if (result.FilePattern is { Length: > 0 } || result.InsertionPrefix is { Length: > 0 })
        {
            writer.Write('\t');

            if (result.FilePattern is { Length: > 0 } filePattern)
            {
                if (IsSafeFilePattern(filePattern))
                {
                    writer.Write(Flatten(filePattern));
                }
            }

            if (result.InsertionPrefix is { Length: > 0 } insertionPrefix)
            {
                writer.Write('\t');
                writer.Write(Flatten(insertionPrefix));
            }
        }

        writer.Write('\n');
    }

    /// <summary>Renders a result as a string in the wire format.</summary>
    /// <param name="result">The result to write.</param>
    /// <returns>The rendered text, ending in a newline.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="result"/> is <see langword="null"/>.</exception>
    public static string Write(CompletionResult result)
    {
        var writer = new StringWriter(CultureInfo.InvariantCulture);

        Write(writer, result);

        return writer.ToString();
    }

    /// <summary>
    /// Reads back what <see cref="Write(TextWriter, CompletionResult)"/> produced.
    /// </summary>
    /// <param name="text">The rendered text.</param>
    /// <returns>
    /// The result. A trailer that is missing or unreadable yields
    /// <see cref="CompletionDirectives.Error"/>, since a truncated answer is not a valid one.
    /// </returns>
    /// <remarks>
    /// The shells do not use this — they read the format directly, which is the point of it. It
    /// exists so that a .NET client, and the tests, can round-trip without a second implementation
    /// of the format to disagree with.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is <see langword="null"/>.</exception>
    public static CompletionResult Read(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var lines = text.Split('\n');
        var items = ImmutableArray.CreateBuilder<CompletionItem>();
        var directives = CompletionDirectives.Error;
        string? pattern = null;
        string? insertionPrefix = null;

        // The trailer is the last non-empty line, not every line beginning with a colon: a
        // candidate value may legitimately start with one, and treating it as a trailer would
        // make the documented round-trip lossy.
        var lastContent = -1;

        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].TrimEnd('\r').Length > 0)
            {
                lastContent = i;
            }
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');

            if (line.Length == 0)
            {
                continue;
            }

            if (i == lastContent && line[0] == ':')
            {
                var trailer = line[1..].Split('\t');

                if (int.TryParse(trailer[0], NumberStyles.None, CultureInfo.InvariantCulture, out var bits))
                {
                    directives = (CompletionDirectives)bits;
                    pattern = trailer.Length > 1 && trailer[1].Length > 0 ? trailer[1] : null;
                    insertionPrefix = trailer.Length > 2 && trailer[2].Length > 0 ? trailer[2] : null;
                }

                continue;
            }

            var tab = line.IndexOf('\t');

            items.Add(tab < 0
                ? CompletionItem.For(line)
                : CompletionItem.For(line[..tab], line[(tab + 1)..]));
        }

        return new CompletionResult
        {
            Items = items.ToImmutable(),
            Directives = directives,
            FilePattern = pattern,
            InsertionPrefix = insertionPrefix ?? string.Empty,
        };
    }

    /// <summary>
    /// Folds tabs and newlines to spaces, because they are the format's own punctuation.
    /// </summary>
    /// <remarks>
    /// Folding rather than rejecting: a summary is prose written by whoever declared the command,
    /// and prose occasionally contains a newline. Refusing to complete because of it would punish
    /// the user for the author's formatting.
    /// </remarks>
    private static bool IsSafeFilePattern(string pattern)
    {
        foreach (var character in pattern)
        {
            if (char.IsControl(character) || character is '(' or ')')
            {
                return false;
            }
        }

        return true;
    }

    private static string? Flatten(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var needsFlattening = false;

        foreach (var character in text)
        {
            if (char.IsControl(character) || character is '\u2028' or '\u2029')
            {
                needsFlattening = true;
                break;
            }
        }

        if (!needsFlattening)
        {
            return text;
        }

        return string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var character = source[i];
                span[i] = char.IsControl(character) || character is '\u2028' or '\u2029'
                    ? ' '
                    : character;
            }
        });
    }
}
