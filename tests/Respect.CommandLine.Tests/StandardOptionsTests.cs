using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers selection of the injected standard options.
/// </summary>
/// <remarks>
/// What is asserted is the pair of behaviours a host actually notices: a selected option does its
/// framework job, and an unselected one is not known to the parser at all. The second is the point
/// of the feature — a host that owns <c>--json</c> wants the spelling to reach its own option, not
/// to be intercepted and then argued with.
/// </remarks>
public sealed class StandardOptionsTests
{
    [Fact]
    public async Task HelpOnlyInjectsHelpAndRejectsVersionAsAnUnknownOption()
    {
        var (app, stdout, _) = Build(StandardOptions.Help);

        var helpExit = await app.RunAsync(["--help"], Token);

        Assert.Equal(ExitCodes.Success, helpExit);

        var help = stdout.ToString();
        Assert.Contains("--help", help, StringComparison.Ordinal);
        Assert.DoesNotContain("--version", help, StringComparison.Ordinal);

        var (versionApp, versionOut, versionErr) = Build(StandardOptions.Help);

        var versionExit = await versionApp.RunAsync(["--version"], Token);

        Assert.Equal(ExitCodes.UsageError, versionExit);
        Assert.Equal("", versionOut.ToString());

        var error = versionErr.ToString();
        Assert.Contains(DiagnosticCodes.UnknownOption, error, StringComparison.Ordinal);
        Assert.Contains("--version", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JsonOnlyInjectsJsonAndRejectsHelpAsAnUnknownOption()
    {
        var (app, stdout, stderr) = Build(StandardOptions.Json);

        var jsonExit = await app.RunAsync(["--json", "build"], Token);

        Assert.Equal(ExitCodes.Success, jsonExit);
        Assert.Equal("", stderr.ToString());

        var json = JsonNode.Parse(stdout.ToString())?.AsObject();
        Assert.Equal("Success", (string?)json?["status"]);

        var (helpApp, helpOut, helpErr) = Build(StandardOptions.Json);

        var helpExit = await helpApp.RunAsync(["--help"], Token);

        Assert.Equal(ExitCodes.UsageError, helpExit);
        Assert.Equal("", helpOut.ToString());
        Assert.Contains(DiagnosticCodes.UnknownOption, helpErr.ToString(), StringComparison.Ordinal);
        Assert.Contains("--help", helpErr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoneLeavesEveryStandardSpellingToTheParser()
    {
        foreach (var option in (string[])["--help", "--version", "--json", "--no-color"])
        {
            var (app, stdout, stderr) = Build(StandardOptions.None);

            var exit = await app.RunAsync([option, "build"], Token);

            Assert.Equal(ExitCodes.UsageError, exit);
            Assert.Equal("", stdout.ToString());
            Assert.Contains(DiagnosticCodes.UnknownOption, stderr.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheLegacyOffSwitchWinsOverTheSelection()
    {
        // `InjectStandardOptions = false` predates the enum. A host that sets it and also leaves
        // StandardOptions at its default must not get the four options back by accident.
        var (app, stdout, stderr) = Build(StandardOptions.All, inject: false);

        var exit = await app.RunAsync(["--help"], Token);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Equal("", stdout.ToString());
        Assert.Contains(DiagnosticCodes.UnknownOption, stderr.ToString(), StringComparison.Ordinal);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static (CommandLineApplication App, StringWriter Stdout, StringWriter Stderr) Build(
        StandardOptions standardOptions, bool inject = true)
    {
        var registry = new CommandRegistry();

        // Registration outlives this method on purpose: disposing it would strip the catalog
        // before the application ever ran.
        registry.Register(CommandBuilder.Create("app.build", "build").ToContribution("app"));

        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "app",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
            StandardOptions = standardOptions,
            InjectStandardOptions = inject,
        });

        app.Handlers.Add(new CommandId("app.build"), _ => 0);

        return (app, stdout, stderr);
    }
}
