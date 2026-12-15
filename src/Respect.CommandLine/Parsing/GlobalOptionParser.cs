using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// The global options found in an argument list before routing, together with the tokens that
/// were not consumed by them.
/// </summary>
/// <remarks>
/// This is the pre-routing read a host uses for options it must act on before it can build a
/// registry, such as a profile directory or a configuration root. The options are still parsed
/// normally by the application; the result is a view, not a rewrite.
/// </remarks>
public sealed class GlobalOptionParseResult
{
    internal GlobalOptionParseResult(
        ImmutableArray<ParsedOption> options,
        ImmutableArray<Diagnostic> diagnostics,
        ImmutableArray<InputToken> remaining)
    {
        Options = options;
        Diagnostics = diagnostics;
        Remaining = remaining;

        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Error)
            {
                HasErrors = true;
                break;
            }
        }
    }

    /// <summary>Gets the global options that appeared, in first-seen order.</summary>
    public ImmutableArray<ParsedOption> Options { get; }

    /// <summary>Gets the diagnostics that concern the declared global options.</summary>
    /// <remarks>
    /// Diagnostics about unknown command options are deliberately not included: a command option
    /// is not known until routing, and the scanner exists to run before that. Another parser
    /// reports command-specific mistakes after the command is resolved.
    /// </remarks>
    public ImmutableArray<Diagnostic> Diagnostics { get; }

    /// <summary>Gets the original arguments not consumed by a global option, with indices intact.</summary>
    public ImmutableArray<InputToken> Remaining { get; }

    /// <summary>Gets a value indicating whether any diagnostic is an error.</summary>
    public bool HasErrors { get; }

    /// <summary>Finds what a global option collected.</summary>
    /// <param name="name">The declared option name, without dashes.</param>
    /// <param name="option">The option, or <see langword="null"/> if it did not appear.</param>
    /// <returns><see langword="true"/> if the option appeared at least once.</returns>
    public bool TryGetOption(string name, out ParsedOption? option)
    {
        if (name is not null)
        {
            foreach (var candidate in Options)
            {
                if (string.Equals(candidate.Name, name, StringComparison.Ordinal))
                {
                    option = candidate;
                    return true;
                }
            }
        }

        option = null;
        return false;
    }
}

/// <summary>
/// Reads the global options declared on <see cref="ParserOptions.GlobalOptions"/> before a
/// catalog exists.
/// </summary>
/// <remarks>
/// <para>
/// A host that needs a bootstrap value — a profile path, a root directory — before it can compose
/// its command surface can read it with this scanner and then pass the original argument list on
/// to <see cref="CommandLineApplication.RunAsync"/>. Parsing uses the same resolver, value
/// consumption and <c>--</c> rules as the application parser, so the two cannot drift.
/// </para>
/// <para>
/// The scan is deliberately not command-aware: an option token is treated as a global anywhere
/// before <c>--</c>, and an unknown command option is left in <see cref="GlobalOptionParseResult.Remaining"/>
/// and out of the diagnostics. A command option whose value happens to spell a global option is
/// indistinguishable before routing; use the attached form or <c>--</c> for literal values.
/// </para>
/// </remarks>
public static class GlobalOptionParser
{
    private static readonly CommandDescriptor ScanCommand = new()
    {
        Id = new CommandId("respect.global-options.scan"),
        Name = "global-options",
        Arguments =
        [
            new ArgumentDescriptor
            {
                Name = "arguments",
                Arity = Arity.ZeroOrMore,
            },
        ],
    };

    /// <summary>
    /// Scans an argument list for the global options in <paramref name="options"/>.
    /// </summary>
    /// <param name="arguments">The arguments, as the process received them.</param>
    /// <param name="options">The parser options that declare <see cref="ParserOptions.GlobalOptions"/>.</param>
    /// <returns>The parsed global options, their diagnostics, and the remaining tokens.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is <see langword="null"/>.</exception>
    public static GlobalOptionParseResult Parse(
        IReadOnlyList<string> arguments,
        ParserOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var effective = options ?? ParserOptions.Default;
        var tokens = InputToken.From(arguments);

        if (effective.GlobalOptions.IsEmpty)
        {
            return new GlobalOptionParseResult([], [], tokens);
        }

        var syntax = CommandSyntax.Create(ScanCommand, effective);
        var parse = ArgumentParser.Parse(syntax, tokens, effective);
        var consumed = new HashSet<int>();

        foreach (var option in parse.Options)
        {
            foreach (var occurrence in option.Occurrences)
            {
                consumed.Add(occurrence.TokenIndex);

                foreach (var value in occurrence.Values)
                {
                    consumed.Add(value.TokenIndex);
                }
            }
        }

        var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();

        foreach (var diagnostic in syntax.Diagnostics)
        {
            if (ConcernsGlobal(diagnostic, effective.GlobalOptions))
            {
                diagnostics.Add(diagnostic);
            }
        }

        foreach (var diagnostic in parse.Diagnostics)
        {
            if (ConcernsGlobal(diagnostic, effective.GlobalOptions))
            {
                diagnostics.Add(diagnostic);
            }
        }

        var remaining = ImmutableArray.CreateBuilder<InputToken>(tokens.Length - consumed.Count);

        foreach (var token in tokens)
        {
            if (!consumed.Contains(token.Index))
            {
                remaining.Add(token);
            }
        }

        return new GlobalOptionParseResult(
            parse.Options,
            diagnostics.ToImmutable(),
            remaining.ToImmutable());
    }

    private static bool ConcernsGlobal(
        Diagnostic diagnostic,
        ImmutableArray<OptionDescriptor> globals)
    {
        if (diagnostic is null)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(diagnostic.Target) && MatchesGlobalName(diagnostic.Target, globals))
        {
            return true;
        }

        // An ambiguous abbreviation reports the typed prefix as its target and the competing
        // spellings as suggestions. It still concerns the globals when one of those spellings is
        // one of them, otherwise the bootstrap scan silently drops an error the parser will report.
        if (diagnostic.Code == DiagnosticCodes.AmbiguousOption)
        {
            foreach (var suggestion in diagnostic.Suggestions)
            {
                if (string.IsNullOrEmpty(suggestion))
                {
                    continue;
                }

                var name = suggestion.StartsWith("--", StringComparison.Ordinal)
                    ? suggestion[2..]
                    : suggestion;

                if (MatchesGlobalName(name, globals))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MatchesGlobalName(
        string name,
        ImmutableArray<OptionDescriptor> globals)
    {
        foreach (var option in globals)
        {
            if (option is null)
            {
                continue;
            }

            if (string.Equals(option.Name, name, StringComparison.Ordinal))
            {
                return true;
            }

            if (option.SupportsNegation
                && string.Equals(option.GetNegatedName(), name, StringComparison.Ordinal))
            {
                return true;
            }

            foreach (var alias in option.Aliases)
            {
                if (string.Equals(alias, name, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
