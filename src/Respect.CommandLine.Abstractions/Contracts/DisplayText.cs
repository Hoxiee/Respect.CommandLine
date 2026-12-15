using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Respect.CommandLine;

/// <summary>
/// Options controlling <see cref="DisplayText.Wrap"/>.
/// </summary>
public sealed record WrapOptions
{
    private readonly ImmutableArray<char> _breakBoundaries = ['/', '\\', '.', '-', '_'];

    /// <summary>Gets the default options: prose whitespace folding, boundary-aware long-word breaks.</summary>
    public static WrapOptions Default { get; } = new();

    /// <summary>
    /// Gets a value indicating whether literal whitespace is preserved on fitting lines and only one
    /// space is consumed at a wrap point. When false, whitespace runs collapse to one space.
    /// </summary>
    public bool PreserveWhitespace { get; init; }

    /// <summary>Gets the characters preferred as break points inside an overlong word.</summary>
    public ImmutableArray<char> BreakBoundaries
    {
        get => _breakBoundaries;
        init => _breakBoundaries = value.IsDefaultOrEmpty ? [] : value;
    }

    /// <summary>Gets a value indicating whether a preferred boundary is used before a grapheme break.</summary>
    public bool PreferBoundaries { get; init; } = true;

    /// <summary>Gets a value indicating whether a word wider than the line may be split.</summary>
    public bool BreakLongWords { get; init; } = true;

    /// <inheritdoc/>
    public bool Equals(WrapOptions? other)
        => ReferenceEquals(this, other)
            || (other is not null
                && PreserveWhitespace == other.PreserveWhitespace
                && PreferBoundaries == other.PreferBoundaries
                && BreakLongWords == other.BreakLongWords
                && BreakBoundaries.AsSpan().SequenceEqual(other.BreakBoundaries.AsSpan()));

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(PreserveWhitespace);
        hash.Add(PreferBoundaries);
        hash.Add(BreakLongWords);

        foreach (var boundary in BreakBoundaries)
        {
            hash.Add(boundary);
        }

        return hash.ToHashCode();
    }
}

/// <summary>
/// Terminal-cell measurement and wrapping helpers that never split a grapheme cluster.
/// </summary>
/// <remarks>
/// Help rendering, completion output and hosts that render their own terminal prose all need to
/// answer the same question: how many terminal columns does this text occupy? UTF-16 length is
/// wrong for CJK, emoji, combining marks and ANSI styling, and answering it differently in each
/// renderer produces alignment that drifts between them. This type is the single BCL-only answer.
/// </remarks>
public static class DisplayText
{
    /// <summary>Gets the display width of plain text in terminal cells.</summary>
    /// <param name="text">The text to measure, or <see langword="null"/>.</param>
    /// <returns>The number of cells; zero for null or empty text.</returns>
    public static int Width(string? text)
        => string.IsNullOrEmpty(text) ? 0 : Width(text.AsSpan());

    /// <summary>Gets the display width of plain text in terminal cells.</summary>
    /// <param name="text">The text to measure.</param>
    /// <returns>The number of cells.</returns>
    public static int Width(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return 0;
        }

        var width = 0;

        foreach (var element in Elements(text.ToString()))
        {
            width += ElementWidth(element.Text);
        }

        return width;
    }

    /// <summary>Gets the display width of text, ignoring recognized ANSI escape sequences.</summary>
    /// <param name="text">The text to measure, or <see langword="null"/>.</param>
    /// <returns>The visible cell width.</returns>
    public static int TerminalWidth(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var plain = new StringBuilder(text.Length);

        for (var index = 0; index < text.Length;)
        {
            if (text[index] == '\u001b' && TrySkipEscape(text, index, out var next))
            {
                index = next;
                continue;
            }

            plain.Append(text[index]);
            index++;
        }

        return Width(plain.ToString());
    }

    /// <summary>
    /// Truncates plain text to at most <paramref name="maxWidth"/> cells without splitting a
    /// grapheme cluster, appending <paramref name="ellipsis"/> only when text was removed.
    /// </summary>
    /// <param name="text">The text to truncate, or <see langword="null"/>.</param>
    /// <param name="maxWidth">The maximum visible width in cells.</param>
    /// <param name="ellipsis">The suffix shown when truncation occurs.</param>
    /// <returns>The truncated text; empty when the budget cannot fit even the ellipsis.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="ellipsis"/> is <see langword="null"/>.</exception>
    public static string Truncate(string? text, int maxWidth, string ellipsis = "…")
    {
        ArgumentNullException.ThrowIfNull(ellipsis);

        if (string.IsNullOrEmpty(text) || maxWidth <= 0)
        {
            return string.Empty;
        }

        if (Width(text) <= maxWidth)
        {
            return text;
        }

        var ellipsisWidth = Width(ellipsis);

        if (ellipsisWidth > maxWidth)
        {
            return string.Empty;
        }

        var budget = maxWidth - ellipsisWidth;
        var used = 0;
        var builder = new StringBuilder();

        foreach (var element in Elements(text))
        {
            var width = ElementWidth(element.Text);

            if (used + width > budget)
            {
                break;
            }

            builder.Append(element.Text);
            used += width;
        }

        builder.Append(ellipsis);
        return builder.ToString();
    }

    /// <summary>
    /// Wraps plain text into lines no wider than <paramref name="maxWidth"/> cells unless a single
    /// grapheme cluster is itself wider than the budget.
    /// </summary>
    /// <param name="text">The text to wrap.</param>
    /// <param name="maxWidth">The maximum width in cells; values below one are clamped to one.</param>
    /// <param name="options">Wrapping options, or <see langword="null"/> for defaults.</param>
    /// <returns>The wrapped lines.</returns>
    public static IReadOnlyList<string> Wrap(string? text, int maxWidth, WrapOptions? options = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        options ??= WrapOptions.Default;
        maxWidth = Math.Max(1, maxWidth);
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var paragraphs = normalized.Split('\n');
        var lines = new List<string>(paragraphs.Length);

        foreach (var paragraph in paragraphs)
        {
            if (options.PreserveWhitespace)
            {
                WrapPreserving(paragraph, maxWidth, options, lines);
            }
            else
            {
                WrapProse(paragraph, maxWidth, options, lines);
            }
        }

        return lines;
    }

    private static void WrapPreserving(
        string paragraph, int maxWidth, WrapOptions options, List<string> lines)
    {
        if (Width(paragraph) <= maxWidth)
        {
            lines.Add(paragraph);
            return;
        }

        var clusters = Clusters(paragraph);

        if (clusters.Count == 0)
        {
            lines.Add(string.Empty);
            return;
        }

        var lineStart = 0;

        while (lineStart < clusters.Count)
        {
            var width = 0;
            var lastSpace = -1;
            var lastBoundary = -1;
            var index = lineStart;

            while (index < clusters.Count)
            {
                var cluster = clusters[index];

                if (index == lineStart && cluster.Width > maxWidth)
                {
                    width = cluster.Width;
                    index++;
                    break;
                }

                if (index > lineStart && width + cluster.Width > maxWidth)
                {
                    break;
                }

                width += cluster.Width;

                if (cluster.Text == " " && index > lineStart)
                {
                    lastSpace = index;
                }

                if (IsBoundary(cluster.Text, options.BreakBoundaries))
                {
                    lastBoundary = index;
                }

                index++;
            }

            if (index >= clusters.Count)
            {
                lines.Add(Slice(paragraph, clusters, lineStart, clusters.Count));
                break;
            }

            int lineEndExclusive;
            int nextLineStart;

            if (lastSpace > lineStart)
            {
                lineEndExclusive = lastSpace;
                nextLineStart = lastSpace + 1;
            }
            else if (options.PreferBoundaries && lastBoundary >= lineStart && lastBoundary < index)
            {
                lineEndExclusive = lastBoundary + 1;
                nextLineStart = lastBoundary + 1;
            }
            else
            {
                lineEndExclusive = index;
                nextLineStart = index;
            }

            if (lineEndExclusive <= lineStart)
            {
                // A pathological option set could ask for an empty line; always make progress.
                lineEndExclusive = lineStart + 1;
                nextLineStart = lineEndExclusive;
            }

            lines.Add(Slice(paragraph, clusters, lineStart, lineEndExclusive));
            lineStart = nextLineStart;
        }
    }

    private static void WrapProse(
        string paragraph, int maxWidth, WrapOptions options, List<string> lines)
    {
        var words = SplitWords(paragraph);

        if (words.Count == 0)
        {
            lines.Add(string.Empty);
            return;
        }

        var current = new StringBuilder();
        var currentWidth = 0;

        foreach (var word in words)
        {
            var wordWidth = Width(word);

            if (wordWidth <= maxWidth || !options.BreakLongWords)
            {
                if (currentWidth == 0)
                {
                    current.Append(word);
                    currentWidth = wordWidth;
                }
                else if (currentWidth + 1 + wordWidth <= maxWidth)
                {
                    current.Append(' ').Append(word);
                    currentWidth += 1 + wordWidth;
                }
                else
                {
                    lines.Add(current.ToString());
                    current.Clear().Append(word);
                    currentWidth = wordWidth;
                }

                continue;
            }

            if (currentWidth > 0)
            {
                lines.Add(current.ToString());
                current.Clear();
                currentWidth = 0;
            }

            BreakWord(word, maxWidth, options, lines, ref current, ref currentWidth);
        }

        if (currentWidth > 0 || current.Length > 0)
        {
            lines.Add(current.ToString());
        }
    }

    private static void BreakWord(
        string word,
        int maxWidth,
        WrapOptions options,
        List<string> lines,
        ref StringBuilder current,
        ref int currentWidth)
    {
        var clusters = Clusters(word);
        var lineStart = 0;

        while (lineStart < clusters.Count)
        {
            var width = 0;
            var lastBoundary = -1;
            var index = lineStart;

            while (index < clusters.Count)
            {
                var cluster = clusters[index];

                if (index == lineStart && cluster.Width > maxWidth)
                {
                    width = cluster.Width;
                    index++;
                    break;
                }

                if (index > lineStart && width + cluster.Width > maxWidth)
                {
                    break;
                }

                width += cluster.Width;

                if (IsBoundary(cluster.Text, options.BreakBoundaries))
                {
                    lastBoundary = index;
                }

                index++;
            }

            if (index >= clusters.Count)
            {
                var remainder = Slice(word, clusters, lineStart, clusters.Count);
                current.Clear().Append(remainder);
                currentWidth = Width(remainder);
                return;
            }

            var lineEndExclusive = index;

            if (options.PreferBoundaries && lastBoundary >= lineStart && lastBoundary < index)
            {
                lineEndExclusive = lastBoundary + 1;
            }

            if (lineEndExclusive <= lineStart)
            {
                lineEndExclusive = lineStart + 1;
            }

            lines.Add(Slice(word, clusters, lineStart, lineEndExclusive));
            lineStart = lineEndExclusive;
        }
    }

    private static List<string> SplitWords(string paragraph)
    {
        var words = new List<string>();
        var start = -1;

        for (var index = 0; index < paragraph.Length; index++)
        {
            if (char.IsWhiteSpace(paragraph[index]))
            {
                if (start >= 0)
                {
                    words.Add(paragraph[start..index]);
                    start = -1;
                }
            }
            else if (start < 0)
            {
                start = index;
            }
        }

        if (start >= 0)
        {
            words.Add(paragraph[start..]);
        }

        return words;
    }

    private static string Slice(string text, List<Cluster> clusters, int start, int endExclusive)
    {
        if (start >= endExclusive)
        {
            return string.Empty;
        }

        var first = clusters[start].Start;
        var last = clusters[endExclusive - 1];
        return text.Substring(first, last.Start + last.Text.Length - first);
    }

    private static List<Cluster> Clusters(string text)
    {
        var clusters = new List<Cluster>();

        foreach (var element in Elements(text))
        {
            clusters.Add(new Cluster(element.Start, element.Text, ElementWidth(element.Text)));
        }

        return clusters;
    }

    private static bool IsBoundary(string cluster, ImmutableArray<char> boundaries)
    {
        if (boundaries.IsDefaultOrEmpty || cluster.Length == 0)
        {
            return false;
        }

        foreach (var boundary in boundaries)
        {
            if (cluster[cluster.Length - 1] == boundary)
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<TextElement> Elements(string text)
    {
        var enumerator = StringInfo.GetTextElementEnumerator(text);

        while (enumerator.MoveNext())
        {
            var element = enumerator.GetTextElement();
            yield return new TextElement(enumerator.ElementIndex, element);
        }
    }

    private static int ElementWidth(string element)
    {
        if (element.Length == 0)
        {
            return 0;
        }

        var first = CodePointAt(element, 0);

        if (first < 0)
        {
            return 0;
        }

        // A ZWJ sequence or a regional-indicator pair is one emoji cluster; counting every member
        // would claim a family emoji is six cells wide.
        if (element.Contains('\u200D', StringComparison.Ordinal) || IsRegionalIndicator(first))
        {
            return 2;
        }

        var hasEmojiPresentation = false;
        var baseWidth = 0;

        for (var index = 0; index < element.Length;)
        {
            var codePoint = CodePointAt(element, index);
            var length = codePoint > 0xFFFF ? 2 : 1;

            if (codePoint == 0xFE0F)
            {
                hasEmojiPresentation = true;
            }
            else if (baseWidth == 0)
            {
                baseWidth = CellWidth(codePoint);
            }

            index += length;
        }

        if (hasEmojiPresentation && baseWidth == 1)
        {
            return 2;
        }

        return baseWidth;
    }

    private static int CellWidth(int codePoint)
    {
        if (codePoint <= 0)
        {
            return 0;
        }

        if (codePoint < 32 || codePoint is >= 0x7F and <= 0x9F)
        {
            return 0;
        }

        var category = Rune.GetUnicodeCategory(new Rune(codePoint));

        if (category is UnicodeCategory.Control
            or UnicodeCategory.Format
            or UnicodeCategory.NonSpacingMark
            or UnicodeCategory.EnclosingMark
            or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.Surrogate)
        {
            return 0;
        }

        if (codePoint is 0x200B or 0xFEFF
            or >= 0xFE00 and <= 0xFE0F
            or >= 0xE0100 and <= 0xE01EF
            or >= 0xE0000 and <= 0xE007F)
        {
            return 0;
        }

        if (IsWide(codePoint))
        {
            return 2;
        }

        return 1;
    }

    private static bool IsWide(int codePoint)
        => codePoint is >= 0x1100 and <= 0x115F
            or 0x2329
            or 0x232A
            or >= 0x2E80 and <= 0x303E
            or >= 0x3040 and <= 0xA4CF
            or >= 0xAC00 and <= 0xD7A3
            or >= 0xF900 and <= 0xFAFF
            or >= 0xFE10 and <= 0xFE19
            or >= 0xFE30 and <= 0xFE6F
            or >= 0xFF00 and <= 0xFF60
            or >= 0xFFE0 and <= 0xFFE6
            or >= 0x1F000 and <= 0x1FAFF
            or >= 0x20000 and <= 0x3FFFD;

    private static bool IsRegionalIndicator(int codePoint)
        => codePoint is >= 0x1F1E6 and <= 0x1F1FF;

    private static int CodePointAt(string text, int index)
    {
        if (index < 0 || index >= text.Length)
        {
            return -1;
        }

        return char.IsHighSurrogate(text[index])
            && index + 1 < text.Length
            && char.IsLowSurrogate(text[index + 1])
            ? char.ConvertToUtf32(text[index], text[index + 1])
            : text[index];
    }

    private static bool TrySkipEscape(string text, int escapeIndex, out int next)
    {
        next = escapeIndex + 1;

        if (next >= text.Length)
        {
            return true;
        }

        var kind = text[next++];

        if (kind == '[')
        {
            while (next < text.Length)
            {
                var character = text[next++];

                if (character is >= '@' and <= '~')
                {
                    return true;
                }
            }

            return true;
        }

        if (kind is ']' or 'P' or '^' or '_' or 'X')
        {
            while (next < text.Length)
            {
                var character = text[next++];

                if (character == '\a' || character == '\u001b')
                {
                    if (character == '\u001b' && next < text.Length && text[next] == '\\')
                    {
                        next++;
                    }

                    return true;
                }
            }

            return true;
        }

        // A two-character escape; consume the introduced character as well.
        if (next < text.Length)
        {
            next++;
        }

        return true;
    }

    private readonly record struct TextElement(int Start, string Text);

    private readonly record struct Cluster(int Start, string Text, int Width);
}
