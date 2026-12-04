using System.Collections.Immutable;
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
/// The ANSI styling a text help renderer wraps its structural tokens in.
/// </summary>
/// <remarks>
/// <para>
/// Each member is a raw SGR "on" sequence — <c>"\u001b[1;33m"</c> — or the empty string for "do
/// not style this". The renderer emits <c>member + text + <see cref="Reset"/></c> only when the
/// member is non-empty, so <see cref="None"/> (every member empty) makes the renderer emit output
/// byte-for-byte identical to the uncoloured layout. Colour is therefore an additive, opt-in layer
/// over a still-deterministic projection, which is what keeps snapshot tests meaningful.
/// </para>
/// <para>
/// Only the tokens whose width the layout has already accounted for are styled — section
/// headings, definition terms, and short forms. Wrapped prose and the synopsis stay unstyled so
/// that an escape sequence can never be miscounted as a visible column and throw off alignment.
/// </para>
/// </remarks>
public sealed record HelpTheme
{
    /// <summary>Gets the style applied to a section heading, such as <c>OPTIONS</c>.</summary>
    public string Heading { get; init; } = string.Empty;

    /// <summary>Gets the style applied to a definition term — an option's long form, a subcommand
    /// name, an argument placeholder, an environment variable, an exit code.</summary>
    public string Term { get; init; } = string.Empty;

    /// <summary>Gets the style applied to an option's short form, such as <c>-o</c>.</summary>
    public string ShortForm { get; init; } = string.Empty;

    /// <summary>Gets the sequence that ends any styled span.</summary>
    /// <remarks>Applied only after a non-empty style, so it never appears on its own.</remarks>
    public string Reset { get; init; } = "\u001b[0m";

    /// <summary>Gets the colourless theme: every style empty, so the renderer emits no ANSI.</summary>
    public static HelpTheme None { get; } = new()
    {
        Heading = string.Empty,
        Term = string.Empty,
        ShortForm = string.Empty,
        Reset = string.Empty,
    };

    /// <summary>
    /// Gets a legible default palette: bold-yellow headings, cyan terms and short forms.
    /// </summary>
    /// <remarks>
    /// Uses only the eight base colours and the bold attribute, which every ANSI terminal renders
    /// and which respect a user's chosen palette rather than pinning literal RGB.
    /// </remarks>
    public static HelpTheme Default { get; } = new()
    {
        Heading = "\u001b[1;33m",
        Term = "\u001b[36m",
        ShortForm = "\u001b[36m",
    };

    internal string Style(string style, string text)
        => style.Length == 0 ? text : style + text + Reset;
}

/// <summary>
/// Everything the text help renderer needs beyond the model: how wide to wrap, whether and how to
/// colour, and which sections to leave out.
/// </summary>
public sealed record TextHelpOptions
{
    private readonly ImmutableArray<HelpSectionId> _hiddenSections = [];

    /// <summary>Gets the layout to wrap to.</summary>
    public HelpLayout Layout { get; init; } = HelpLayout.Default;

    /// <summary>Gets the colour theme; <see cref="HelpTheme.None"/> emits no ANSI.</summary>
    public HelpTheme Theme { get; init; } = HelpTheme.None;

    /// <summary>
    /// Gets whether each section heading is followed by a colon (<c>USAGE:</c> rather than
    /// <c>USAGE</c>). <see langword="false"/> by default.
    /// </summary>
    /// <remarks>
    /// A presentation choice for the host, kept apart from the theme because it is independent of
    /// colour: it applies whether or not ANSI is emitted, and the colon sits on the heading's own
    /// line, so it shifts no column the layout measured.
    /// </remarks>
    public bool HeadingsEndWithColon { get; init; }

    /// <summary>
    /// Gets the sections that are omitted from the rendered text, by identity.
    /// </summary>
    /// <remarks>
    /// A section named here is dropped whole — heading and body. The model is unchanged, so
    /// <c>--help --json</c> and any caller reading the model directly still see every section; only
    /// this rendering is trimmed. Empty by default: everything the model produced is shown.
    /// </remarks>
    public ImmutableArray<HelpSectionId> HiddenSections
    {
        get => _hiddenSections;
        init => _hiddenSections = value.IsDefault ? [] : value;
    }

    /// <summary>Gets the default options: width 80, no colour, no section hidden.</summary>
    public static TextHelpOptions Default { get; } = new();

    /// <inheritdoc/>
    /// <remarks>
    /// As with <see cref="HelpOptions"/>, the hidden-section array is compared element by element
    /// rather than by the identity of its backing storage.
    /// </remarks>
    public bool Equals(TextHelpOptions? other)
        => ReferenceEquals(this, other)
            || (other is not null
                && Layout == other.Layout
                && Theme == other.Theme
                && HeadingsEndWithColon == other.HeadingsEndWithColon
                && HiddenSections.AsSpan().SequenceEqual(other.HiddenSections.AsSpan()));

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Layout);
        hash.Add(Theme);
        hash.Add(HeadingsEndWithColon);

        foreach (var section in HiddenSections)
        {
            hash.Add(section);
        }

        return hash.ToHashCode();
    }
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
/// ANSI is emitted only for the tokens a <see cref="HelpTheme"/> styles, and never for a
/// colourless theme — <see cref="HelpTheme.None"/>, the default, produces exactly the text it
/// always has. Whichever theme is in force, the renderer never leaves trailing whitespace on a
/// line and never omits the single trailing newline: those are invariants, because they are what
/// make a snapshot diff mean something.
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
    /// Renders a help model to text at the default width, without colour.
    /// </summary>
    /// <param name="model">The help to render.</param>
    /// <returns>
    /// The rendered text: one section per paragraph block, a blank line between sections, no
    /// leading or trailing blank line, and exactly one trailing <c>\n</c>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="model"/> is <see langword="null"/>.</exception>
    public static string Render(HelpModel model)
        => RenderWithOptions(model, TextHelpOptions.Default);

    /// <summary>
    /// Renders a help model to text at a given width, without colour.
    /// </summary>
    /// <param name="model">The help to render.</param>
    /// <param name="layout">The layout to wrap to, or <see langword="null"/> for <see cref="HelpLayout.Default"/>.</param>
    /// <returns>
    /// The rendered text: one section per paragraph block, a blank line between sections, no
    /// leading or trailing blank line, and exactly one trailing <c>\n</c>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="model"/> is <see langword="null"/>.</exception>
    public static string Render(HelpModel model, HelpLayout? layout = null)
        => RenderWithOptions(model, new TextHelpOptions { Layout = layout ?? HelpLayout.Default });

    /// <summary>
    /// Renders a help model to text.
    /// </summary>
    /// <param name="model">The help to render.</param>
    /// <param name="options">
    /// How to render — width, colour, and which sections to omit — or <see langword="null"/> for
    /// <see cref="TextHelpOptions.Default"/> (width 80, no colour, every section shown).
    /// </param>
    /// <returns>
    /// The rendered text: one section per paragraph block, a blank line between sections, no
    /// leading or trailing blank line, and exactly one trailing <c>\n</c>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="model"/> is <see langword="null"/>.</exception>
    public static string RenderWithOptions(HelpModel model, TextHelpOptions? options)
    {
        ArgumentNullException.ThrowIfNull(model);

        options ??= TextHelpOptions.Default;
        var width = options.Layout.Width;
        var theme = options.Theme;
        var hidden = options.HiddenSections;
        var colon = options.HeadingsEndWithColon;
        var lines = new List<string>();

        foreach (var section in model.Sections)
        {
            if (!hidden.IsEmpty && hidden.Contains(section.Id))
            {
                continue;
            }

            var block = RenderSection(section, width, theme, colon);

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

    private static List<string> RenderSection(HelpSection section, int width, HelpTheme theme, bool colon) => section.Kind switch
    {
        HelpSectionKind.Prose => ProseSection(section, width, theme, colon),
        HelpSectionKind.Synopsis => SynopsisSection(section, width, theme, colon),
        HelpSectionKind.Definitions => DefinitionsSection(section, width, theme, colon),
        _ => [],
    };

    // The heading sits alone on its line, so a trailing colon changes no column measurement; it is
    // host policy (TextHelpOptions.HeadingsEndWithColon), applied before the style so the whole
    // "USAGE:" is coloured as one token.
    private static string HeadingLine(HelpSection section, HelpTheme theme, bool colon)
        => theme.Style(theme.Heading, colon ? section.Heading + ":" : section.Heading);

    private static List<string> ProseSection(HelpSection section, int width, HelpTheme theme, bool colon)
    {
        var lines = new List<string> { HeadingLine(section, theme, colon) };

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

    private static List<string> SynopsisSection(HelpSection section, int width, HelpTheme theme, bool colon)
    {
        var lines = new List<string> { HeadingLine(section, theme, colon) };

        foreach (var paragraph in section.Paragraphs)
        {
            foreach (var row in Wrap(paragraph, width, BodyIndent, SynopsisIndent))
            {
                lines.Add(row);
            }
        }

        return lines;
    }

    private static List<string> DefinitionsSection(HelpSection section, int width, HelpTheme theme, bool colon)
    {
        var lines = new List<string> { HeadingLine(section, theme, colon) };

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

            // The styled tag carries the ANSI; the plain tag's length is what every column
            // calculation uses, so styling never shifts an alignment.
            var styledTag = StyledTag(entry, anyShort, theme);
            var description = Description(entry);

            if (description.Length == 0)
            {
                // The tag is alone on its line, and it is not padded: no trailing whitespace.
                lines.Add(new string(' ', BodyIndent) + styledTag);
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
                lines.Add(new string(' ', BodyIndent) + styledTag + pad + rows[0][descriptionColumn..]);

                for (var row = 1; row < rows.Count; row++)
                {
                    lines.Add(rows[row]);
                }
            }
            else
            {
                // The tag is wider than the description column, so it takes its own line and the
                // description starts at the column on the next line.
                lines.Add(new string(' ', BodyIndent) + styledTag);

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

    // The colour-carrying twin of Tag: the same characters, with the short form and term wrapped
    // in their styles and the ", " separator and leading padding left plain. For HelpTheme.None
    // this returns exactly what Tag does.
    private static string StyledTag(HelpEntry entry, bool anyShort, HelpTheme theme)
    {
        if (entry.ShortForm is not null)
        {
            return theme.Style(theme.ShortForm, entry.ShortForm) + ", " + theme.Style(theme.Term, entry.Term);
        }

        var term = theme.Style(theme.Term, entry.Term);

        return anyShort ? new string(' ', ShortFormPadding) + term : term;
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
