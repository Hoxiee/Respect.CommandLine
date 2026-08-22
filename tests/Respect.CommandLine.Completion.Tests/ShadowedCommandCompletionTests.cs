using System.Collections.Immutable;
using Xunit;

namespace Respect.CommandLine.Completion.Tests;

/// <summary>
/// Covers what a menu offers for a command that lost a name collision.
/// </summary>
/// <remarks>
/// Its own catalog rather than the shared one, because a collision changes what every other
/// candidate list contains and these tests are about the collision alone.
/// </remarks>
public sealed class ShadowedCommandCompletionTests
{
    [Fact]
    public async Task BothCommandsAreOffered()
    {
        var values = await Values("acme ");

        // The bare name reaches the winner and the qualified name reaches the other one. Offering
        // only the first would hide a command the parser will happily dispatch.
        Assert.Contains("build", values);
        Assert.Contains("acme:build", values);
    }

    [Fact]
    public async Task TheQualifiedNameIsMarkedSoThePairIsNotReadAsADuplicate()
    {
        var items = await Items("acme ");

        Assert.Equal("Build it, faster.", items.Single(item => item.Value == "build").Summary);
        Assert.Equal("Build it. (shadowed)", items.Single(item => item.Value == "acme:build").Summary);
    }

    [Fact]
    public async Task TypingTheSourceReachesIt()
    {
        Assert.Equal(["acme:build"], await Values("acme ac"));
    }

    [Fact]
    public async Task TypingPastTheColonReachesIt()
    {
        // A colon is a word-break character in bash, so readline is replacing only what follows it.
        // Candidates are spelled in full here and the generated script trims the kept part off.
        Assert.Equal(["acme:build"], await Values("acme acme:bu"));
    }

    [Fact]
    public async Task TypingTheBareNameOffersOnlyWhatThatNameReaches()
    {
        // Not a compromise: `bu` completes to `build`, and `build` routes to the winner. Offering
        // the qualified name against this prefix would put a candidate in the menu that does not
        // start with what was typed.
        Assert.Equal(["build"], await Values("acme bu"));
    }

    [Fact]
    public async Task ACollidingSubcommandIsOfferedToo()
    {
        var values = await Values("acme deploy ");

        Assert.Contains("wasm", values);
        Assert.Contains("acme:wasm", values);
    }

    [Fact]
    public async Task NothingIsMarkedWhenNothingCollided()
    {
        var items = await Items("acme ");

        Assert.DoesNotContain("clean", items.Where(item => item.Summary?.Contains(
            "shadowed", StringComparison.Ordinal) == true).Select(item => item.Value));
    }

    private static async Task<ImmutableArray<CompletionItem>> Items(string line)
        => CompletionEngine.Complete(CompletionRequest.ForLine(await Catalog(), line)).Items;

    private static async Task<ImmutableArray<string>> Values(string line)
        => [.. (await Items(line)).Select(item => item.Value)];

    private static async Task<CommandCatalog> Catalog()
    {
        var registry = new CommandRegistry();

        registry.Register(
        [
            CommandBuilder.Create("acme.build", "build").Summary("Build it.").ToContribution("acme"),
            CommandBuilder.Create("host.build", "build").Summary("Build it, faster.")
                .ToContribution("host") with { Priority = CommandContribution.BuiltInPriority },

            CommandBuilder.Create("host.clean", "clean").Summary("Clean it.").ToContribution("host"),

            CommandBuilder.Create("host.deploy", "deploy").ToContribution("host"),
            CommandBuilder.Create("acme.wasm", "wasm").Summary("Emit wasm.").ToContribution("acme", "deploy"),
            CommandBuilder.Create("host.wasm", "wasm").ToContribution("host", "deploy") with
            {
                Priority = CommandContribution.BuiltInPriority,
            },
        ]);

        return await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
    }
}
