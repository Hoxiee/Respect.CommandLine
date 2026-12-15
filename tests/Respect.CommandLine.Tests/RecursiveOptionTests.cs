using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class RecursiveOptionTests
{
    [Fact]
    public async Task RecursiveOptionsWorkOnNestedDescendantsAndBeforeTheCommand()
    {
        var (app, stdout, stderr, capture) = BuildApp();
        app.Handlers.Add(new CommandId("acme.root.sub"), context =>
        {
            capture.Add(("sub", context.Values.HasFlag("trace"), context.Values.GetValueOrDefault<int>("level")));
            return 0;
        });
        app.Handlers.Add(new CommandId("acme.root.sub.deep"), context =>
        {
            capture.Add(("deep", context.Values.HasFlag("trace"), context.Values.GetValueOrDefault<int>("level")));
            return 0;
        });

        Assert.Equal(ExitCodes.Success, await app.RunAsync(
            ["root", "sub", "--trace", "--level", "3"], TestContext.Current.CancellationToken));
        Assert.Equal(ExitCodes.Success, await app.RunAsync(
            ["root", "--trace", "sub"], TestContext.Current.CancellationToken));
        Assert.Equal(ExitCodes.Success, await app.RunAsync(
            ["root", "sub", "deep", "--level", "7", "--trace"], TestContext.Current.CancellationToken));

        Assert.Equal(
            [("sub", true, 3), ("sub", true, 1), ("deep", true, 7)],
            capture);
        Assert.Equal("", stderr.ToString());
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task ADescendantDeclarationOverridesTheInheritedOption()
    {
        var registry = new CommandRegistry();
        registry.Register(
        [
            CommandBuilder.Create("acme.root", "root")
                .Option("trace", option => option.Recursive())
                .ToContribution("acme"),
            CommandBuilder.Create("acme.root.sub", "sub")
                .Option("trace", option => option.Takes(ValueTypeRef.String))
                .ToContribution("acme", "root"),
        ]);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
        });
        string? seen = null;
        app.Handlers.Add(new CommandId("acme.root.sub"), context =>
        {
            seen = context.Values.GetValueOrDefault<string>("trace");
            return 0;
        });

        var exit = await app.RunAsync(["root", "sub", "--trace", "value"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("value", seen);
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task RecursiveOptionsAppearInHumanAndJsonHelpAsInherited()
    {
        var (app, stdout, stderr, _) = BuildApp();

        var human = await app.RunAsync(["root", "sub", "--help"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, human);
        Assert.Equal("", stderr.ToString());
        var help = stdout.ToString();
        Assert.Contains("INHERITED OPTIONS", help, StringComparison.Ordinal);
        Assert.Contains("--trace", help, StringComparison.Ordinal);
        Assert.Contains("[recursive]", help, StringComparison.Ordinal);
        Assert.DoesNotContain("--trace", help[..help.IndexOf("INHERITED OPTIONS", StringComparison.Ordinal)], StringComparison.Ordinal);

        stdout.GetStringBuilder().Clear();

        var jsonExit = await app.RunAsync(["root", "sub", "--help", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, jsonExit);
        var data = JsonNode.Parse(stdout.ToString())!["data"]!;
        Assert.Equal(["trace", "level"], data["inheritedOptions"]!.AsArray().Select(item => (string?)item?["name"]));
        Assert.True((bool?)data["inheritedOptions"]![0]!["recursive"]);
        Assert.Null(data["command"]!["options"]);
    }

    [Fact]
    public void SyntaxIncludesInheritedOptionsAndKeepsTheGlobalShadowWarning()
    {
        var inherited = new OptionDescriptor { Name = "trace", Recursive = true };
        var global = new OptionDescriptor { Name = "trace", Recursive = true };
        var command = CommandBuilder.Create("acme.sub", "sub").Build();
        var parser = new ParserOptions { GlobalOptions = [global] };

        var syntax = CommandSyntax.Create(command, parser, [inherited]);

        Assert.Same(inherited, Assert.Single(syntax.InheritedOptions));
        Assert.Same(inherited, Assert.Single(syntax.Options));
        Assert.Empty(syntax.GlobalOptions);
        Assert.Equal(
            DiagnosticCodes.ShadowedGlobalOption,
            Assert.Single(syntax.Diagnostics).Code);
    }

    [Fact]
    public void RecursiveBuilderFlagSetsTheDescriptorAndRoundTrips()
    {
        var descriptor = CommandBuilder.Create("acme.root", "root")
            .Option("trace", option => option.Recursive())
            .Build();

        Assert.True(Assert.Single(descriptor.Options).Recursive);
        var restored = CommandModelJson.Deserialize(CommandModelJson.Serialize(descriptor));
        Assert.Equal(descriptor, restored);
    }

    private static (
        CommandLineApplication App,
        StringWriter Stdout,
        StringWriter Stderr,
        List<(string Command, bool Trace, int Level)> Capture) BuildApp()
    {
        var registry = new CommandRegistry();
        registry.Register(
        [
            CommandBuilder.Create("acme.root", "root")
                .Option("trace", option => option.Short('t').Recursive())
                .Option("level", option => option.Takes(ValueTypeRef.Int32).Recursive().Default("1"))
                .ToContribution("acme"),
            CommandBuilder.Create("acme.root.sub", "sub").ToContribution("acme", "root"),
            CommandBuilder.Create("acme.root.sub.deep", "deep").ToContribution("acme", "root", "sub"),
        ]);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var capture = new List<(string Command, bool Trace, int Level)>();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
        });

        return (app, stdout, stderr, capture);
    }
}
