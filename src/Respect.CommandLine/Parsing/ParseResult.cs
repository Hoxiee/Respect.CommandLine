using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Respect.CommandLine;

/// <summary>
/// One appearance of an option on the command line.
/// </summary>
/// <remarks>
/// Occurrences are kept individually rather than collapsed into a value, because the number of
/// them is itself information: <c>-vvv</c> is a verbosity level, and a diagnostic about a repeated
/// option has to be able to point at the second one.
/// </remarks>
public sealed class OptionOccurrence
{
    internal OptionOccurrence(string text, int tokenIndex, bool negated, ImmutableArray<ParsedValue> values)
    {
        Text = text;
        TokenIndex = tokenIndex;
        Negated = negated;
        Values = values;
    }

    /// <summary>Gets the option as the user spelled it, such as <c>--jobs</c>, <c>-j</c> or <c>--no-color</c>.</summary>
    /// <remarks>An error message repeats what was typed, not the canonical name, or the user has to guess what it refers to.</remarks>
    public string Text { get; }

    /// <summary>Gets the index of the argument this occurrence started at.</summary>
    public int TokenIndex { get; }

    /// <summary>Gets a value indicating whether this was the <c>no-</c> form of a negatable flag.</summary>
    public bool Negated { get; }

    /// <summary>Gets the values attached to this occurrence.</summary>
    /// <remarks>Empty for a flag, and for an optional-value option given without one.</remarks>
    public ImmutableArray<ParsedValue> Values { get; }

    /// <inheritdoc/>
    public override string ToString()
        => Values.IsEmpty ? Text : $"{Text} {string.Join(' ', Values)}";
}

/// <summary>
/// Everything one option collected during a parse.
/// </summary>
public sealed class ParsedOption
{
    internal ParsedOption(
        OptionDescriptor descriptor,
        ImmutableArray<OptionOccurrence> occurrences,
        ImmutableArray<ParsedValue> values)
    {
        Descriptor = descriptor;
        Occurrences = occurrences;
        Values = values;
    }

    /// <summary>Gets the option's declaration.</summary>
    public OptionDescriptor Descriptor { get; }

    /// <summary>Gets the declared name, without dashes.</summary>
    public string Name => Descriptor.Name;

    /// <summary>Gets every appearance, in the order they were given.</summary>
    public ImmutableArray<OptionOccurrence> Occurrences { get; }

    /// <summary>Gets how many times the option appeared.</summary>
    /// <remarks>What a countable flag such as <c>-vvv</c> is read through.</remarks>
    public int Count => Occurrences.Length;

    /// <summary>Gets every value given across all occurrences, in order.</summary>
    public ImmutableArray<ParsedValue> Values { get; }

    /// <summary>Gets the last appearance, which is the one that wins when the option is not repeatable.</summary>
    public OptionOccurrence Last => Occurrences[^1];

    /// <summary>
    /// Gets a value indicating whether the winning occurrence was a <c>no-</c> form.
    /// </summary>
    /// <remarks>
    /// The last one decides, so <c>--color --no-color</c> ends up off and <c>--no-color --color</c>
    /// ends up on. Any other rule would make an alias that presets a flag impossible to override.
    /// </remarks>
    public bool IsNegated => Last.Negated;

    /// <inheritdoc/>
    public override string ToString() => $"--{Name} ({Count})";
}

/// <summary>
/// The operands one positional argument collected during a parse.
/// </summary>
public sealed class ParsedArgument
{
    internal ParsedArgument(ArgumentDescriptor descriptor, ImmutableArray<ParsedValue> values)
    {
        Descriptor = descriptor;
        Values = values;
    }

    /// <summary>Gets the argument's declaration.</summary>
    public ArgumentDescriptor Descriptor { get; }

    /// <summary>Gets the declared name.</summary>
    public string Name => Descriptor.Name;

    /// <summary>Gets the operands assigned to this argument, in order.</summary>
    public ImmutableArray<ParsedValue> Values { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{Name} ({Values.Length})";
}

/// <summary>
/// What one command line meant, as far as syntax can tell.
/// </summary>
/// <remarks>
/// <para>
/// The result of a pure function of a descriptor and an argument list: no environment is read, no
/// configuration is consulted, no value is converted, nothing is executed. That is what makes the
/// parser testable as a table of inputs and outputs — and reusable, later, for shell completion,
/// which needs to know what a half-typed line means without running any of it.
/// </para>
/// <para>
/// Values are still text here. Typing, defaults, environment variables and cross-option rules all
/// belong to binding, which happens next and can therefore be replaced without touching parsing.
/// </para>
/// </remarks>
public sealed class ParseResult
{
    private readonly ImmutableDictionary<string, ParsedOption> _options;
    private readonly ImmutableDictionary<string, ParsedArgument> _arguments;

    internal ParseResult(
        CommandSyntax syntax,
        ImmutableArray<ParsedOption> options,
        ImmutableArray<ParsedArgument> arguments,
        ImmutableArray<string> unparsedTokens,
        ImmutableArray<Diagnostic> diagnostics)
    {
        Syntax = syntax;
        Options = options;
        Arguments = arguments;
        UnparsedTokens = unparsedTokens;
        Diagnostics = diagnostics;

        var byOption = ImmutableDictionary.CreateBuilder<string, ParsedOption>(StringComparer.Ordinal);

        foreach (var option in options)
        {
            byOption[option.Name] = option;
        }

        var byArgument = ImmutableDictionary.CreateBuilder<string, ParsedArgument>(StringComparer.Ordinal);

        foreach (var argument in arguments)
        {
            byArgument[argument.Name] = argument;
        }

        _options = byOption.ToImmutable();
        _arguments = byArgument.ToImmutable();

        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Error)
            {
                HasErrors = true;
                break;
            }
        }
    }

    /// <summary>Gets the syntax the line was read against.</summary>
    public CommandSyntax Syntax { get; }

    /// <summary>Gets the command that was parsed.</summary>
    public CommandDescriptor Command => Syntax.Command;

    /// <summary>Gets the options that appeared, in the order they were first seen.</summary>
    public ImmutableArray<ParsedOption> Options { get; }

    /// <summary>Gets the positional arguments that received operands, in declaration order.</summary>
    public ImmutableArray<ParsedArgument> Arguments { get; }

    /// <summary>
    /// Gets the arguments that followed a <c>--</c> separator, verbatim.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The pass-through channel: a command that forwards a tail of arguments to another tool reads
    /// them here, as in <c>run -- --flag-for-the-other-thing</c>.
    /// </para>
    /// <para>
    /// They are also offered to the command's positional arguments, so <c>rm -- -rf</c> deletes a
    /// file named <c>-rf</c> as POSIX requires. What they are not is an error when nothing declares
    /// room for them: the separator is an explicit statement that the tail is not this command's
    /// business, so it is carried rather than rejected.
    /// </para>
    /// </remarks>
    public ImmutableArray<string> UnparsedTokens { get; }

    /// <summary>Gets everything wrong with the line, in the order it was found.</summary>
    public ImmutableArray<Diagnostic> Diagnostics { get; }

    /// <summary>Gets a value indicating whether any diagnostic is an error.</summary>
    /// <remarks>Nothing should be executed when this is set; the exit code is <see cref="ExitCodes.UsageError"/>.</remarks>
    public bool HasErrors { get; }

    /// <summary>
    /// Finds what an option collected.
    /// </summary>
    /// <param name="name">The declared name, without dashes.</param>
    /// <param name="option">The option, or <see langword="null"/> if it did not appear.</param>
    /// <returns><see langword="true"/> if the option appeared at least once.</returns>
    public bool TryGetOption(string name, [NotNullWhen(true)] out ParsedOption? option)
    {
        if (name is null)
        {
            option = null;
            return false;
        }

        return _options.TryGetValue(name, out option);
    }

    /// <summary>
    /// Finds what a positional argument collected.
    /// </summary>
    /// <param name="name">The declared name.</param>
    /// <param name="argument">The argument, or <see langword="null"/> if it received nothing.</param>
    /// <returns><see langword="true"/> if the argument received at least one operand.</returns>
    public bool TryGetArgument(string name, [NotNullWhen(true)] out ParsedArgument? argument)
    {
        if (name is null)
        {
            argument = null;
            return false;
        }

        return _arguments.TryGetValue(name, out argument);
    }

    /// <summary>
    /// Determines whether an option appeared on the command line.
    /// </summary>
    /// <param name="name">The declared name, without dashes.</param>
    /// <returns><see langword="true"/> if it appeared.</returns>
    /// <remarks>
    /// Answers a question a bound value cannot: whether the user said this, as opposed to it
    /// having been defaulted or inherited from the environment.
    /// </remarks>
    public bool WasSpecified(string name) => TryGetOption(name, out _) || TryGetArgument(name, out _);
}
