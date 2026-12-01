using System.Text.Json;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers what a user sees after misspelling the name of a subcommand.
/// </summary>
/// <remarks>
/// <para>
/// The parser is what decides this, but the parser cannot see what makes the answer wrong or right:
/// whether the person at the terminal is told which names exist, and whether a mistake still costs
/// the shell an exit code it can branch on. Both are properties of the whole run, so this goes
/// through an application rather than through <see cref="ArgumentParser"/>.
/// </para>
/// <para>
/// The tree is one group with two children, one of which takes an operand — the smallest fixture in
/// which "unknown subcommand" and "one argument too many" are both reachable and must not be
/// confused for each other.
/// </para>
/// </remarks>
public sealed class MistypedSubcommandTests
{
    [Fact]
    public async Task AMistypedSubcommandNamesTheMissAndSuggestsTheRealName()
    {
        var (app, stdout, stderr) = Build();

        var exit = await app.RunAsync(["device", "lst"], TestContext.Current.CancellationToken);

        // A usage error, on standard error, with standard output left clean for whatever was going
        // to consume it.
        Assert.Equal(2, exit);
        Assert.Equal("", stdout.ToString());

        var err = stderr.ToString();
        Assert.Contains("RCL1001", err);
        Assert.Contains("'lst' is not a device command", err);
        Assert.Contains("did you mean", err);
        Assert.Contains("list", err);

        // The git-style "Usage:/   or:" reminder is gone: the same USAGE block the help prints,
        // clearly set off, followed by the pointer to full help.
        Assert.Contains("\nUSAGE\n", err);
        Assert.Contains("Try 'hearth device --help' for more information.", err);
        Assert.DoesNotContain("Usage: ", err);

        // The old answer, kept as an assertion because it is the failure worth guarding against:
        // blaming the token for existing instead of saying which names do.
        Assert.DoesNotContain("RCL1007", err);
        Assert.DoesNotContain("Unexpected argument", err);
    }

    [Fact]
    public async Task ASurplusOperandOnALeafIsStillAnUnexpectedArgument()
    {
        var (app, _, stderr) = Build();

        var exit = await app.RunAsync(["device", "pair", "one", "two"], TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Contains("RCL1007", stderr.ToString());
        Assert.Contains("Unexpected argument 'two'", stderr.ToString());
    }

    [Fact]
    public async Task AMistypedRootCommandIsReportedExactlyOnce()
    {
        var (app, stdout, stderr) = Build();

        var exit = await app.RunAsync(["devce"], TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Equal("", stdout.ToString());

        // The router and the parser both see the same token. Only the router's diagnostic stays:
        // it is the one that walked the tree and named the command's children in its suggestion.
        var error = stderr.ToString();
        Assert.Equal(1, Occurrences(error, DiagnosticCodes.UnknownCommand));
        Assert.Contains("Unknown command 'devce'", error, StringComparison.Ordinal);
        Assert.Contains("did you mean", error, StringComparison.Ordinal);
        Assert.Contains("device", error, StringComparison.Ordinal);
        Assert.DoesNotContain("is not a hearth command", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMistypedRootCommandIsReportedExactlyOnceInTheJsonEnvelope()
    {
        var (app, stdout, _) = Build();

        var exit = await app.RunAsync(["devce", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);

        using var document = JsonDocument.Parse(stdout.ToString());
        var diagnostics = document.RootElement.GetProperty("diagnostics").EnumerateArray().ToList();
        var unknown = diagnostics
            .Where(diagnostic => diagnostic.GetProperty("code").GetString() == DiagnosticCodes.UnknownCommand)
            .ToList();

        var only = Assert.Single(unknown);
        Assert.Equal("devce", only.GetProperty("target").GetString());
        Assert.Equal("Error", only.GetProperty("severity").GetString());
    }

    private static int Occurrences(string text, string value)
        => text.Split(value, StringSplitOptions.None).Length - 1;

    private static (CommandLineApplication App, StringWriter Stdout, StringWriter Stderr) Build()
    {
        var registry = new CommandRegistry();

        // Registration outlives this method on purpose: disposing the token here would strip the
        // catalog before the application ever ran.
        registry.Register(
        [
            CommandBuilder.Create("hearth.device", "device").ToContribution("hearth"),
            CommandBuilder.Create("hearth.device.list", "list").ToContribution("hearth", "device"),
            CommandBuilder.Create("hearth.device.pair", "pair")
                .Argument("address", argument => argument.Required())
                .ToContribution("hearth", "device"),
        ]);

        var stdout = new StringWriter();
        var stderr = new StringWriter();

        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "hearth",
            Terminal = new TerminalCapabilities { Width = 80 },
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
        });

        return (app, stdout, stderr);
    }
}
