using System.Globalization;

namespace Respect.CommandLine;

/// <summary>
/// The layout parameters a text help renderer wraps to.
/// </summary>
/// <remarks>
/// Width is the caller's, never probed from a terminal: the application reads <c>COLUMNS</c> and
/// passes the value in, so the renderer stays a pure function of the model and its layout.
/// </remarks>
public sealed record HelpLayout
{
    private int _width = 80;

    /// <summary>
    /// Gets the width, in columns, that text is wrapped to.
    /// </summary>
    /// <remarks>
    /// Clamped to <c>[20, 80]</c> in the accessor: narrower is unreadable, and wider than a
    /// line a terminal can show buys nothing.
    /// </remarks>
    public int Width
    {
        get => _width;
        init => _width = Math.Clamp(value, 20, 80);
    }

    /// <summary>Gets the default layout: width 80.</summary>
    public static HelpLayout Default { get; } = new();

    /// <summary>
    /// Builds a layout from a <c>COLUMNS</c> value.
    /// </summary>
    /// <param name="columns">
    /// The value the application read from its environment, or <see langword="null"/> when unset.
    /// </param>
    /// <returns>
    /// A layout at the parsed width (clamped to <c>[20, 80]</c>), or <see cref="Default"/> when
    /// the value is absent or not an integer.
    /// </returns>
    public static HelpLayout ForColumns(string? columns)
        => int.TryParse(columns, NumberStyles.Integer, CultureInfo.InvariantCulture, out var width)
            ? new HelpLayout { Width = width }
            : Default;
}

/// <summary>
/// Renders a <see cref="HelpModel"/> as the text a person reads.
/// </summary>
/// <remarks>
/// <para>
/// The layout rules this implements are written down in <c>docs/help-output.md</c>; this class
/// is a mechanical projection of that document, not a second opinion about it.
/// </para>
/// <para>
/// The renderer emits no ANSI at all, and never leaves trailing whitespace on a line and never
/// omits the single trailing newline — those are invariants, because they are what make a
/// snapshot diff mean something.
/// </para>
/// </remarks>
public static class TextHelpRenderer
{
    private const int BodyIndent = 2;

    // A synopsis continuation hangs a further 4 columns, so it starts at column 6 and cannot be
    // mistaken for another invocation form.
    private const int SynopsisIndent = BodyIndent + 4;

    // The gap between the widest tag and the description column.
    private const int DescriptionPadding = 4;

    // The width of "-o, ", which a long form without a short one is padded by so long forms stay
    // in one column under short ones.
    private const int ShortFormPadding = 4;

    // The description column stops growing past this, so one over-long tag cannot push the column
    // out for everyone.
    private const int MaxDescriptionColumn = 30;

    /// <summary>
    /// Renders a help model to text.
    /// </summary>
    /// <param name="model">The help to render.</param>
    /// <param name="layout">The layout to wrap to, or <see langword="null"/> for <see cref="HelpLayout.Default"/>.</param>
    /// <returns>
    /// The rendered text: one section per paragraph block, a blank line between sections, no
    /// leading or trailing blank line, and exactly one trailing <c>\n</c>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="model"/> is <see langword="null"/>.</exception>
    public static string Render(HelpModel model, HelpLayout? layout = null)
    {
        ArgumentNullException.ThrowIfNull(model);

        var width = (layout ?? HelpLayout.Default).Width;
        var lines = new List<string>();

        foreach (var section in model.Sections)
        {
            var block = RenderSection(section, width);

            if (block.Count == 0)
            {
                continue;
            }

            if (lines.Count > 0)
            {
                lines.Add(string.Empty);
            }

            lines.AddRange(block);
        }

        return string.Join('\n', lines) + "\n";
    }

    private static List<string> RenderSection(HelpSection section, int width) => section.Kind switch
    {
        HelpSectionKind.Prose => ProseSection(section, width),
        HelpSectionKind.Synopsis => SynopsisSection(section, width),
        HelpSectionKind.Definitions => DefinitionsSection(section, width),
        _ => [],
    };

    private static List<string> ProseSection(HelpSection section, int width)
    {
        var lines = new List<string> { section.Heading };

        for (var index = 0; index < section.Paragraphs.Length; index++)
        {
            if (index > 0)
            {
                lines.Add(string.Empty);
            }

            foreach (var row in Wrap(section.Paragraphs[index], width, BodyIndent, BodyIndent))
            {
                lines.Add(row);
            }
        }

        return lines;
    }

    private static List<string> SynopsisSection(HelpSection section, int width)
    {
        var lines = new List<string> { section.Heading };

        foreach (var paragraph in section.Paragraphs)
        {
            foreach (var row in Wrap(paragraph, width, BodyIndent, SynopsisIndent))
            {
                lines.Add(row);
            }
        }

        return lines;
    }

    private static List<string> DefinitionsSection(HelpSection section, int width)
    {
        var lines = new List<string> { section.Heading };

        if (section.Entries.IsEmpty)
        {
            return lines;
        }

        // When any entry in the section has a short form, the ones without one are padded so long
        // forms line up under short ones; the padding is part of the tag for alignment.
        var anyShort = section.Entries.Any(entry => entry.ShortForm is not null);

        var widest = 0;

        foreach (var entry in section.Entries)
        {
            widest = Math.Max(widest, Tag(entry, anyShort).Length);
        }

        var descriptionColumn = Math.Min(MaxDescriptionColumn, BodyIndent + widest + DescriptionPadding);

        for (var index = 0; index < section.Entries.Length; index++)
        {
            var entry = section.Entries[index];
            var tag = Tag(entry, anyShort);
            var description = Description(entry);

            if (description.Length == 0)
            {
                // The tag is alone on its line, and it is not padded: no trailing whitespace.
                lines.Add(new string(' ', BodyIndent) + tag);
                continue;
            }

            // Measured as though it began at the description column, because that is where it
            // begins whichever branch below runs.
            var rows = Wrap(description, width, descriptionColumn, descriptionColumn);

            var fits = BodyIndent + tag.Length + 1 <= descriptionColumn;

            if (fits)
            {
                // rows[0] carries the description-column indent and the tag's padding reaches that
                // same column, so the description's first line follows the tag without a second
                // indent; continuation lines join at the description column.
                var pad = new string(' ', descriptionColumn - BodyIndent - tag.Length);
                lines.Add(new string(' ', BodyIndent) + tag + pad + rows[0][descriptionColumn..]);

                for (var row = 1; row < rows.Count; row++)
                {
                    lines.Add(rows[row]);
                }
            }
            else
            {
                // The tag is wider than the description column, so it takes its own line and the
                // description starts at the column on the next line.
                lines.Add(new string(' ', BodyIndent) + tag);

                foreach (var row in rows)
                {
                    lines.Add(row);
                }
            }
        }

        return lines;
    }

    private static string Tag(HelpEntry entry, bool anyShort)
    {
        if (entry.ShortForm is not null)
        {
            return entry.ShortForm + ", " + entry.Term;
        }

        return anyShort ? new string(' ', ShortFormPadding) + entry.Term : entry.Term;
    }

    private static string Description(HelpEntry entry)
    {
        var parts = new List<string>(1 + entry.Annotations.Length);

        if (entry.Summary is { Length: > 0 } summary)
        {
            parts.Add(summary);
        }

        foreach (var annotation in entry.Annotations)
        {
            parts.Add("[" + annotation + "]");
        }

        return string.Join(' ', parts);
    }

    /// <summary>
    /// Greedily folds words into lines of at most <paramref name="width"/> columns, breaking at
    /// spaces only. A single word wider than the line is emitted whole and overflows.
    /// </summary>
    /// <param name="text">The text to fold; runs of whitespace collapse to one space.</param>
    /// <param name="width">The width to fold to, including each line's indent.</param>
    /// <param name="firstIndent">The indent of the first line.</param>
    /// <param name="restIndent">The indent of continuation lines.</param>
    /// <returns>The folded lines, indents included and none trailing whitespace.</returns>
    private static List<string> Wrap(string text, int width, int firstIndent, int restIndent)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        if (words.Length == 0)
        {
            return [];
        }

        var lines = new List<string>(words.Length / 2 + 1);
        var row = new List<string>(8);
        var content = 0;
        var indent = firstIndent;

        foreach (var word in words)
        {
            var gap = row.Count == 0 ? 0 : 1;

            if (row.Count == 0 || content + gap + word.Length <= width - indent)
            {
                row.Add(word);
                content += gap + word.Length;
            }
            else
            {
                lines.Add(new string(' ', indent) + string.Join(' ', row));
                row = [word];
                content = word.Length;
                indent = restIndent;
            }
        }

        lines.Add(new string(' ', indent) + string.Join(' ', row));
        return lines;
    }
}
