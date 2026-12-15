using Respect.CommandLine.Testing;
using Xunit;

namespace Respect.CommandLine.Testing.Tests;

public sealed class CommandTestHostTests
{
    [Fact]
    public async Task StaticHostCapturesSuccessFailureAndDiagnostics()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.build",
                command => command
                    .Summary("Build.")
                    .Option("jobs", option => option.Takes(ValueTypeRef.Int32).Required()),
                context =>
                {
                    context.Output.WriteLine("building");
                    context.Output.AddData("jobs", context.Values.GetValue<int>("jobs"));
                    return 0;
                })
            .Build();
        var host = new CommandTestHost(application);

        var success = await host.RunAsync("build", "--jobs", "4");

        success.AssertSuccess().AssertNoErrors();
        Assert.Equal(4, (int?)success.Envelope.Data!["jobs"]);
        Assert.Contains("building", success.Text, StringComparison.Ordinal);

        var failure = await host.RunAsync("build");

        failure.AssertFailure()
            .AssertExitCode(ExitCodes.UsageError)
            .AssertDiagnostic(DiagnosticCodes.MissingRequiredOption);

        var exception = Assert.Throws<CommandAssertionException>(() => failure.AssertSuccess());
        Assert.Same(failure, exception.Result);
        Assert.Contains(DiagnosticCodes.MissingRequiredOption, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DynamicHostRunsTheCurrentRegistry()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.echo", "echo").Summary("Echo.").ToContribution("acme"));
        var application = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
        });
        application.Handlers.Add(new CommandId("acme.echo"), context =>
        {
            context.Output.AddData("ok", true);
            return 0;
        });
        var host = new CommandTestHost(application);

        var result = await host.RunAsync("echo");

        result.AssertSuccess();
        Assert.True((bool?)result.Envelope.Data!["ok"]);
    }

    [Fact]
    public async Task HostForwardsProgressReporterThroughExecutionOptions()
    {
        var updates = new List<double>();
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.work",
                command => command.Summary("Work."),
                context =>
                {
                    context.Progress?.Report(1, 2, "half");
                    return 0;
                })
            .Build();
        var host = new CommandTestHost(application);

        var result = await host.RunAsync(
            ["work"],
            new CommandExecutionOptions { Progress = new Reporter(updates) },
            TestContext.Current.CancellationToken);

        result.AssertSuccess();
        Assert.Equal([1.0], updates);
    }

    private sealed class Reporter(List<double> updates) : IProgressReporter
    {
        public void Report(double progress, double? total = null, string? message = null)
            => updates.Add(progress);
    }
}
