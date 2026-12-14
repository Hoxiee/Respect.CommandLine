using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers the host help-renderer seam: the engine keeps routing, diagnostics, exit codes and the
/// machine-readable help contract while the host owns presentation.
/// </summary>
public sealed class HelpRendererTests
{
    [Fact]
    public async Task RendererReceivesResolvedCommandAndOwnsHumanHelp()
    {
        HelpRenderContext? seen = null;
        var (app, stdout, stderr) = Build(
            context =>
            {
                seen = context;
                context.Output.Write("custom help for " + context.Model.InvocationName);
                return true;
            });

        var exit = await app.RunAsync(["build", "--help"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal("custom help for acme build", stdout.ToString());
        Assert.Equal("", stderr.ToString());
        Assert.NotNull(seen);
        Assert.False(seen.IsRoot);
        Assert.True(seen.IsExplicitHelp);
        Assert.Equal(["acme", "build"], seen.Request.InvocationPath);
        Assert.True(seen.Catalog.TryGetRoot("build", out _));
        Assert.Equal("acme", seen.Options.Name);
        Assert.Equal("1.0.0", seen.Options.Version);
    }

    [Fact]
    public async Task BareInvocationAndGlobalSwitchesAreImplicitRootHelp()
    {
        var seen = new List<HelpRenderContext>();
        var (app, _, _) = Build(
            context =>
            {
                seen.Add(context);
                return true;
            });

        Assert.Equal(0, await app.RunAsync([], TestContext.Current.CancellationToken));
        Assert.Equal(0, await app.RunAsync(["--no-color"], TestContext.Current.CancellationToken));
        Assert.Equal(0, await app.RunAsync(["--help"], TestContext.Current.CancellationToken));

        Assert.Equal(3, seen.Count);
        Assert.All(seen, context => Assert.True(context.IsRoot));
        Assert.False(seen[0].IsExplicitHelp);
        Assert.False(seen[1].IsExplicitHelp);
        Assert.True(seen[2].IsExplicitHelp);
        Assert.Equal(["acme"], seen[0].Request.InvocationPath);
    }

    [Fact]
    public async Task MachineReadableHelpNeverCallsTheHumanRenderer()
    {
        var called = false;
        var (app, stdout, stderr) = Build(
            _ =>
            {
                called = true;
                return true;
            });

        var exit = await app.RunAsync(["--help", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.False(called);
        Assert.Equal("", stderr.ToString());
        var envelope = JsonNode.Parse(stdout.ToString().Trim())?.AsObject();
        Assert.Equal("Success", (string?)envelope?["status"]);
        Assert.NotNull(envelope?["data"]);
    }

    [Fact]
    public async Task ReturningFalseFallsBackToTheBuiltInTextRenderer()
    {
        var called = false;
        var (app, stdout, _) = Build(
            _ =>
            {
                called = true;
                return false;
            });

        var exit = await app.RunAsync(["build", "--help"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.True(called);
        var help = stdout.ToString();
        Assert.Contains("USAGE", help);
        Assert.Contains("acme build", help);
    }

    private static (CommandLineApplication App, StringWriter Stdout, StringWriter Stderr) Build(
        HelpRenderer renderer)
    {
        var registry = new CommandRegistry();
        registry.Register(new CommandContribution
        {
            SourceId = "acme",
            Descriptor = CommandBuilder.Create("acme.build", "build")
                .Summary("Build the project.")
                .Argument("project", argument => argument.Required())
                .Build(),
        });

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            StandardOutput = stdout,
            StandardError = stderr,
            Terminal = TerminalCapabilities.Plain,
            Help = HelpOptions.Compact with { Renderer = renderer },
        });

        return (app, stdout, stderr);
    }
}
