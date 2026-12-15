using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class UnmatchedTokenTests
{
    [Fact]
    public async Task UnrecognizedOptionsOperandsAndShortBundlesKeepTheirOrder()
    {
        var (app, stdout, stderr, seen) = BuildApp();

        Assert.Equal(ExitCodes.Success, await app.RunAsync(
            ["wrap", "--known", "--unknown", "value", "-x"], TestContext.Current.CancellationToken));
        Assert.True(seen.Known);
        Assert.Equal(["--unknown", "value", "-x"], seen.Unparsed);

        Assert.Equal(ExitCodes.Success, await app.RunAsync(
            ["wrap", "-kx"], TestContext.Current.CancellationToken));
        Assert.True(seen.Known);
        Assert.Equal(["-x"], seen.Unparsed);

        Assert.Equal(ExitCodes.Success, await app.RunAsync(
            ["wrap", "before", "--known", "--", "after"], TestContext.Current.CancellationToken));
        Assert.True(seen.Known);
        Assert.Equal(["before", "after"], seen.Unparsed);
        Assert.Equal("", stderr.ToString());
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task AWrapperDoesNotTreatAnUnmatchedTokenAsAMistypedSubcommand()
    {
        var (app, _, stderr, seen) = BuildApp();

        var exit = await app.RunAsync(["wrap", "typo"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.False(seen.Known);
        Assert.Equal(["typo"], seen.Unparsed);
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task TheSeparatorStillProtectsStandardFlagsFromPrescan()
    {
        var (app, stdout, stderr, seen) = BuildApp();

        var exit = await app.RunAsync(["wrap", "--", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(["--json"], seen.Unparsed);
        Assert.Equal("", stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task CommandsWithoutThePolicyStillRejectUnknownOptions()
    {
        var (app, _, stderr, seen) = BuildApp();

        var exit = await app.RunAsync(["strict", "--unknown"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.False(seen.StrictRan);
        Assert.Contains(DiagnosticCodes.UnknownOption, stderr.ToString());
        Assert.Contains("\nUSAGE\n", stderr.ToString());
    }

    [Fact]
    public void BuilderFlagSetsTheDescriptorAndRoundTrips()
    {
        var descriptor = CommandBuilder.Create("acme.wrap", "wrap").AllowUnmatchedTokens().Build();

        Assert.True(descriptor.AllowUnmatchedTokens);
        var restored = CommandModelJson.Deserialize(CommandModelJson.Serialize(descriptor));
        Assert.Equal(descriptor, restored);
    }

    private static (
        CommandLineApplication App,
        StringWriter Stdout,
        StringWriter Stderr,
        Seen Seen) BuildApp()
    {
        var registry = new CommandRegistry();
        registry.Register(
        [
            CommandBuilder.Create("acme.wrap", "wrap")
                .Option("known", option => option.Short('k'))
                .AllowUnmatchedTokens()
                .ToContribution("acme"),
            CommandBuilder.Create("acme.wrap.sub", "sub").ToContribution("acme", "wrap"),
            CommandBuilder.Create("acme.strict", "strict")
                .Option("known", option => option.Short('k'))
                .ToContribution("acme"),
        ]);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var seen = new Seen();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
        });

        app.Handlers.Add(new CommandId("acme.wrap"), context =>
        {
            seen.Known = context.Values.HasFlag("known");
            seen.Unparsed = [.. context.Values.UnparsedTokens];
            return 0;
        });
        app.Handlers.Add(new CommandId("acme.wrap.sub"), _ => 0);
        app.Handlers.Add(new CommandId("acme.strict"), _ =>
        {
            seen.StrictRan = true;
            return 0;
        });

        return (app, stdout, stderr, seen);
    }

    private sealed class Seen
    {
        public bool Known { get; set; }

        public IReadOnlyList<string> Unparsed { get; set; } = [];

        public bool StrictRan { get; set; }
    }
}
