using System.Collections.Immutable;
using Xunit;

namespace Respect.CommandLine.Conformance;

/// <summary>
/// Pins the parser against the conventions it claims to implement, one rule at a time.
/// </summary>
/// <remarks>
/// <para>
/// The behavioural tests in <c>Respect.CommandLine.Tests</c> answer "what does a user who types
/// this get". This suite answers the other question: "which rule says so". Each theory is one
/// rule, quoted in its own documentation, and each row is one case — so a rule can be traced to a
/// test and a test to a rule. That traceability is what earns a CLI framework the right to call
/// itself an alternative to the established ones; a framework that parses <em>almost</em> like
/// every other tool is worse than one that says exactly how it parses.
/// </para>
/// <para>
/// The rules are POSIX.1 XBD Section 12.2 "Utility Syntax Guidelines" (numbered 1-13) and the GNU
/// <c>getopt_long</c> extensions. Where this framework deviates, the deviation has its own test
/// under "documented deviations" rather than a paragraph in a document nobody diffs — a suite that
/// honestly lists where it departs from POSIX is worth more than one that pretends it does not.
/// </para>
/// </remarks>
public sealed class PosixGnuConformance
{
    /// <summary>
    /// The utility every unqualified case below is parsed against.
    /// </summary>
    /// <remarks>
    /// Deliberately covers each arity that the guidelines distinguish: flags to bundle, a
    /// digit-named flag pair so that <c>-12</c> can be shown to be a bundle rather than one
    /// multi-digit option, a required value, an optional value, a negatable flag, a repeatable
    /// option, a multi-value option, and one long name that is a strict prefix of another.
    /// </remarks>
    private static readonly CommandDescriptor Util = CommandBuilder.Create("posix.util", "util")
        .Flag("verbose", 'v')
        .Flag("quiet", 'q')
        .Flag("one", '1')
        .Flag("two", '2')
        .Option("output", option => option.Short('o').Takes(ValueTypeRef.Path))
        .Option("jobs", option => option.Short('j').Takes(ValueTypeRef.Int32))
        .Option("pager", option => option.TakesOptional(ValueTypeRef.String))
        .Option("color", option => option.Negatable())
        .Option("colorize", option => option.Negatable())
        .Option("vendor", option => option.Short('W').Takes(ValueTypeRef.String))
        .Option("tag", option => option.Takes(ValueTypeRef.String).Repeatable())
        .Option("exclude", option => option.TakesMany(ValueTypeRef.String))
        .Argument("file", argument => argument.Many(0))
        .Build();

    /// <summary>
    /// A second utility, for the one guideline that is about operands rather than options.
    /// </summary>
    /// <remarks>
    /// Both operands take exactly one value: a variadic first operand is refused by the validator,
    /// since nothing could then decide where the first argument stops.
    /// </remarks>
    private static readonly CommandDescriptor Move = CommandBuilder.Create("posix.move", "move")
        .Argument("source", argument => argument.Required())
        .Argument("dest", argument => argument.Required())
        .Build();

    [Fact]
    public void TheFixturesAreValidCommands()
    {
        // The parser does not validate, so an invalid fixture would let every case below pass while
        // proving nothing about a command anybody could actually register.
        Assert.True(DescriptorValidator.Validate(Util).IsValid);
        Assert.True(DescriptorValidator.Validate(Move).IsValid);
    }

    /// <summary>
    /// Guideline 3: "Each option name should be a single alphanumeric character... Multi-digit
    /// options should not be allowed."
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    [Theory]
    [InlineData("-1", "one")]
    [InlineData("-2", "two")]
    // The point of the rule: `-12` is two single-character options, never one option named "12".
    [InlineData("-12", "one two")]
    [InlineData("-v1", "verbose one")]
    public void Guideline03_AnOptionNameIsOneAlphanumericCharacter(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>Guideline 4: "All options should be preceded by the '-' delimiter character."</summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    [Theory]
    [InlineData("-v", "verbose")]
    // Without the delimiter the same text is an operand, not an option.
    [InlineData("v", "<file>=v")]
    [InlineData("verbose", "<file>=verbose")]
    public void Guideline04_OptionsArePrecededByADash(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>
    /// Guideline 5: "Options without option-arguments should be accepted when grouped behind one
    /// '-' delimiter."
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    [Theory]
    [InlineData("-vq", "verbose quiet")]
    [InlineData("-qv", "quiet verbose")]
    [InlineData("-vq -1", "verbose quiet one")]
    // A group may end with an option that does take a value; what follows the group is its value.
    [InlineData("-vqo out", "verbose quiet output=out")]
    public void Guideline05_FlagsMayBeGroupedBehindOneDash(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>
    /// Guideline 6: "Each option and option-argument should be a separate argument", with the
    /// historical exception that <c>getopt()</c> accepts an option-argument adjacent to its option
    /// character in the same argument.
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    [Theory]
    [InlineData("-o out", "output=out")]
    [InlineData("--output out", "output=out")]
    // The adjacency exception, which is why `-ovalue` works.
    [InlineData("-oout", "output=out")]
    // GNU spells the long form's attached value with `=`; the short form has no such rule, so the
    // equals sign is part of the value rather than a separator.
    [InlineData("--output=out", "output=out")]
    [InlineData("-o=out", "output==out")]
    // An attached value may be empty: the user said something, and reading the next argument
    // instead would be a surprising way to help.
    [InlineData("--output=", "output=")]
    public void Guideline06_AnOptionAndItsValueAreSeparateArgumentsOrAdjacent(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>
    /// Guideline 8: "When multiple option-arguments are specified to follow a single option, they
    /// should be presented as a single argument, using commas... or blanks... to separate them."
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    /// <remarks>
    /// A single argument is accepted, as the rule asks, and arrives as one value: splitting it is
    /// binding's business, not the parser's. Successive arguments are also accepted, which is the
    /// deviation recorded in <see cref="SuccessiveArgumentsMayAlsoCarryMultipleValues"/>.
    /// </remarks>
    [Theory]
    [InlineData("--exclude a,b", @"exclude=a\,b")]
    [InlineData("--exclude a", "exclude=a")]
    public void Guideline08_MultipleValuesMayArriveAsOneArgument(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>
    /// Guideline 9: "All options should precede operands on the command line."
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    /// <remarks>
    /// Honoured in the sense that the conforming order always works. Interleaving is also accepted
    /// by default, as GNU permutes; see <see cref="Gnu_OptionsAndOperandsMayBeInterleaved"/> and
    /// <see cref="PosixlyCorrect_TheFirstOperandEndsOptionParsing"/>.
    /// </remarks>
    [Theory]
    [InlineData("-v -o out a b", "verbose output=out <file>=a,b")]
    [InlineData("-v a", "verbose <file>=a")]
    public void Guideline09_OptionsMayPrecedeOperands(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>
    /// Guideline 10: "The first <c>--</c> argument that is not an option-argument should be
    /// accepted as a delimiter indicating the end of options. Any following arguments should be
    /// treated as operands, even if they begin with the '-' character."
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    /// <remarks>
    /// Post-separator operands are bound to the positional arguments as the rule requires — this
    /// is what lets <c>rm -- -rf</c> delete a file named <c>-rf</c> — and are additionally carried
    /// verbatim in <c>UnparsedTokens</c>, rendered here as <c>tail=</c>, for a command that
    /// forwards its tail to another tool.
    /// </remarks>
    [Theory]
    [InlineData("-v -- -x -y", "verbose <file>=-x,-y tail=-x,-y")]
    [InlineData("-- -rf", "<file>=-rf tail=-rf")]
    // Only the first one is a delimiter; a second `--` is an ordinary operand.
    [InlineData("-- -- x", "<file>=--,x tail=--,x")]
    // The separator is not itself an operand, so a line that is only a separator has none.
    [InlineData("--", "")]
    // `--` after an option that wants a value is that value, not a delimiter.
    [InlineData("-o -- x", "output=-- <file>=x")]
    public void Guideline10_TheFirstDoubleDashEndsOptionParsing(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>
    /// Guideline 11: "The order of different options relative to one another should not matter."
    /// </summary>
    /// <param name="first">One spelling.</param>
    /// <param name="second">The same line with the options reordered.</param>
    /// <remarks>
    /// Compared as unordered sets of parts, because the result deliberately preserves the order
    /// the options were given in — that order is information a renderer or a diagnostic may use,
    /// while the meaning must not depend on it.
    /// </remarks>
    [Theory]
    [InlineData("-v -o out", "-o out -v")]
    [InlineData("-v -q -1", "-1 -v -q")]
    [InlineData("--color -v a", "-v --color a")]
    public void Guideline11_TheOrderOfDifferentOptionsDoesNotMatter(string first, string second)
        => Assert.Equal(Unordered(Parse(first)), Unordered(Parse(second)));

    /// <summary>
    /// Guideline 12: "The order of operands may matter and position-related interpretations should
    /// be determined on a utility-specific basis."
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    [Theory]
    [InlineData("a b", "<source>=a <dest>=b")]
    [InlineData("b a", "<source>=b <dest>=a")]
    public void Guideline12_OperandsAreBoundByPosition(string line, string expected)
        => Assert.Equal(expected, Format(ArgumentParser.Parse(Move, Line(line))));

    /// <summary>
    /// Guideline 13: "the '-' operand should be used to mean only standard input (or standard
    /// output...) or a file named -."
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    [Theory]
    // A lone dash is an operand, never an empty bundle of options.
    [InlineData("-", "<file>=-")]
    [InlineData("- -", "<file>=-,-")]
    [InlineData("-v -", "verbose <file>=-")]
    // And it is an ordinary value where a value is expected.
    [InlineData("-o -", "output=-")]
    public void Guideline13_ALoneDashIsAnOperand(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>
    /// GNU: a long option's value is attached with <c>=</c> or given as the next argument.
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    [Theory]
    [InlineData("--jobs 4", "jobs=4")]
    [InlineData("--jobs=4", "jobs=4")]
    // As in GNU getopt, a required value takes the next argument whatever it looks like: losing
    // the option silently would be worse than a type error about a value the user can see.
    [InlineData("--output --jobs 4", "output=--jobs <file>=4")]
    [InlineData("--jobs", "jobs RCL1005(jobs)")]
    public void Gnu_ALongOptionTakesItsValueAttachedOrFollowing(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>
    /// GNU: a long option may be abbreviated to any unambiguous prefix, and an exact match is
    /// never ambiguous even when it is a prefix of a longer name.
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    [Theory]
    [InlineData("--out=x", "output=x")]
    [InlineData("--verb", "verbose")]
    // `--color` is exact, so the existence of `--colorize` does not make it ambiguous. Without
    // this rule, adding a longer option would break every line that used the shorter one.
    [InlineData("--color", "color")]
    [InlineData("--colorize", "colorize")]
    // A genuine prefix of two names is refused with the candidates rather than guessed.
    [InlineData("--colo", "RCL1003(colo)")]
    [InlineData("--o", "RCL1003(o)")]
    [InlineData("--nope", "RCL1002(nope)")]
    public void Gnu_AnUnambiguousAbbreviationResolves(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>
    /// GNU: a negatable flag also answers to its <c>no-</c> form, and the last occurrence decides.
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    [Theory]
    [InlineData("--no-color", "no-color")]
    // Any other rule would make an alias or a preset that turns a flag on impossible to override.
    [InlineData("--color --no-color", "no-color*2")]
    [InlineData("--no-color --color", "color*2")]
    // A `no-` form takes no value, whatever the option itself accepts.
    [InlineData("--no-color=1", "RCL1012(color)")]
    public void Gnu_ANegatableFlagAnswersToItsNoForm(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>
    /// GNU: options and operands may be interleaved, the option permutation that
    /// <c>POSIXLY_CORRECT</c> disables.
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    [Theory]
    [InlineData("a -v b", "verbose <file>=a,b")]
    [InlineData("a -o out b", "output=out <file>=a,b")]
    public void Gnu_OptionsAndOperandsMayBeInterleaved(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>
    /// Guideline 9, strictly: with <see cref="ParserOptions.PosixlyCorrect"/> the first operand
    /// ends option parsing, as <c>POSIXLY_CORRECT</c> does for GNU utilities.
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    /// <remarks>
    /// The environment variable itself is read by the application, not here: the parser is a pure
    /// function, and an option set from an environment read inside it could not be tested as one.
    /// </remarks>
    [Theory]
    [InlineData("a -v b", "<file>=a,-v,b")]
    [InlineData("-v a -o out", "verbose <file>=a,-o,out")]
    // The conforming order is unaffected, which is the whole point of the setting.
    [InlineData("-v -o out a", "verbose output=out <file>=a")]
    public void PosixlyCorrect_TheFirstOperandEndsOptionParsing(string line, string expected)
        => Assert.Equal(expected, Parse(line, new ParserOptions { PosixlyCorrect = true }));

    /// <summary>
    /// Abbreviation is a GNU extension, so a host may decline it.
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    [Theory]
    [InlineData("--output=x", "output=x")]
    [InlineData("--out=x", "RCL1002(out)")]
    public void Abbreviations_CanBeRefused(string line, string expected)
        => Assert.Equal(expected, Parse(line, new ParserOptions { AllowAbbreviations = false }));

    /// <summary>
    /// Repetition accumulates by default and is refused under
    /// <see cref="ParserOptions.StrictRepeats"/>.
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    [Theory]
    [InlineData("-vvv", "verbose*3")]
    [InlineData("--output a --output b", "output*2=a,b")]
    [InlineData("--tag a --tag b", "tag*2=a,b")]
    public void Repetition_AccumulatesInTheOrderGiven(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>
    /// Repetition under the strict policy.
    /// </summary>
    /// <param name="line">The command line.</param>
    /// <param name="expected">The expected parse.</param>
    [Theory]
    [InlineData("--output a --output b", "output*2=a,b RCL1011(output)")]
    // An option declared repeatable is never strict: the declaration is the permission.
    [InlineData("--tag a --tag b", "tag*2=a,b")]
    public void StrictRepeats_RefusesASecondOccurrence(string line, string expected)
        => Assert.Equal(expected, Parse(line, new ParserOptions { StrictRepeats = true }));

    /// <summary>
    /// Guidelines 1 and 2 — "Utility names should be between two and nine characters" and should
    /// "include lowercase letters... and digit characters only" — are not enforced.
    /// </summary>
    /// <remarks>
    /// Hyphenated, longer names are what every modern utility uses, GNU included, and refusing
    /// them would make the framework unusable for the tools it is meant to build.
    /// </remarks>
    [Fact]
    public void CommandNamesMayBeLongerThanNineCharactersAndHyphenated()
        => Assert.True(DescriptorValidator.Validate(
            CommandBuilder.Create("host.build-image", "build-image").Build()).IsValid);

    /// <summary>
    /// Guideline 3 reserves <c>-W</c> for vendor options; this framework does not.
    /// </summary>
    /// <remarks>
    /// Reserving one letter of the alphabet from every command's author, in a framework whose
    /// commands come from plugins that never met each other, would buy nothing: there is no vendor
    /// here to reserve it for.
    /// </remarks>
    [Fact]
    public void TheWOptionIsNotReserved() => Assert.Equal("vendor=x", Parse("-W x"));

    /// <summary>
    /// Guideline 7 — "Option-arguments should not be optional" — is deviated from deliberately.
    /// </summary>
    /// <remarks>
    /// <c>--pager[=WHEN]</c> is an established shape that users expect. The hazard the rule guards
    /// against is removed instead of the feature: an optional value must be attached, so the value
    /// can never be confused with the next argument, and <c>--pager build</c> keeps meaning the
    /// build command.
    /// </remarks>
    [Theory]
    [InlineData("--pager=always", "pager=always")]
    [InlineData("--pager", "pager")]
    [InlineData("--pager always", "pager <file>=always")]
    public void OptionValuesMayBeOptionalIfAttached(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    /// <summary>
    /// Guideline 8 asks for one argument; successive arguments are accepted as well.
    /// </summary>
    /// <remarks>
    /// Bounded by the rule that collection stops at the first argument that looks like an option,
    /// so a multi-value option cannot swallow the rest of the line.
    /// </remarks>
    [Theory]
    [InlineData("--exclude a b", "exclude=a,b")]
    [InlineData("--exclude a b -v", "exclude=a,b verbose")]
    [InlineData("--exclude a b -- c", "exclude=a,b <file>=c tail=c")]
    public void SuccessiveArgumentsMayAlsoCarryMultipleValues(string line, string expected)
        => Assert.Equal(expected, Parse(line));

    private static string Parse(string line, ParserOptions? options = null)
        => Format(ArgumentParser.Parse(Util, Line(line), options));

    /// <summary>
    /// Splits a case's command line into arguments.
    /// </summary>
    /// <param name="line">The line, with arguments separated by single spaces.</param>
    /// <returns>The arguments.</returns>
    /// <remarks>
    /// Not a shell: there is no quoting, so no argument can contain a space. <c>''</c> stands for
    /// an empty argument, which a shell can produce and which therefore has to be expressible.
    /// </remarks>
    private static string[] Line(string line)
    {
        if (line.Length == 0)
        {
            return [];
        }

        var arguments = line.Split(' ');

        for (var index = 0; index < arguments.Length; index++)
        {
            if (string.Equals(arguments[index], "''", StringComparison.Ordinal))
            {
                arguments[index] = string.Empty;
            }
        }

        return arguments;
    }

    /// <summary>
    /// Renders a parse result as one line, so that a case can state its expectation as a string.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <returns>The rendering, empty when the line meant nothing.</returns>
    /// <remarks>
    /// <para>
    /// A formatter, never a parser: the expectations are data, and giving them a syntax that had
    /// to be interpreted would mean testing the interpreter too. The forms are
    /// <c>option</c>, <c>option*N</c> for N occurrences, <c>option=v1,v2</c>, <c>no-option</c> when
    /// the winning occurrence was negated, <c>&lt;argument&gt;=v1,v2</c>, <c>tail=</c> for the
    /// tokens carried past <c>--</c>, and <c>RCL1005(target)</c> for a diagnostic.
    /// </para>
    /// <para>
    /// The occurrence count goes before the <c>=</c> so that <c>tag*2=a,b</c> cannot be misread,
    /// and a comma inside a single value is escaped, so that one value <c>a,b</c> is distinguishable
    /// from two values <c>a</c> and <c>b</c> — the difference Guideline 8 turns on.
    /// </para>
    /// </remarks>
    private static string Format(ParseResult result)
    {
        var parts = new List<string>();

        foreach (var option in result.Options)
        {
            var name = option.IsNegated ? "no-" + option.Name : option.Name;
            var count = option.Count > 1 ? $"*{option.Count}" : string.Empty;
            var values = option.Values.IsEmpty ? string.Empty : "=" + Values(option.Values);

            parts.Add(name + count + values);
        }

        foreach (var argument in result.Arguments)
        {
            parts.Add($"<{argument.Name}>={Values(argument.Values)}");
        }

        if (!result.UnparsedTokens.IsEmpty)
        {
            parts.Add("tail=" + string.Join(',', result.UnparsedTokens.Select(Escape)));
        }

        foreach (var diagnostic in result.Diagnostics)
        {
            parts.Add(diagnostic.Target is null ? diagnostic.Code : $"{diagnostic.Code}({diagnostic.Target})");
        }

        return string.Join(' ', parts);
    }

    private static string Values(ImmutableArray<ParsedValue> values)
        => string.Join(',', values.Select(value => Escape(value.Text)));

    private static string Escape(string text) => text.Replace(",", @"\,", StringComparison.Ordinal);

    private static string Unordered(string rendering)
        => string.Join(' ', rendering.Split(' ').Order(StringComparer.Ordinal));
}
