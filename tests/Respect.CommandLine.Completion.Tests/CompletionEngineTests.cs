using System.Collections.Immutable;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers what the engine offers for a given half-typed line.
/// </summary>
/// <remarks>
/// The engine is a pure function of a catalog and some words, so every test here is one call and
/// one assertion about what came back — no shell, no process, no files. That is the property the
/// design was chosen for, and these tests are what would notice if it were lost.
/// </remarks>
public sealed class CompletionEngineTests
{
    [Fact]
    public async Task AnEmptyLineOffersTheRootCommands()
    {
        var items = await Values("app ");

        Assert.Equal(["account", "build"], items);
    }

    [Fact]
    public async Task ThePrefixNarrowsTheSubcommands()
    {
        Assert.Equal(["add", "list"], await Values("app account "));
        Assert.Equal(["add"], await Values("app account a"));
        Assert.Empty(await Values("app account z"));
    }

    [Fact]
    public async Task ASubcommandCarriesItsSummary()
    {
        var result = await Complete("app account ");
        var add = Assert.Single(result.Items, item => item.Value == "add");

        Assert.Equal("Add an account.", add.Summary);
        Assert.Equal(CompletionItemKind.Command, add.Kind);
    }

    [Fact]
    public async Task ADeprecatedCommandSaysSo()
    {
        var result = await Complete("app account ");
        var list = Assert.Single(result.Items, item => item.Value == "list");

        Assert.Equal("List accounts. (deprecated)", list.Summary);
    }

    [Fact]
    public async Task AHiddenCommandIsOfferedOnlyWhenAskedFor()
    {
        Assert.DoesNotContain("secret", await Values("app "));

        var request = await Request("app ");
        var result = CompletionEngine.Complete(request with { IncludeHidden = true });

        Assert.Contains("secret", result.Items.Select(item => item.Value));
    }

    [Fact]
    public async Task OptionsAreNotOfferedUntilADashIsTyped()
    {
        // `app build <Tab>' should show what build does, not a wall of dashes. The options are one
        // keystroke away for anybody who wants them.
        var items = await Values("app build ");

        Assert.DoesNotContain(items, item => item.StartsWith('-'));
    }

    [Fact]
    public async Task ADoubleDashOffersLongNames()
    {
        var items = await Values("app build --");

        Assert.Contains("--output", items);
        Assert.Contains("--format", items);
        Assert.DoesNotContain("-o", items);
    }

    [Fact]
    public async Task ANegatableOptionOffersItsNegation()
    {
        var items = await Values("app build --");

        Assert.Contains("--cache", items);
        Assert.Contains("--no-cache", items);
    }

    [Fact]
    public async Task AnAliasIsNotOfferedAsASecondSpellingOfTheSameOption()
    {
        // The alias still parses; it is only left out of the menu, which exists to be scanned.
        Assert.DoesNotContain("--out", await Values("app build --"));
    }

    [Fact]
    public async Task AnOptionAlreadyGivenIsNotOfferedAgain()
    {
        Assert.DoesNotContain("--format", await Values("app build --format=json --"));
    }

    [Fact]
    public async Task ARepeatableOptionIsOfferedAgain()
    {
        Assert.Contains("--define", await Values("app build --define=A --"));
    }

    [Fact]
    public async Task AHiddenOptionIsNotOffered()
    {
        Assert.DoesNotContain("--internal", await Values("app build --"));
    }

    [Fact]
    public async Task ALoneDashOffersShortNamesAndLongOnes()
    {
        var items = await Values("app build -");

        Assert.Contains("-o", items);
        Assert.Contains("-v", items);
        Assert.Contains("--output", items);
    }

    [Fact]
    public async Task AnAttachedValueIsCompletedAndTheNameMadeCanonical()
    {
        // Completing the value of an abbreviated option also finishes the abbreviation, so one
        // keystroke leaves a line that would still parse if the abbreviation stopped being unique.
        Assert.Equal(["--format=json"], await Values("app build --form=js"));
    }

    [Fact]
    public async Task AnAttachedValueOffersEveryCandidateWhenNothingIsTypedYet()
    {
        Assert.Equal(["--format=json", "--format=text"], await Values("app build --format="));
    }

    [Fact]
    public async Task ABundleCompletesTheValueOfItsLastLetter()
    {
        // The letters already typed are kept, so accepting the candidate does not silently drop
        // the flags that came before the one taking a value.
        Assert.Equal(["-vfjson", "-vftext"], await Values("app build -vf"));
    }

    [Fact]
    public async Task ABundleOfFlagsHasNothingToComplete()
    {
        Assert.Empty(await Values("app build -v"));
    }

    [Fact]
    public async Task AnUnknownLetterInABundleStopsCompletion()
    {
        Assert.Empty(await Values("app build -vQ"));
    }

    [Fact]
    public async Task AValueRequiredByThePreviousWordWinsOverOptionNames()
    {
        Assert.Equal(["json", "text"], await Values("app build --format "));

        // The parser would read this word as the value of --format however it is spelled, so
        // offering option names here would contradict what is about to happen.
        Assert.Empty(await Values("app build --format -"));
    }

    [Fact]
    public async Task AShortOptionEndingABundleAlsoClaimsTheNextWord()
    {
        Assert.Equal(["json", "text"], await Values("app build -vf "));
    }

    [Fact]
    public async Task AnOptionalValueDoesNotClaimTheNextWord()
    {
        // `--color' without `=' leaves the next word free, so what follows is the operand. Testing
        // MaxValues instead of MinValues here is the classic way for a completion to disagree with
        // its own parser.
        Assert.Equal(["wasm", "native"], await Values("app build --color "));
    }

    [Fact]
    public async Task EverythingAfterADoubleDashIsAnOperand()
    {
        Assert.Equal(["wasm", "native"], await Values("app build -- "));
        Assert.Empty(await Values("app build -- --form"));
    }

    [Fact]
    public async Task AnOperandThatIsFullMovesToTheNextOne()
    {
        Assert.Equal(["wasm", "native"], await Values("app build "));
        Assert.Equal(["one", "two"], await Values("app build wasm "));
        Assert.Empty(await Values("app build wasm one "));
    }

    [Fact]
    public async Task AnUnknownWordStopsCompletion()
    {
        // Guessing past a word that names nothing would offer candidates for a command the user is
        // not running.
        var result = await Complete("app frobnicate ");

        Assert.Empty(result.Items);
        Assert.True(result.Directives.HasFlag(CompletionDirectives.Error));
    }

    [Fact]
    public async Task APathValueAsksTheShellForFilenames()
    {
        var result = await Complete("app build --output ");

        Assert.Empty(result.Items);
        Assert.True(result.Directives.HasFlag(CompletionDirectives.Files));
    }

    [Fact]
    public async Task AFilePatternIsPassedOn()
    {
        var result = await Complete("app build --project ");

        Assert.True(result.Directives.HasFlag(CompletionDirectives.Files));
        Assert.Equal("*.csproj", result.FilePattern);
    }

    [Fact]
    public async Task ADirectoryHintAsksForDirectoriesOnly()
    {
        var result = await Complete("app build --root ");

        Assert.True(result.Directives.HasFlag(CompletionDirectives.Directories));
        Assert.False(result.Directives.HasFlag(CompletionDirectives.Files));
    }

    [Fact]
    public async Task ABooleanValueOffersTrueAndFalse()
    {
        Assert.Equal(["--strict=true", "--strict=false"], await Values("app build --strict="));
    }

    [Fact]
    public async Task AllowedValuesWinOverAHint()
    {
        // AllowedValues is the whole truth about what is accepted; a hint that disagreed with it
        // could only mislead.
        var result = await Complete("app build --mode ");

        Assert.Equal(["fast", "slow"], result.Items.Select(item => item.Value));
        Assert.False(result.Directives.HasFlag(CompletionDirectives.Files));
    }

    [Fact]
    public async Task AllowedValuesCompleteIgnoringCase()
    {
        // The set matches the same way the binder does, so a value typed in the wrong case still
        // completes to the spelling that will be accepted.
        Assert.Equal(["json"], await Values("app build --format J"));
    }

    [Fact]
    public async Task ACustomHintReturnsTheQuestionRatherThanAnAnswer()
    {
        var result = await Complete("app build --branch ");

        Assert.Empty(result.Items);
        Assert.NotNull(result.PendingProvider);
        Assert.Equal("branches", result.PendingProvider.Provider);
        Assert.Equal("branch", result.PendingProvider.OptionName);
        Assert.Equal(["build"], result.PendingProvider.CommandPath);
    }

    [Fact]
    public async Task TheOrderTheAuthorChoseIsAlwaysKept()
    {
        // Declaration order is information: it puts the common option first. Every result says so,
        // so a shell never has to guess whether sorting is wanted.
        foreach (var line in new[] { "app ", "app build --", "app build --format=" })
        {
            Assert.True((await Complete(line)).Directives.HasFlag(CompletionDirectives.KeepOrder), line);
        }
    }

    [Fact]
    public async Task TheCommandThePathBelongsToIsReported()
    {
        Assert.Equal(["account", "add"], (await Complete("app account add ")).CommandPath);
    }

    [Fact]
    public async Task TheQuestionCarriesWhatElseIsAlreadyOnTheLine()
    {
        // The point of the whole member: completing a value can depend on a sibling one, and a
        // provider that could not see `--format json' would have to offer its entire catalogue.
        var context = await Pending("app build --format json wasm --branch ");

        Assert.Equal("json", context.GetOption("format")?.Value);
        Assert.Equal("wasm", context.GetArgument("target")?.Value);
        Assert.Null(context.GetOption("target"));
        Assert.Null(context.GetArgument("format"));
    }

    [Fact]
    public async Task AFlagArrivesPresentAndWithoutAValue()
    {
        var context = await Pending("app build -v --branch ");

        var flag = context.GetOption("verbose");

        Assert.NotNull(flag);
        Assert.Null(flag.Value);
    }

    [Fact]
    public async Task ANegatedFlagIsToldApartFromAPositiveOne()
    {
        // Presence alone would read `--no-cache' as "the cache was asked for", which is the
        // opposite of what was typed.
        Assert.True((await Pending("app build --no-cache --branch ")).GetOption("cache")?.Negated);
        Assert.False((await Pending("app build --cache --branch ")).GetOption("cache")?.Negated);
    }

    [Fact]
    public async Task EveryValueOfARepeatableOptionArrives()
    {
        var repeated = (await Pending("app build --define a --define b --branch ")).GetOption("define");

        Assert.NotNull(repeated);
        Assert.Equal(["a", "b"], repeated.Values);
        Assert.Equal("b", repeated.Value);
    }

    [Fact]
    public async Task TheOptionBeingCompletedIsNotReportedAsAlreadyOnTheLine()
    {
        // The parser holds `--branch' with no value, because the value is what is being typed.
        // Reporting that would be false, and would make `--branch ' and `--branch=' differ.
        Assert.Empty((await Pending("app build --branch ")).Values);
        Assert.Empty((await Pending("app build --branch=")).Values);

        var context = await Pending("app build --define a --branch ");

        Assert.Equal(["define"], context.Values.Select(value => value.Name));
    }

    [Fact]
    public async Task TheWordUnderTheCursorIsNotAmongTheValues()
    {
        // It is Word. Carried twice, a provider filtering on the values would filter on the very
        // prefix it was asked to complete.
        var context = await Pending("app build --define a --branch rel");

        Assert.Equal("rel", context.Word);
        Assert.DoesNotContain("rel", context.Values.SelectMany(value => value.Values));
    }

    [Fact]
    public async Task WithNothingElseTypedTheValuesAreEmptyRatherThanDefault()
    {
        // A default ImmutableArray throws on nearly every member, so a provider walking the line
        // would fail on the commonest line there is.
        var context = await Pending("app build --branch ");

        Assert.False(context.Values.IsDefault);
    }

    [Fact]
    public async Task PosixlyCorrectStopsOfferingOptionsAfterAnOperand()
    {
        var request = await Request("app build wasm --");
        var result = CompletionEngine.Complete(request with { Parser = new ParserOptions { PosixlyCorrect = true } });

        Assert.DoesNotContain(result.Items, item => item.Value == "--output");
    }

    [Fact]
    public async Task AnOptionLookingWordConsumedAsAValueIsNotTreatedAsPending()
    {
        // The parser consumes "--format" as the value of --output. Completion must not then ask
        // for format's values as though the option were waiting for one.
        var result = await Complete("app build --output --format ");

        Assert.DoesNotContain(result.Items, item => item.Value == "json");
    }

    [Fact]
    public async Task AShortOptionValueCarriesItsHeadForDirectiveCompletion()
    {
        var result = await Complete("app build -osr");

        Assert.True(result.Directives.HasFlag(CompletionDirectives.Files));
        Assert.Equal("-o", result.InsertionPrefix);
    }

    [Fact]
    public async Task AnAbbreviatedAttachedValueKeepsTheTypedHeadForDirectiveCompletion()
    {
        var result = await Complete("app build --form=js");

        // The candidate is respelled canonically for the user, but the shell still has to replace
        // the literal word the user typed; those are two different prefixes.
        Assert.Equal("--form=", result.InsertionPrefix);
        Assert.Contains("--format=json", result.Items.Select(item => item.Value));
    }

    [Fact]
    public async Task AnAttachedValueAsksAboutTheValueAndSaysHowToSpellTheAnswer()
    {
        // `--branch=rel' completes `rel', but the token the shell replaces is all of it, so a
        // provider answering `release/0.1' has to have it spelled `--branch=release/0.1'. Asking
        // with the whole token as the word would also filter the catalogue against `--branch=rel',
        // which matches nothing — the bug this pair of members exists to prevent.
        var inline = await Complete("app build --branch=rel");

        Assert.Equal("rel", inline.PendingProvider?.Word);
        Assert.Equal("--branch=", inline.PendingPrefix);

        var bundled = await Complete("app build -vbrel");

        Assert.Equal("rel", bundled.PendingProvider?.Word);
        Assert.Equal("-vb", bundled.PendingPrefix);

        // Nothing to prepend when the value is the whole word, which is the common case.
        var separate = await Complete("app build --branch rel");

        Assert.Equal("rel", separate.PendingProvider?.Word);
        Assert.Empty(separate.PendingPrefix);
    }

    private static async Task<CompletionContext> Pending(string line)
    {
        var pending = (await Complete(line)).PendingProvider;

        Assert.NotNull(pending);

        return pending;
    }

    private static async Task<CompletionResult> Complete(string line)
        => CompletionEngine.Complete(await Request(line));

    private static async Task<ImmutableArray<string>> Values(string line)
        => [.. (await Complete(line)).Items.Select(item => item.Value)];

    private static async Task<CompletionRequest> Request(string line)
        => CompletionRequest.ForLine(await Catalog(), line);

    private static async Task<CommandCatalog> Catalog()
    {
        var registry = new CommandRegistry();

        registry.Register(
        [
            CommandBuilder.Create("host.account", "account")
                .Summary("Manage accounts.")
                .Subcommand("host.account.add", "add", add => add.Summary("Add an account."))
                .Subcommand("host.account.list", "list", list => list
                    .Summary("List accounts.")
                    .Deprecated("Use `account ls'."))
                .ToContribution("host"),
            CommandBuilder.Create("host.secret", "secret").Hidden().ToContribution("host"),
            CommandBuilder.Create("host.build", "build")
                .Summary("Build the project.")
                .Option("output", option => option
                    .Short('o').Alias("out").Takes(ValueTypeRef.Path).Summary("Where to write."))
                .Option("format", option => option
                    .Short('f').Takes(ValueTypeRef.String).AllowedValues("json", "text"))
                .Option("define", option => option.Takes(ValueTypeRef.String).Repeatable())
                .Option("color", option => option
                    .TakesOptional(ValueTypeRef.String).AllowedValues("always", "never", "auto"))
                .Option("strict", option => option.Takes(ValueTypeRef.Boolean))
                .Option("project", option => option.Takes(ValueTypeRef.Path).CompletesFiles("*.csproj"))
                .Option("root", option => option.Takes(ValueTypeRef.Path).CompletesDirectories())
                .Option("mode", option => option
                    .Takes(ValueTypeRef.String)
                    .AllowedValues("fast", "slow")
                    .CompletesFiles())
                .Option("branch", option => option
                    .Short('b')
                    .Takes(ValueTypeRef.String)
                    .Completion(new CompletionHint { Kind = CompletionKind.Custom, Provider = "branches" }))
                .Option("internal", option => option.Takes(ValueTypeRef.String).Hidden())
                .Flag("verbose", 'v')
                .Option("cache", option => option.Negatable().Summary("Use the cache."))
                .Argument("target", target => target.Optional().AllowedValues("wasm", "native"))
                .Argument("extra", extra => extra.Optional().AllowedValues("one", "two"))
                .ToContribution("host"),
        ]);

        return await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
    }
}
