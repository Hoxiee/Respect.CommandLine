using System.Collections.Immutable;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers how one command line is read against one command.
/// </summary>
/// <remarks>
/// <para>
/// These are the behavioural tests — what a user typing this gets. The clause-by-clause POSIX and
/// GNU rules live in the conformance suite, where each case cites the rule it pins; the split
/// exists so that a rule can be traced to a test and a test can be traced to a rule.
/// </para>
/// <para>
/// Every assertion here goes through the public surface. The parser is a pure function, so there
/// is nothing to arrange beyond a descriptor and a string array, and nothing to verify beyond what
/// it returned — which is the property that makes the same code reusable for shell completion.
/// </para>
/// </remarks>
public sealed class ArgumentParserTests
{
    [Fact]
    public void ALongOptionTakesTheFollowingArgument()
    {
        var result = Parse("--output", "out");

        Assert.Equal("out", Value(result, "output"));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void ALongOptionTakesAnAttachedValue()
    {
        var result = Parse("--output=out");

        Assert.Equal("out", Value(result, "output"));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void AnAttachedEmptyValueIsAValue()
    {
        // `--output=` said something, so it is an empty value rather than a missing one. Reading
        // the next argument instead would silently turn a bad shell variable into a wrong result.
        var result = Parse("--output=", "target");

        Assert.Equal(string.Empty, Value(result, "output"));
        Assert.Equal("target", Value(result, "target"));
    }

    [Fact]
    public void AShortOptionTakesTheFollowingArgument()
    {
        Assert.Equal("out", Value(Parse("-o", "out"), "output"));
    }

    [Fact]
    public void AShortOptionTakesTheRestOfItsCluster()
    {
        Assert.Equal("out", Value(Parse("-oout"), "output"));
    }

    [Fact]
    public void AnEqualsSignAfterAShortOptionIsPartOfTheValue()
    {
        // getopt behaviour, and the reason `-o=out` is a well-known way to create a file named
        // `=out`. Special-casing it here would make this parser disagree with every C utility.
        Assert.Equal("=out", Value(Parse("-o=out"), "output"));
    }

    [Fact]
    public void AnAstralShortOptionIsReportedAsAWholeScalar()
    {
        var result = Parse("-😀");

        var diagnostic = Only(result);

        Assert.Equal("😀", diagnostic.Target);
        Assert.Contains("😀", diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain('\uFFFD', diagnostic.Message);
    }

    [Fact]
    public void ShortFlagsBundle()
    {
        var result = Parse("-vq");

        Assert.True(result.WasSpecified("verbose"));
        Assert.True(result.WasSpecified("quiet"));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void ABundleEndsAtTheOptionThatTakesAValue()
    {
        var result = Parse("-vj4");

        Assert.True(result.WasSpecified("verbose"));
        Assert.Equal("4", Value(result, "jobs"));
    }

    [Fact]
    public void ABundlesLastLetterCanTakeTheFollowingArgument()
    {
        var result = Parse("-vj", "4");

        Assert.True(result.WasSpecified("verbose"));
        Assert.Equal("4", Value(result, "jobs"));
    }

    [Fact]
    public void AttachingAValueToAFlagIsReported()
    {
        var result = Parse("--verbose=1");

        Assert.Equal(DiagnosticCodes.UnexpectedOptionValue, Only(result).Code);
        Assert.False(result.WasSpecified("verbose"));
    }

    [Fact]
    public void AMissingValueIsReportedAndTheOptionStillCounts()
    {
        var result = Parse("--output");

        Assert.Equal(DiagnosticCodes.MissingOptionValue, Only(result).Code);

        // Recorded even though it is broken: a later stage asking "did the user mention this?"
        // should not be told no just because they mentioned it wrongly.
        Assert.True(result.WasSpecified("output"));
        Assert.True(result.TryGetOption("output", out var output));
        Assert.Empty(output.Values);
    }

    [Fact]
    public void AValueThatLooksLikeAnOptionIsStillTaken()
    {
        // GNU getopt takes the next argument for a required value whatever it looks like. The
        // alternative is losing both the value and the option to a typo nobody can see.
        var result = Parse("--output", "--verbose");

        Assert.Equal("--verbose", Value(result, "output"));
        Assert.False(result.WasSpecified("verbose"));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void AnOptionalValueMustBeAttached()
    {
        var result = Parse("--pager", "always");

        Assert.True(result.TryGetOption("pager", out var pager));
        Assert.Empty(pager.Values);

        // `always` stays an operand, because `--pager build` has to keep meaning the build command.
        Assert.Equal("always", Value(result, "target"));
    }

    [Fact]
    public void AnOptionalValueIsTakenWhenAttached()
    {
        Assert.Equal("always", Value(Parse("--pager=always"), "pager"));
        Assert.Equal("always", Value(Parse("-palways"), "pager"));
    }

    [Fact]
    public void AnUnknownLongOptionIsReportedWithSuggestions()
    {
        var result = Parse("--ouput=x");
        var diagnostic = Only(result);

        Assert.Equal(DiagnosticCodes.UnknownOption, diagnostic.Code);
        Assert.Equal("ouput", diagnostic.Target);
        Assert.Equal(0, diagnostic.TokenIndex);
        Assert.Contains("--output", diagnostic.Suggestions);
    }

    [Fact]
    public void AnUnknownShortOptionIsReported()
    {
        var diagnostic = Only(Parse("-z"));

        Assert.Equal(DiagnosticCodes.UnknownOption, diagnostic.Code);
        Assert.Equal("z", diagnostic.Target);
    }

    [Fact]
    public void TheRestOfAClusterAfterAnUnknownLetterIsAbandoned()
    {
        var result = Parse("-zv");

        // One complaint, not two: without knowing whether `-z` took a value, `v` cannot be read
        // honestly, and guessing would turn one mistake into a pile of them.
        Assert.Equal(DiagnosticCodes.UnknownOption, Only(result).Code);
        Assert.False(result.WasSpecified("verbose"));
    }

    [Fact]
    public void AnUnambiguousAbbreviationResolves()
    {
        var result = Parse("--outp=x");

        Assert.Equal("x", Value(result, "output"));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void AnAmbiguousAbbreviationIsReportedWithCandidates()
    {
        var diagnostic = Only(Parse("--o"));

        Assert.Equal(DiagnosticCodes.AmbiguousOption, diagnostic.Code);
        Assert.Equal("--output --overwrite", string.Join(' ', diagnostic.Suggestions));
    }

    [Fact]
    public void AbbreviationsCanBeRefused()
    {
        var options = new ParserOptions { AllowAbbreviations = false };
        var result = ArgumentParser.Parse(Command(), ["--outp=x"], options);

        Assert.Equal(DiagnosticCodes.UnknownOption, Only(result).Code);
    }

    [Fact]
    public void SeveralSpellingsOfOneOptionAreNotAmbiguous()
    {
        // `--colour` aliases `--color`, so `--colo` means exactly one thing. Refusing it would be
        // pedantry about an ambiguity that does not exist.
        var result = Parse("--colo");

        Assert.True(result.WasSpecified("color"));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void TheNegatedFormIsRecordedAsNegated()
    {
        var result = Parse("--no-color");

        Assert.True(result.TryGetOption("color", out var color));
        Assert.True(color.IsNegated);
        Assert.Equal("--no-color", color.Last.Text);
    }

    [Fact]
    public void TheLastOccurrenceWins()
    {
        // What makes `alias ls='ls --color=never'` overridable. Any other rule breaks every alias
        // anybody has ever written.
        Assert.True(Parse("--no-color", "--color").TryGetOption("color", out var on));
        Assert.False(on.IsNegated);

        Assert.True(Parse("--color", "--no-color").TryGetOption("color", out var off));
        Assert.True(off.IsNegated);
    }

    [Fact]
    public void OccurrencesAreCounted()
    {
        var result = Parse("-vvv");

        Assert.True(result.TryGetOption("verbose", out var verbose));
        Assert.Equal(3, verbose.Count);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void RepeatedValuesAccumulateInOrder()
    {
        var result = Parse("--tag", "a", "--tag", "b");

        Assert.True(result.TryGetOption("tag", out var tag));
        Assert.Equal("a b", Join(tag.Values));
        Assert.Equal(2, tag.Count);
    }

    [Fact]
    public void RepeatingUnderTheStrictPolicyIsReported()
    {
        var options = new ParserOptions { StrictRepeats = true };
        var result = ArgumentParser.Parse(Command(), ["--output", "a", "--output", "b"], options);

        Assert.Equal(DiagnosticCodes.RepeatedOption, Only(result).Code);

        // The second occurrence is what is complained about, not the first.
        Assert.Equal(2, Only(result).TokenIndex);
    }

    [Fact]
    public void RepeatingARepeatableOptionIsNeverStrict()
    {
        var options = new ParserOptions { StrictRepeats = true };
        var result = ArgumentParser.Parse(Command(), ["--tag", "a", "--tag", "b"], options);

        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void AMultiValueOptionTakesUntilTheNextOption()
    {
        var result = Parse("--files", "a", "b", "--verbose");

        Assert.True(result.TryGetOption("files", out var files));
        Assert.Equal("a b", Join(files.Values));
        Assert.True(result.WasSpecified("verbose"));
    }

    [Fact]
    public void AMultiValueOptionStopsAtItsMaximum()
    {
        var result = Parse("--pair", "a", "b", "c");

        Assert.True(result.TryGetOption("pair", out var pair));
        Assert.Equal("a b", Join(pair.Values));

        // The third is not the option's, so it belongs to the operands.
        Assert.Equal("c", Value(result, "target"));
    }

    [Fact]
    public void AMultiValueOptionBelowItsMinimumIsAUsageError()
    {
        var result = Parse("--pair", "a");

        var diagnostic = Only(result);

        Assert.Equal(DiagnosticCodes.MissingOptionValue, diagnostic.Code);
        Assert.Contains("at least 2 values", diagnostic.Message, StringComparison.Ordinal);
        Assert.True(result.TryGetOption("pair", out var pair));
        Assert.Equal("a", Join(pair.Values));
    }

    [Fact]
    public void AnAttachedValueBelowItsMinimumIsAUsageError()
    {
        var result = Parse("--pair=a");

        Assert.Equal(DiagnosticCodes.MissingOptionValue, Only(result).Code);
    }

    [Fact]
    public void AnAttachedValueDoesNotDrawInMore()
    {
        // `=` is the user saying "this is the value". Taking more after it would make
        // `--files=a b` mean something different from what it looks like.
        var result = Parse("--files=a", "b");

        Assert.Equal("a", Value(result, "files"));
        Assert.Equal("b", Value(result, "target"));
    }

    [Fact]
    public void OperandsGoToThePositionalArgumentsInOrder()
    {
        var result = Parse("one", "two", "three");

        Assert.Equal("one", Value(result, "target"));
        Assert.True(result.TryGetArgument("extra", out var extra));
        Assert.Equal("two three", Join(extra.Values));
    }

    [Fact]
    public void OptionsAndOperandsMayBeInterleaved()
    {
        // GNU permutation, which is what users of git, docker and dotnet already expect.
        var result = Parse("one", "--verbose", "two");

        Assert.True(result.WasSpecified("verbose"));
        Assert.Equal("one", Value(result, "target"));
        Assert.Equal("two", Join(Argument(result, "extra")));
    }

    [Fact]
    public void ThePosixlyCorrectPolicyStopsAtTheFirstOperand()
    {
        var options = new ParserOptions { PosixlyCorrect = true };
        var result = ArgumentParser.Parse(Command(), ["one", "--verbose", "-j4"], options);

        Assert.False(result.WasSpecified("verbose"));
        Assert.False(result.WasSpecified("jobs"));
        Assert.Equal("one", Value(result, "target"));
        Assert.Equal("--verbose -j4", Join(Argument(result, "extra")));
    }

    [Fact]
    public void TheSeparatorEndsOptionParsing()
    {
        var result = Parse("--", "--verbose", "-j4");

        Assert.False(result.WasSpecified("verbose"));
        Assert.Equal("--verbose", Value(result, "target"));
        Assert.Equal("--verbose -j4", string.Join(' ', result.UnparsedTokens));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void ASecondSeparatorIsAnOperand()
    {
        var result = Parse("--", "--", "x");

        Assert.Equal("--", Value(result, "target"));
        Assert.Equal("-- x", string.Join(' ', result.UnparsedTokens));
    }

    [Fact]
    public void ALoneDashIsAnOperand()
    {
        // The long-standing convention for standard input, and it is not an option however much
        // it looks like one.
        var result = Parse("-");

        Assert.Equal("-", Value(result, "target"));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void AnEmptyArgumentIsAnOperand()
    {
        var result = Parse(string.Empty);

        Assert.Equal(string.Empty, Value(result, "target"));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void MissingRequiredArgumentIsReported()
    {
        var command = CommandBuilder.Create("host.copy", "copy")
            .Argument("source", argument => argument.Required())
            .Argument("destination", argument => argument.Required())
            .Build();

        var result = ArgumentParser.Parse(command, ["only-one"]);
        var diagnostic = Only(result);

        Assert.Equal(DiagnosticCodes.MissingRequiredArgument, diagnostic.Code);
        Assert.Equal("destination", diagnostic.Target);

        // The one that was supplied still landed where it belongs, so help can say what is missing
        // rather than only that something is.
        Assert.Equal("only-one", Value(result, "source"));
    }

    [Fact]
    public void TooManyOperandsAreReported()
    {
        var command = CommandBuilder.Create("host.now", "now").Build();
        var diagnostic = Only(ArgumentParser.Parse(command, ["a", "b"]));

        Assert.Equal(DiagnosticCodes.TooManyArguments, diagnostic.Code);
        Assert.Equal(0, diagnostic.TokenIndex);
        Assert.Contains("1 more", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OperandsAfterTheSeparatorAreNotTooMany()
    {
        // The separator is the user saying the tail is not this command's business. A command that
        // forwards it to another tool needs it carried, not rejected.
        var command = CommandBuilder.Create("host.run", "run").Build();
        var result = ArgumentParser.Parse(command, ["--", "--flag-for-something-else"]);

        Assert.Empty(result.Diagnostics);
        Assert.Equal("--flag-for-something-else", Assert.Single(result.UnparsedTokens));
    }

    [Fact]
    public void ExcessBeforeTheSeparatorIsStillReported()
    {
        var command = CommandBuilder.Create("host.run", "run").Build();
        var result = ArgumentParser.Parse(command, ["stray", "--", "forwarded"]);

        Assert.Equal(DiagnosticCodes.TooManyArguments, Only(result).Code);
        Assert.Contains("stray", Only(result).Message, StringComparison.Ordinal);
        Assert.Equal("forwarded", Assert.Single(result.UnparsedTokens));
    }

    [Fact]
    public void AStrayTokenOnAGroupIsAMistypedSubcommand()
    {
        // `device` dispatches and takes no operands, so `lst` cannot be an argument at all — it is
        // a subcommand name that missed. Reporting it as a surplus argument would answer a question
        // nobody asked and lose the one thing that helps: the list of names that were close.
        var command = CommandBuilder.Create("host.device", "device")
            .Subcommand("host.device.list", "list")
            .Subcommand("host.device.pair", "pair")
            .Build();

        var diagnostic = Only(ArgumentParser.Parse(command, ["lst"]));

        Assert.Equal(DiagnosticCodes.UnknownCommand, diagnostic.Code);
        Assert.Equal("lst", diagnostic.Target);
        Assert.Equal(0, diagnostic.TokenIndex);
        Assert.Contains("device", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal("list", Assert.Single(diagnostic.Suggestions));
    }

    [Fact]
    public void AMistypedSubcommandIsOneMistakeHoweverManyTokensFollowIt()
    {
        // `dm 50` is one wrong name and its argument, not two surplus operands: counting them would
        // tell the user they typed too much when they typed too little.
        var command = CommandBuilder.Create("host.glow", "glow")
            .Subcommand("host.glow.dim", "dim")
            .Build();

        var diagnostic = Only(ArgumentParser.Parse(command, ["dm", "50"]));

        Assert.Equal(DiagnosticCodes.UnknownCommand, diagnostic.Code);
        Assert.DoesNotContain("more", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal("dim", Assert.Single(diagnostic.Suggestions));
    }

    [Fact]
    public void AMistypedSubcommandWithNothingNearbyStillNamesTheMiss()
    {
        var command = CommandBuilder.Create("host.device", "device")
            .Subcommand("host.device.list", "list")
            .Build();

        var diagnostic = Only(ArgumentParser.Parse(command, ["qqqqqq"]));

        // No candidate is close enough to guess at, which changes what can be offered and not what
        // went wrong.
        Assert.Equal(DiagnosticCodes.UnknownCommand, diagnostic.Code);
        Assert.Empty(diagnostic.Suggestions);
    }

    [Fact]
    public void AHiddenSubcommandIsNotSuggested()
    {
        var command = CommandBuilder.Create("host.device", "device")
            .Subcommand("host.device.list", "list", subcommand => subcommand.Hidden())
            .Build();

        Assert.Empty(Only(ArgumentParser.Parse(command, ["lst"])).Suggestions);
    }

    [Fact]
    public void AGroupThatDeclaresAnOperandStillTakesOne()
    {
        // The shape only arises through mounting — a descriptor declaring both is refused at
        // registration — and when it does, the token is a value the command asked for. Guessing
        // "subcommand" here would reject `exec ls`, which is the whole reason the router stopped
        // walking at `exec` in the first place.
        var command = CommandBuilder.Create("host.exec", "exec")
            .Argument("program", argument => argument.Required())
            .Subcommand("host.exec.list", "list")
            .Build();

        var result = ArgumentParser.Parse(command, ["ls"]);

        Assert.Empty(result.Diagnostics);
        Assert.Equal("ls", Value(result, "program"));
    }

    [Fact]
    public void ASurplusOperandOnAGroupsChildIsStillTooMany()
    {
        // The leaf has nothing to dispatch to, so a token it cannot bind really is one too many.
        var command = CommandBuilder.Create("host.device.list", "list")
            .Argument("filter", argument => argument.Optional())
            .Build();

        Assert.Equal(DiagnosticCodes.TooManyArguments, Only(ArgumentParser.Parse(command, ["a", "b"])).Code);
    }

    [Fact]
    public void AVariadicArgumentLeavesRoomForALaterRequiredOne()
    {
        // The validator refuses this shape — a variadic argument must come last — so this is about
        // the parser not producing nonsense for a descriptor that reached it anyway. Distribution
        // reserves what later arguments require before being greedy.
        var command = new CommandDescriptor
        {
            Id = new CommandId("host.move"),
            Name = "move",
            Arguments =
            [
                new ArgumentDescriptor { Name = "sources", Arity = Arity.OneOrMore },
                new ArgumentDescriptor { Name = "destination", Arity = Arity.ExactlyOne },
            ],
        };

        var result = ArgumentParser.Parse(command, ["a", "b", "dest"]);

        Assert.Equal("a b", Join(Argument(result, "sources")));
        Assert.Equal("dest", Value(result, "destination"));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void GlobalOptionsAreAcceptedByACommandThatNeverHeardOfThem()
    {
        // A plugin's command accepts the host's `--json` without knowing it exists. The same
        // reason the model carries no reference to the application hosting it.
        var options = new ParserOptions
        {
            GlobalOptions = [new OptionDescriptor { Name = "json" }],
        };

        var result = ArgumentParser.Parse(Command(), ["--json"], options);

        Assert.True(result.WasSpecified("json"));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void HasErrorsFollowsTheDiagnostics()
    {
        Assert.False(Parse("--verbose").HasErrors);
        Assert.True(Parse("-z").HasErrors);
    }

    [Fact]
    public void TokenIndicesSurviveRouting()
    {
        // Diagnostics point at the argument the user typed, not at a position in whatever is left
        // after the command name was stripped, or the renderer underlines the wrong word.
        var tokens = ImmutableArray.Create(new InputToken(3, "-z"));
        var result = ArgumentParser.Parse(CommandSyntax.Create(Command()), tokens);

        Assert.Equal(3, Only(result).TokenIndex);
    }

    [Fact]
    public void NonsenseInputIsRefusedRatherThanCrashing()
    {
        Assert.Throws<ArgumentNullException>(() => ArgumentParser.Parse(null!, ["x"]));
        Assert.Throws<ArgumentNullException>(() => ArgumentParser.Parse(Command(), null!));
        Assert.Throws<ArgumentNullException>(() => ArgumentParser.Parse((CommandSyntax)null!, []));

        // A null element is read as empty text: an argument array is not the parser's to validate,
        // and throwing on one would turn a caller's mistake into an unhandled exception.
        var result = ArgumentParser.Parse(Command(), [null!]);

        Assert.Equal(string.Empty, Value(result, "target"));
        Assert.False(result.TryGetOption(null!, out _));
        Assert.False(result.TryGetArgument(null!, out _));
        Assert.False(result.WasSpecified("absent"));
    }

    /// <summary>
    /// The command everything here is parsed against.
    /// </summary>
    /// <returns>The descriptor.</returns>
    /// <remarks>
    /// One descriptor covering every arity rather than one per test: the interesting cases are
    /// interactions between them, such as an abbreviation that becomes ambiguous only because
    /// another option exists.
    /// </remarks>
    private static CommandDescriptor Command()
        => CommandBuilder.Create("host.build", "build")
            .Flag("verbose", 'v')
            .Flag("quiet", 'q')
            .Option("output", option => option.Short('o').Takes(ValueTypeRef.Path))
            .Option("overwrite", option => option.WithArity(Arity.Zero))
            .Option("jobs", option => option.Short('j').Takes(ValueTypeRef.Int32))
            .Option("pager", option => option.Short('p').TakesOptional(ValueTypeRef.String))
            .Option("color", option => option.Alias("colour").Negatable())
            .Option("tag", option => option.Takes(ValueTypeRef.String).Repeatable())
            .Option("files", option => option.TakesMany(ValueTypeRef.Path))
            .Option("pair", option => option.TakesMany(ValueTypeRef.String, 2, 2))
            .Argument("target", argument => argument.Optional())
            .Argument("extra", argument => argument.Many(0))
            .Build();

    private static ParseResult Parse(params string[] arguments) => ArgumentParser.Parse(Command(), arguments);

    private static Diagnostic Only(ParseResult result) => Assert.Single(result.Diagnostics);

    private static string? Value(ParseResult result, string name)
    {
        if (result.TryGetOption(name, out var option))
        {
            return option.Values.IsEmpty ? null : option.Values[0].Text;
        }

        return result.TryGetArgument(name, out var argument) ? argument.Values[0].Text : null;
    }

    private static ImmutableArray<ParsedValue> Argument(ParseResult result, string name)
        => result.TryGetArgument(name, out var argument) ? argument.Values : [];

    /// <summary>
    /// Joins values into one string.
    /// </summary>
    /// <param name="values">The values.</param>
    /// <returns>The texts, space separated.</returns>
    /// <remarks>
    /// Comparing joined text rather than the arrays themselves, because
    /// <c>Assert.Equal(expected, immutableArray)</c> can bind to the two-argument overload and
    /// compare <see cref="ImmutableArray{T}"/> by its underlying reference, which passes and fails
    /// for reasons that have nothing to do with the values.
    /// </remarks>
    private static string Join(ImmutableArray<ParsedValue> values)
        => string.Join(' ', values.Select(value => value.Text));
}
