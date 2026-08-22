using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// How the parser reads a command line.
/// </summary>
/// <remarks>
/// <para>
/// The defaults are the GNU behaviour users of <c>git</c>, <c>docker</c> and <c>dotnet</c> already
/// expect: options and operands may be interleaved, and an unambiguous abbreviation of a long
/// option is accepted. The switches exist so that a utility meaning to be strictly POSIX can say
/// so, not so that every application invents its own dialect.
/// </para>
/// <para>
/// One instance is shared by routing and parsing, because the two have to agree: the router must
/// know which options take a value in order to tell a value apart from a command name.
/// </para>
/// </remarks>
public sealed record ParserOptions
{
    private readonly ImmutableArray<OptionDescriptor> _globalOptions = [];
    private readonly int _maxSuggestions = 3;

    /// <summary>Gets the default options.</summary>
    public static ParserOptions Default { get; } = new();

    /// <summary>
    /// Gets a value indicating whether the first operand ends option parsing.
    /// </summary>
    /// <remarks>
    /// POSIX Utility Syntax Guideline 9 puts all options before the operands, and a strictly
    /// conforming utility must therefore treat everything from the first operand onward as an
    /// operand — so <c>build a -j4</c> passes <c>-j4</c> through untouched. GNU permutes instead,
    /// which is what nearly every modern tool does and what this defaults to. An application
    /// honouring <c>POSIXLY_CORRECT</c> reads the variable itself and sets this; the parser
    /// performs no I/O of its own.
    /// </remarks>
    public bool PosixlyCorrect { get; init; }

    /// <summary>
    /// Gets a value indicating whether an unambiguous prefix of a long option is accepted.
    /// </summary>
    /// <remarks>
    /// GNU behaviour: <c>--outp</c> resolves to <c>--output</c> when nothing else starts that way,
    /// and reports <see cref="DiagnosticCodes.AmbiguousOption"/> with the candidates when
    /// something does. Turn it off for a utility that must reject anything but the full spelling
    /// — adding an option can otherwise make a previously valid abbreviation ambiguous, which is
    /// a compatibility hazard for scripts.
    /// </remarks>
    public bool AllowAbbreviations { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether repeating an option that is not
    /// <see cref="OptionDescriptor.Repeatable"/> is an error.
    /// </summary>
    /// <remarks>
    /// Off by default, where the last occurrence wins. That is the convention behind
    /// <c>alias ls='ls --color=never'</c> still being overridable with <c>ls --color=always</c>,
    /// and turning it off would break every such alias. Set it for a utility that would rather
    /// refuse an instruction it cannot obey twice.
    /// </remarks>
    public bool StrictRepeats { get; init; }

    /// <summary>
    /// Gets a value indicating whether unknown names get "did you mean" candidates.
    /// </summary>
    public bool EnableSuggestions { get; init; } = true;

    /// <summary>Gets the greatest number of candidates a suggestion carries. Negative values clamp to zero.</summary>
    public int MaxSuggestions
    {
        get => _maxSuggestions;
        init => _maxSuggestions = Math.Max(0, value);
    }

    /// <summary>
    /// Gets options that every command accepts, such as <c>--help</c> or <c>--json</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Merged into each command's own set when its syntax is resolved, so that a plugin's command
    /// accepts the host's global options without knowing they exist — the same reason the command
    /// model carries no reference to the application that hosts it.
    /// </para>
    /// <para>
    /// They are also recognised before the command name, so <c>--verbose build</c> works as well
    /// as <c>build --verbose</c>. A command declaring an option that collides with a global one
    /// keeps its own and the collision is reported; see <see cref="CommandSyntax.Diagnostics"/>.
    /// </para>
    /// </remarks>
    public ImmutableArray<OptionDescriptor> GlobalOptions
    {
        get => _globalOptions;
        init => _globalOptions = value.IsDefault ? [] : value;
    }
}
