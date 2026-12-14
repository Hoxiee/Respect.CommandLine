using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// When the framework colours the help it prints.
/// </summary>
public enum HelpColorMode
{
    /// <summary>Colour when the terminal supports it and nothing turned it off.</summary>
    /// <remarks>
    /// Follows the same decision as everything else — a redirected stream, <c>NO_COLOR</c>,
    /// <c>TERM=dumb</c>, or <c>--no-color</c> each disable it — so help agrees with the rest of the
    /// program about whether ANSI reaches the reader.
    /// </remarks>
    Auto = 0,

    /// <summary>Always colour, even when redirected. The <c>CLICOLOR_FORCE</c> of help alone.</summary>
    Always = 1,

    /// <summary>Never colour, whatever the terminal can do.</summary>
    Never = 2,
}

/// <summary>
/// How a <see cref="CommandLineApplication"/> presents the help it prints: which sections a reader
/// sees, whether it is coloured, and with what palette.
/// </summary>
/// <remarks>
/// <para>
/// This is host policy, set once on <see cref="ApplicationOptions.Help"/>, not something an end
/// user toggles per run. It governs only the human text: <c>--help --json</c> is a machine
/// contract and always carries every section.
/// </para>
/// <para>
/// The defaults preserve what the framework has always printed — every section, in the documented
/// order — while turning colour on wherever the terminal can show it. A host that finds the full
/// reference too heavy for everyday use reaches for <see cref="Compact"/> or names the sections it
/// wants gone in <see cref="HiddenSections"/>.
/// </para>
/// </remarks>
public sealed record HelpOptions
{
    private readonly ImmutableArray<HelpSectionId> _hiddenSections = [];

    /// <summary>
    /// Gets the sections omitted from printed help, by identity.
    /// </summary>
    /// <remarks>
    /// A section named here is dropped whole. <see cref="HelpSectionId.Usage"/> can be hidden like
    /// any other, but a reader who cannot see the usage line cannot see how to invoke the command,
    /// so think twice before hiding it. Empty by default.
    /// </remarks>
    public ImmutableArray<HelpSectionId> HiddenSections
    {
        get => _hiddenSections;
        init => _hiddenSections = value.IsDefault ? [] : value;
    }

    /// <summary>Gets when colour is emitted. <see cref="HelpColorMode.Auto"/> by default.</summary>
    public HelpColorMode ColorMode { get; init; } = HelpColorMode.Auto;

    /// <summary>Gets the palette used when colour is emitted. <see cref="HelpTheme.Default"/> by default.</summary>
    public HelpTheme Theme { get; init; } = HelpTheme.Default;

    /// <summary>
    /// Gets a host renderer that replaces the built-in human-readable help page, or
    /// <see langword="null"/> to keep the built-in renderer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The application keeps routing, option ownership, diagnostics, exit codes, and the
    /// <c>--help --json</c> contract. A renderer receives the resolved request and model, writes
    /// through <see cref="HelpRenderContext.Output"/>, and returns <see langword="false"/> to
    /// fall back to the built-in text renderer when it does not want to handle a request.
    /// </para>
    /// <para>
    /// The renderer is host policy, like colour mode and hidden sections; it is not an end-user
    /// switch.
    /// </para>
    /// </remarks>
    public HelpRenderer? Renderer { get; init; }

    /// <summary>
    /// Gets whether section headings are followed by a colon (<c>USAGE:</c> rather than
    /// <c>USAGE</c>). <see langword="false"/> by default.
    /// </summary>
    /// <remarks>
    /// Purely how the headings read; independent of colour, so it applies whether or not ANSI
    /// reaches the reader. A host that prefers the <c>USAGE:</c> style sets it once here.
    /// </remarks>
    public bool HeadingsEndWithColon { get; init; }

    /// <summary>
    /// Gets the default policy: every section shown, colour when the terminal supports it, the
    /// default palette.
    /// </summary>
    public static HelpOptions Default { get; } = new();

    /// <summary>
    /// Gets a trimmed policy for everyday use: the reference-style sections a reader rarely needs
    /// mid-task — <c>EXIT STATUS</c>, <c>ENVIRONMENT</c>, and <c>SEE ALSO</c> — are hidden, colour
    /// is unchanged.
    /// </summary>
    /// <remarks>
    /// A reader chasing an exit code or an environment variable still finds them in
    /// <c>--help --json</c> and in generated reference documentation; this only lightens the terse
    /// terminal help.
    /// </remarks>
    public static HelpOptions Compact { get; } = new()
    {
        HiddenSections = [HelpSectionId.ExitStatus, HelpSectionId.Environment, HelpSectionId.SeeAlso],
    };

    /// <inheritdoc/>
    /// <remarks>
    /// The generated record equality would compare the backing array of
    /// <see cref="HiddenSections"/> by reference; two policies that hide the same sections are the
    /// same policy, so the sequence is compared element by element.
    /// </remarks>
    public bool Equals(HelpOptions? other)
        => ReferenceEquals(this, other)
            || (other is not null
                && ColorMode == other.ColorMode
                && Theme == other.Theme
                && HeadingsEndWithColon == other.HeadingsEndWithColon
                && Equals(Renderer, other.Renderer)
                && HiddenSections.AsSpan().SequenceEqual(other.HiddenSections.AsSpan()));

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ColorMode);
        hash.Add(Theme);
        hash.Add(HeadingsEndWithColon);
        hash.Add(Renderer);

        foreach (var section in HiddenSections)
        {
            hash.Add(section);
        }

        return hash.ToHashCode();
    }

    /// <summary>
    /// Resolves this policy against a run's actual width and colour capability into the options the
    /// renderer consumes.
    /// </summary>
    /// <param name="width">The width to wrap to, from the terminal.</param>
    /// <param name="supportsColor">
    /// Whether ANSI will survive to the destination, as the output has already decided (redirection,
    /// <c>NO_COLOR</c>, <c>--no-color</c>, and machine-readable mode all fold into this).
    /// </param>
    /// <returns>The resolved <see cref="TextHelpOptions"/>.</returns>
    public TextHelpOptions Resolve(int width, bool supportsColor)
    {
        var coloured = ColorMode switch
        {
            HelpColorMode.Always => true,
            HelpColorMode.Never => false,
            _ => supportsColor,
        };

        return new TextHelpOptions
        {
            Layout = new HelpLayout { Width = width },
            Theme = coloured ? Theme : HelpTheme.None,
            HiddenSections = HiddenSections,
            HeadingsEndWithColon = HeadingsEndWithColon,
        };
    }
}
