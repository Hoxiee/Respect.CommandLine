using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>An invoker discovered after application construction joins the existing chain. The
/// default in-process invoker stays first, so a late transport only claims its own target.</summary>
public sealed class LateInvokerTests
{
    [Fact]
    public async Task AnInvokerAddedAfterConstructionHandlesItsTarget()
    {
        var registry = new CommandRegistry();
        registry.Register(
        [
            new CommandContribution
            {
                SourceId = "acme",
                InvocationTarget = "outproc",
                Descriptor = CommandBuilder.Create("acme.remote", "remote").Build(),
            },
        ]);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            StandardOutput = stdout,
            StandardError = stderr,
            Terminal = TerminalCapabilities.Plain,
        });
        var invoker = new RecordingInvoker();
        app.AddInvoker(invoker);

        var exit = await app.RunAsync(["remote"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.True(invoker.Called);
        Assert.Equal("", stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task TheDefaultInProcessInvokerStillRunsOrdinaryCommands()
    {
        var registry = new CommandRegistry();
        registry.Register([CommandBuilder.Create("acme.local", "local").ToContribution("acme")]);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            StandardOutput = stdout,
            StandardError = stderr,
            Terminal = TerminalCapabilities.Plain,
        });
        var seen = false;
        app.Handlers.Add(new CommandId("acme.local"), _ =>
        {
            seen = true;
            return 0;
        });
        var invoker = new RecordingInvoker();
        app.AddInvoker(invoker);

        var exit = await app.RunAsync(["local"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.True(seen);
        Assert.False(invoker.Called);
    }

    [Fact]
    public async Task DisposingTheRegistrationRemovesTheInvoker()
    {
        var registry = new CommandRegistry();
        registry.Register(
        [
            new CommandContribution
            {
                SourceId = "acme",
                InvocationTarget = "outproc",
                Descriptor = CommandBuilder.Create("acme.remote", "remote").Build(),
            },
        ]);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            StandardOutput = stdout,
            StandardError = stderr,
            Terminal = TerminalCapabilities.Plain,
        });
        var invoker = new RecordingInvoker();
        var registration = app.AddInvoker(invoker);

        registration.Dispose();

        var exit = await app.RunAsync(["remote"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.False(invoker.Called);
        Assert.Contains(DiagnosticCodes.NoHandler, stderr.ToString());
    }

    private sealed class RecordingInvoker : ICommandInvoker
    {
        public bool Called { get; private set; }

        public bool CanInvoke(CommandId commandId, string invocationTarget) =>
            invocationTarget == "outproc";

        public ValueTask<CommandResult> InvokeAsync(
            CommandContext context, CancellationToken cancellationToken)
        {
            Called = true;
            return ValueTask.FromResult(CommandResult.Success);
        }
    }
}
