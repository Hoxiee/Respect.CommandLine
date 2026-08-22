using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers the projection from a catalog to <see cref="ShadowedCommand"/>, and that the application
/// actually applies it.
/// </summary>
/// <remarks>
/// The renderers are tested against a hand-built <see cref="HelpRequest"/> elsewhere, which proves
/// they report what they are given and nothing about whether anybody gives it to them. These tests
/// close that gap from the other end: a real collision in a real catalog, seen through
/// <c>--help</c>, because the defect being fixed was precisely that the two halves were never
/// joined up.
/// </remarks>
public sealed class ShadowedCommandDiscoveryTests
{
    [Fact]
    public async Task ACollidingRootIsFoundWithAnEmptyPath()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("acme.build", "build").Summary("Build it.").ToContribution("acme"),
            Wins(CommandBuilder.Create("host.build", "build").ToContribution("host")));

        var shadowed = Assert.Single(ShadowedCommand.Within(catalog));

        Assert.Equal("acme:build", shadowed.QualifiedName);
        Assert.Equal(new CommandId("acme.build"), shadowed.Id);
        Assert.Equal("acme", shadowed.SourceId);
        Assert.Equal("Build it.", shadowed.Command.Summary);

        // Relative to the command being documented, which for a root listing is the program itself.
        Assert.Empty(shadowed.Path);
    }

    [Fact]
    public async Task NothingIsFoundWhenNothingCollided()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("acme.build", "build").ToContribution("acme"),
            CommandBuilder.Create("acme.clean", "clean").ToContribution("acme"));

        Assert.Empty(ShadowedCommand.Within(catalog));
    }

    [Fact]
    public async Task ACollidingSubcommandIsFoundUnderItsParent()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("acme.build", "build").ToContribution("acme"),
            CommandBuilder.Create("acme.wasm", "wasm").ToContribution("acme", "build"),
            Wins(CommandBuilder.Create("host.wasm", "wasm").ToContribution("host", "build")));

        Assert.True(catalog.TryGetRoot("build", out var build));

        var shadowed = Assert.Single(ShadowedCommand.Within(build!));

        Assert.Equal("acme:wasm", shadowed.QualifiedName);
        Assert.Empty(shadowed.Path);
    }

    [Fact]
    public async Task ADeeperCollisionCarriesThePathThatReachesIt()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("acme.build", "build").ToContribution("acme"),
            CommandBuilder.Create("acme.wasm", "wasm").ToContribution("acme", "build"),
            Wins(CommandBuilder.Create("host.wasm", "wasm").ToContribution("host", "build")));

        // Read from the root, the same collision sits one level down, and the path says so. The
        // segments are what a user types, so joining them onto the command's own name yields a
        // command line: `acme build acme:wasm`.
        var shadowed = Assert.Single(ShadowedCommand.Within(catalog));

        Assert.Equal("acme:wasm", shadowed.QualifiedName);
        Assert.Equal(["build"], shadowed.Path);
    }

    [Fact]
    public async Task TheSubtreeOfAShadowedCommandComesBackWithIt()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("acme.build", "build")
                .Subcommand("acme.build.wasm", "wasm")
                .ToContribution("acme"),
            Wins(CommandBuilder.Create("host.build", "build").ToContribution("host")));

        var shadowed = Assert.Single(ShadowedCommand.Within(catalog));

        // Its children collided with nothing, so they travel inside the descriptor rather than as
        // entries of their own.
        var child = Assert.Single(shadowed.Command.Subcommands);
        Assert.Equal("wasm", child.Name);
    }

    [Fact]
    public async Task RootHelpNamesACollidingCommandTheWayItIsTyped()
    {
        var (app, stdout, _) = Application(
            CommandBuilder.Create("acme.build", "build").Summary("Build it.").ToContribution("acme"),
            Wins(CommandBuilder.Create("host.build", "build").Summary("Build it, faster.")
                .ToContribution("host")));

        Assert.Equal(ExitCodes.Success, await app.RunAsync(["--help"], TestContext.Current.CancellationToken));

        var text = stdout.ToString();

        Assert.Contains("acme:build", text, StringComparison.Ordinal);
        Assert.Contains("[shadowed]", text, StringComparison.Ordinal);

        // The winner is still listed under the bare name, unannotated.
        Assert.Contains("Build it, faster.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheMachineViewCarriesACollidingCommandInFull()
    {
        var (app, stdout, _) = Application(
            CommandBuilder.Create("acme.build", "build").ToContribution("acme"),
            Wins(CommandBuilder.Create("host.build", "build").ToContribution("host")));

        Assert.Equal(
            ExitCodes.Success,
            await app.RunAsync(["--help", "--json"], TestContext.Current.CancellationToken));

        var data = JsonNode.Parse(stdout.ToString())!["data"]!;
        var entry = Assert.Single(data["shadowed"]!.AsArray())!;

        Assert.Equal("acme:build", (string?)entry["qualifiedName"]);
        Assert.Equal("acme.build", (string?)entry["id"]);
        Assert.Equal("acme", (string?)entry["sourceId"]);
        Assert.Empty(entry["path"]!.AsArray());
        Assert.Equal("build", (string?)entry["command"]!["name"]);
    }

    [Fact]
    public async Task CommandHelpNamesACollidingChild()
    {
        var (app, stdout, _) = Application(
            CommandBuilder.Create("acme.build", "build").ToContribution("acme"),
            CommandBuilder.Create("acme.wasm", "wasm").Summary("Emit wasm.").ToContribution("acme", "build"),
            Wins(CommandBuilder.Create("host.wasm", "wasm").ToContribution("host", "build")));

        Assert.Equal(
            ExitCodes.Success,
            await app.RunAsync(["build", "--help"], TestContext.Current.CancellationToken));

        Assert.Contains("acme:wasm", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HelpSaysNothingAboutShadowingWhenThereIsNone()
    {
        var (app, stdout, _) = Application(
            CommandBuilder.Create("acme.build", "build").ToContribution("acme"));

        Assert.Equal(
            ExitCodes.Success,
            await app.RunAsync(["--help", "--json"], TestContext.Current.CancellationToken));

        // Present but empty: a consumer indexes the key unconditionally.
        Assert.Empty(JsonNode.Parse(stdout.ToString())!["data"]!["shadowed"]!.AsArray());
        Assert.DoesNotContain("[shadowed]", stdout.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Marks a contribution as the one that keeps the contested name.</summary>
    private static CommandContribution Wins(CommandContribution contribution)
        => contribution with { Priority = CommandContribution.BuiltInPriority };

    private static async Task<CommandCatalog> Resolve(params CommandContribution[] contributions)
    {
        var registry = new CommandRegistry();
        registry.Register(contributions);

        return await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
    }

    private static (CommandLineApplication App, StringWriter Out, StringWriter Error) Application(
        params CommandContribution[] contributions)
    {
        var registry = new CommandRegistry();
        registry.Register(contributions);

        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.2.3",
            Terminal = new TerminalCapabilities { Width = 80 },
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
        });

        return (app, stdout, stderr);
    }
}
