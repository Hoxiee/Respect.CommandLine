using System.Collections.Immutable;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers the one impure part of completion: asking a host-registered provider.
/// </summary>
/// <remarks>
/// A provider is somebody else's code running inside a keypress. Everything here is about what
/// happens when that code is slow, broken, or absent — because a completion that hangs the terminal
/// teaches people not to press Tab, which is worse than a completion that offers nothing.
/// </remarks>
public sealed class CompletionServiceTests
{
    [Fact]
    public async Task AProviderAnswersTheQuestionTheEngineLeftOpen()
    {
        var service = new CompletionService([new StubProvider("branches", "main", "release")]);
        var result = await service.CompleteAsync(await Request("app build --branch "), Token);

        Assert.Equal(["main", "release"], result.Items.Select(item => item.Value));
        Assert.Null(result.PendingProvider);
    }

    [Fact]
    public async Task TheProviderIsToldWhatIsBeingCompleted()
    {
        var provider = new StubProvider("branches");
        var service = new CompletionService([provider]);

        await service.CompleteAsync(await Request("app build --branch relea"), Token);

        var context = provider.LastContext;

        Assert.NotNull(context);

        Assert.Equal("relea", context.Word);
        Assert.Equal("branch", context.OptionName);
        Assert.Null(context.ArgumentName);
        Assert.Equal(["build"], context.CommandPath);
    }

    [Fact]
    public async Task AProviderNarrowsItsCatalogueByWhatIsAlreadyOnTheLine()
    {
        // End to end, the case the context was extended for: `--category performance' is typed,
        // the operand is being completed, and the provider is the only thing that can join the
        // two. Without the sibling value it would have to offer every mod starting with "so".
        var service = new CompletionService([new ModProvider()]);

        var narrowed = await service.CompleteAsync(await Request("app build --category performance so"), Token);
        var everything = await service.CompleteAsync(await Request("app build so"), Token);

        Assert.Equal(["sodium"], narrowed.Items.Select(item => item.Value));
        Assert.Equal(["sodium", "sonic-visuals"], everything.Items.Select(item => item.Value));
    }

    [Fact]
    public async Task AProvidersAnswerIsSpelledAsTheTokenTheShellWillReplace()
    {
        // A provider knows about values, not about how the value was reached. Inserting a bare
        // `main' over `--branch=m' would delete the option along with the half-typed value.
        var service = new CompletionService([new StubProvider("branches", "main", "release")]);

        var inline = await service.CompleteAsync(await Request("app build --branch=m"), Token);
        var bundled = await service.CompleteAsync(await Request("app build -bm"), Token);

        Assert.Equal(["--branch=main", "--branch=release"], inline.Items.Select(item => item.Value));
        Assert.Equal(["-bmain", "-brelease"], bundled.Items.Select(item => item.Value));

        // Cleared once spent, so nothing downstream can prepend it a second time.
        Assert.Empty(inline.PendingPrefix);
    }

    [Fact]
    public async Task AnUnknownProviderCompletesToNothingRatherThanToFilenames()
    {
        // Falling back to filenames here would be a guess dressed as an answer, and it is the
        // habit of bash's default that the directives were made opt-in to invert.
        var result = await new CompletionService().CompleteAsync(await Request("app build --branch "), Token);

        Assert.Empty(result.Items);
        Assert.Null(result.PendingProvider);
        Assert.False(result.Directives.HasFlag(CompletionDirectives.Files));
        Assert.False(result.Directives.HasFlag(CompletionDirectives.Error));
    }

    [Fact]
    public async Task AProviderThatThrowsDoesNotTakeTheShellWithIt()
    {
        var service = new CompletionService([new ThrowingProvider("branches")]);
        var result = await service.CompleteAsync(await Request("app build --branch "), Token);

        Assert.Empty(result.Items);
        Assert.True(result.Directives.HasFlag(CompletionDirectives.Error));
    }

    [Fact]
    public async Task AProviderThatTakesTooLongIsAbandoned()
    {
        var service = new CompletionService([new SlowProvider("branches")])
        {
            ProviderTimeout = TimeSpan.FromMilliseconds(20),
        };

        var result = await service.CompleteAsync(await Request("app build --branch "), Token);

        Assert.True(result.Directives.HasFlag(CompletionDirectives.Error));
    }

    [Fact]
    public async Task AProviderThatIgnoresTheDeadlineIsStillAbandoned()
    {
        // A provider can return a task that never observes the token. The shell cannot wait for a
        // cancellation it cannot deliver, so the service needs its own deadline rather than only
        // passing one through.
        var service = new CompletionService([new StubbornProvider("branches")])
        {
            ProviderTimeout = TimeSpan.FromMilliseconds(20),
        };

        var result = await service.CompleteAsync(await Request("app build --branch "), Token);

        Assert.True(result.Directives.HasFlag(CompletionDirectives.Error));
    }

    [Fact]
    public async Task AProviderAnswerLargerThanTheCapIsTruncatedAtTheCap()
    {
        // A provider is host code and can answer with a catalogue of anything. The shell has no
        // way to say that half of what arrived was dropped, so the service bounds the menu rather
        // than making the user scroll through a list that is no longer a completion.
        var values = Enumerable.Range(0, 1_500).Select(i => "branch-" + i).ToArray();
        var service = new CompletionService([new StubProvider("branches", values)]);

        var result = await service.CompleteAsync(await Request("app build --branch "), Token);

        Assert.Equal(CompletionService.DefaultMaxItems, result.Items.Length);
        Assert.Equal("branch-0", result.Items[0].Value);
        Assert.Equal("branch-999", result.Items[^1].Value);
        Assert.Null(result.PendingProvider);
    }

    [Fact]
    public async Task AHostCanChooseASmallerCap()
    {
        var values = Enumerable.Range(0, 10).Select(i => "branch-" + i).ToArray();
        var service = new CompletionService([new StubProvider("branches", values)]) { MaxItems = 3 };

        var result = await service.CompleteAsync(await Request("app build --branch "), Token);

        Assert.Equal(["branch-0", "branch-1", "branch-2"], result.Items.Select(item => item.Value));
    }

    [Fact]
    public async Task AZeroCapKeepsEveryItem()
    {
        var values = Enumerable.Range(0, 1_500).Select(i => "branch-" + i).ToArray();
        var service = new CompletionService([new StubProvider("branches", values)]) { MaxItems = 0 };

        var result = await service.CompleteAsync(await Request("app build --branch "), Token);

        Assert.Equal(1_500, result.Items.Length);
        Assert.Equal("branch-1499", result.Items[^1].Value);
        Assert.Null(result.PendingProvider);
    }

    [Fact]
    public async Task AValueThatNeedsNoProviderIsAnsweredWithoutOne()
    {
        var service = new CompletionService();
        var result = await service.CompleteAsync(await Request("app build --format "), Token);

        Assert.Equal(["json", "text"], result.Items.Select(item => item.Value));
    }

    [Fact]
    public void TwoProvidersWithOneNameIsAHostMistake()
    {
        // Whichever won would silently complete the other's values, which is the kind of bug that
        // gets blamed on the shell.
        var exception = Assert.Throws<ArgumentException>(
            () => new CompletionService([new StubProvider("branches"), new StubProvider("branches")]));

        Assert.Contains("branches", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AProviderWithoutANameIsAHostMistake()
    {
        Assert.Throws<ArgumentException>(() => new CompletionService([new StubProvider("  ")]));
    }

    [Fact]
    public void TheRegisteredNamesAreVisible()
    {
        var service = new CompletionService([new StubProvider("branches"), new StubProvider("remotes")]);

        Assert.Equal(["branches", "remotes"], service.ProviderNames.Sort(StringComparer.Ordinal));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<CompletionRequest> Request(string line)
    {
        var registry = new CommandRegistry();

        registry.Register(CommandBuilder.Create("host.build", "build")
            .Option("format", option => option.Takes(ValueTypeRef.String).AllowedValues("json", "text"))
            .Option("branch", option => option
                .Short('b')
                .Takes(ValueTypeRef.String)
                .Completion(new CompletionHint { Kind = CompletionKind.Custom, Provider = "branches" }))
            .Option("category", option => option
                .Takes(ValueTypeRef.String).AllowedValues("performance", "visual"))
            .Argument("mod", argument => argument
                .Optional()
                .Completion(new CompletionHint { Kind = CompletionKind.Custom, Provider = "mods" }))
            .ToContribution("host"));

        return CompletionRequest.ForLine(await registry.GetCatalogAsync(Token), line);
    }

    private sealed class StubProvider(string name, params string[] values) : ICompletionProvider
    {
        public string Name { get; } = name;

        public CompletionContext? LastContext { get; private set; }

        public ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
            CompletionContext context, CancellationToken cancellationToken)
        {
            LastContext = context;

            return ValueTask.FromResult(
                values.Select(value => CompletionItem.For(value)).ToImmutableArray());
        }
    }

    /// <summary>Filters a catalogue by a sibling option, as a real provider would.</summary>
    private sealed class ModProvider : ICompletionProvider
    {
        private static readonly (string Category, string Mod)[] Catalogue =
        [
            ("performance", "sodium"),
            ("performance", "lithium"),
            ("visual", "sonic-visuals"),
        ];

        public string Name => "mods";

        public ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
            CompletionContext context, CancellationToken cancellationToken)
        {
            var category = context.GetOption("category")?.Value;

            return ValueTask.FromResult<ImmutableArray<CompletionItem>>(
            [
                .. Catalogue
                    .Where(entry => category is null
                        || string.Equals(entry.Category, category, StringComparison.Ordinal))
                    .Where(entry => entry.Mod.StartsWith(context.Word, StringComparison.Ordinal))
                    .Select(entry => CompletionItem.For(entry.Mod)),
            ]);
        }
    }

    private sealed class ThrowingProvider(string name) : ICompletionProvider
    {
        public string Name { get; } = name;

        public ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
            CompletionContext context, CancellationToken cancellationToken)
            => throw new InvalidOperationException("the plugin author's problem");
    }

    private sealed class SlowProvider(string name) : ICompletionProvider
    {
        public string Name { get; } = name;

        public async ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
            CompletionContext context, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);

            return [];
        }
    }

    private sealed class StubbornProvider(string name) : ICompletionProvider
    {
        public string Name { get; } = name;

        public async ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
            CompletionContext context, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, CancellationToken.None);

            return [];
        }
    }
}
