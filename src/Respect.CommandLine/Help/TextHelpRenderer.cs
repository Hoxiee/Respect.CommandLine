using System.Collections.Immutable;
using System.Globalization;
using System.Text;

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
            if (section is null || (!hidden.IsEmpty && hidden.Contains(section.Id)))
            {
                continue;
            }

            var first = lines.Count;
            RenderSection(Sanitize(section), lines, width, theme, colon);

            if (lines.Count > first && first > 0)
            {
                lines.Insert(first, string.Empty);
            }
        }

        if (lines.Count == 0)
        {
            return "\n";
        }

        // A trailing empty element makes string.Join produce the one final newline without
        // allocating a second copy of the whole document.
        lines.Add(string.Empty);
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Escapes control characters in model text before it reaches the terminal.
    /// </summary>
    /// <remarks>
    /// A model can be built by a small host from descriptor prose or a manifest, so its strings are
    /// not automatically trusted. Sanitizing here covers every path through the built-in renderer,
    /// including the themed tokens, without touching handler-authored <c>IOutput</c> prose that may
    /// intentionally contain ANSI styling.
    /// </remarks>
    private static HelpSection Sanitize(HelpSection section)
    {
        var paragraphs = ImmutableArray<string>.Empty;

        if (!section.Paragraphs.IsDefault && !section.Paragraphs.IsEmpty)
        {
            var builder = ImmutableArray.CreateBuilder<string>(section.Paragraphs.Length);

            foreach (var paragraph in section.Paragraphs)
            {
                builder.Add(TextSanitizer.Escape(paragraph));
            }

            paragraphs = builder.ToImmutable();
        }

        var entries = ImmutableArray<HelpEntry>.Empty;

        if (!section.Entries.IsDefault && !section.Entries.IsEmpty)
        {
            var builder = ImmutableArray.CreateBuilder<HelpEntry>(section.Entries.Length);

            foreach (var entry in section.Entries)
            {
                if (entry is null)
                {
                    continue;
                }

                builder.Add(entry with
                {
                    Term = TextSanitizer.Escape(entry.Term),
                    ShortForm = entry.ShortForm is null ? null : TextSanitizer.Escape(entry.ShortForm),
                    Summary = entry.Summary is null ? null : TextSanitizer.Escape(entry.Summary),
                    Annotations = entry.Annotations.IsDefault
                        ? []
                        : [.. entry.Annotations.Select(TextSanitizer.Escape)],
                });
            }

            entries = builder.ToImmutable();
        }

        return section with
        {
            Heading = TextSanitizer.Escape(section.Heading),
            Paragraphs = paragraphs,
            Entries = entries,
        };
    }

    private static void RenderSection(
        HelpSection section, List<string> lines, int width, HelpTheme theme, bool colon)
    {
        switch (section.Kind)
        {
            case HelpSectionKind.Prose:
                ProseSection(section, lines, width, theme, colon);
                break;

            case HelpSectionKind.Synopsis:
                SynopsisSection(section, lines, width, theme, colon);
                break;

            case HelpSectionKind.Definitions:
                DefinitionsSection(section, lines, width, theme, colon);
                break;

            default:
                break;
        }
    }

    // The heading sits alone on its line, so a trailing colon changes no column measurement; it is
    // host policy (TextHelpOptions.HeadingsEndWithColon), applied before the style so the whole
    // "USAGE:" is coloured as one token.
    private static string HeadingLine(HelpSection section, HelpTheme theme, bool colon)
        => theme.Style(theme.Heading, colon ? section.Heading + ":" : section.Heading);

    private static void ProseSection(
        HelpSection section, List<string> lines, int width, HelpTheme theme, bool colon)
    {
        lines.Add(HeadingLine(section, theme, colon));

        for (var index = 0; index < section.Paragraphs.Length; index++)
        {
            if (index > 0)
            {
                lines.Add(string.Empty);
            }

            WrapAppend(section.Paragraphs[index], width, BodyIndent, BodyIndent, lines);
        }
    }

    private static void SynopsisSection(
        HelpSection section, List<string> lines, int width, HelpTheme theme, bool colon)
    {
        lines.Add(HeadingLine(section, theme, colon));

        foreach (var paragraph in section.Paragraphs)
        {
            WrapAppend(paragraph, width, BodyIndent, SynopsisIndent, lines);
        }
    }

    private static void DefinitionsSection(
        HelpSection section, List<string> lines, int width, HelpTheme theme, bool colon)
    {
        lines.Add(HeadingLine(section, theme, colon));

        if (section.Entries.IsEmpty)
        {
            return;
        }

        // When any entry in the section has a short form, the ones without one are padded so long
        // forms line up under short ones; the padding is part of the tag for alignment.
        var anyShort = false;

        foreach (var entry in section.Entries)
        {
            if (entry.ShortForm is not null)
            {
                anyShort = true;
                break;
            }
        }

        var widest = 0;

        foreach (var entry in section.Entries)
        {
            widest = Math.Max(widest, TagLength(entry, anyShort));
        }

        var descriptionColumn = Math.Min(MaxDescriptionColumn, BodyIndent + widest + DescriptionPadding);

        foreach (var entry in section.Entries)
        {
            var tagLength = TagLength(entry, anyShort);

            // The styled tag carries the ANSI; the plain tag's length is what every column
            // calculation uses, so styling never shifts an alignment.
            var styledTag = StyledTag(entry, anyShort, theme);
            var description = Description(entry);

            if (description.Length == 0)
            {
                // The tag is alone on its line, and it is not padded: no trailing whitespace.
                lines.Add(SpacesOf(BodyIndent) + styledTag);
                continue;
            }

            var fits = BodyIndent + tagLength + 1 <= descriptionColumn;

            if (fits)
            {
                // The tag and its padding reach the description column, so the first wrapped row
                // continues on the tag's line; continuation rows join at that column.
                var prefix = string.Concat(
                    SpacesOf(BodyIndent),
                    styledTag,
                    SpacesOf(descriptionColumn - BodyIndent - tagLength));

                WrapAppend(description, width, descriptionColumn, descriptionColumn, lines, prefix, descriptionColumn);
            }
            else
            {
                // The tag is wider than the description column, so it takes its own line and the
                // description starts at the column on the next line.
                lines.Add(SpacesOf(BodyIndent) + styledTag);
                WrapAppend(description, width, descriptionColumn, descriptionColumn, lines);
            }
        }
    }

    private static string Tag(HelpEntry entry, bool anyShort)
    {
        if (entry.ShortForm is not null)
        {
            return entry.ShortForm + ", " + entry.Term;
        }

        return anyShort ? new string(' ', ShortFormPadding) + entry.Term : entry.Term;
    }

    private static int TagLength(HelpEntry entry, bool anyShort)
        => DisplayText.Width(entry.Term)
            + (entry.ShortForm is null
                ? anyShort ? ShortFormPadding : 0
                : DisplayText.Width(entry.ShortForm) + 2);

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

        return anyShort ? SpacesOf(ShortFormPadding) + term : term;
    }

    private static string Description(HelpEntry entry)
    {
        if (entry.Annotations.IsEmpty)
        {
            return entry.Summary ?? string.Empty;
        }

        var builder = new StringBuilder(entry.Summary?.Length ?? 0);

        if (entry.Summary is { Length: > 0 } summary)
        {
            builder.Append(summary);
        }

        foreach (var annotation in entry.Annotations)
        {
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append('[').Append(annotation).Append(']');
        }

        return builder.ToString();
    }

    private static string SpacesOf(int count)
        => (uint)count < (uint)SpaceCache.Length ? SpaceCache[count] : new string(' ', count);

    private static readonly string[] SpaceCache = CreateSpaceCache();

    private static string[] CreateSpaceCache()
    {
        var spaces = new string[81];

        for (var index = 0; index < spaces.Length; index++)
        {
            spaces[index] = new string(' ', index);
        }

        return spaces;
    }

    /// <summary>
    /// Greedily folds words into lines of at most <paramref name="width"/> columns, appending the
    /// result directly to <paramref name="lines"/>. A single word wider than the line is emitted
    /// whole and overflows.
    /// </summary>
    /// <param name="text">The text to fold; runs of whitespace collapse to one space.</param>
    /// <param name="width">The width to fold to, including each line's indent.</param>
    /// <param name="firstIndent">The indent of the first line.</param>
    /// <param name="restIndent">The indent of continuation lines.</param>
    /// <param name="lines">The destination.</param>
    /// <param name="firstPrefix">
    /// A literal prefix for the first line instead of <paramref name="firstIndent"/> spaces, used
    /// to put a definition's tag in front of its first wrapped row.
    /// </param>
    /// <param name="firstPrefixWidth">
    /// The width <paramref name="firstPrefix"/> occupies for wrapping, when it differs from its
    /// string length because it carries ANSI styling.
    /// </param>
    private static void WrapAppend(
        string text,
        int width,
        int firstIndent,
        int restIndent,
        List<string> lines,
        string? firstPrefix = null,
        int? firstPrefixWidth = null)
    {
        var position = 0;
        var length = text.Length;

        while (position < length && char.IsWhiteSpace(text[position]))
        {
            position++;
        }

        if (position >= length)
        {
            return;
        }

        var builder = new StringBuilder(Math.Min(text.Length + 8, 256));
        var indent = firstPrefixWidth ?? firstIndent;
        builder.Append(firstPrefix ?? SpacesOf(firstIndent));

        var contentWidth = 0;
        var wordCount = 0;

        while (position < length)
        {
            while (position < length && char.IsWhiteSpace(text[position]))
            {
                position++;
            }

            if (position >= length)
            {
                break;
            }

            var wordStart = position;

            while (position < length && !char.IsWhiteSpace(text[position]))
            {
                position++;
            }

            var wordLength = position - wordStart;
            var wordWidth = DisplayText.Width(text.AsSpan(wordStart, wordLength));

            if (wordCount > 0 && contentWidth + 1 + wordWidth > width - indent)
            {
                lines.Add(builder.ToString());
                builder.Clear();
                indent = restIndent;
                builder.Append(SpacesOf(restIndent));
                contentWidth = 0;
                wordCount = 0;
            }

            if (wordCount > 0)
            {
                builder.Append(' ');
                contentWidth++;
            }

            builder.Append(text, wordStart, wordLength);
            contentWidth += wordWidth;
            wordCount++;
        }

        if (wordCount > 0)
        {
            lines.Add(builder.ToString());
        }
    }
}
