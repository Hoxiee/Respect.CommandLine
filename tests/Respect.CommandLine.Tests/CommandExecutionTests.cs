using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class CommandExecutionTests
{
    [Fact]
    public async Task ExecuteAsyncReturnsEnvelopeAndProseWithoutWritingToConfiguredWriters()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.run", "run")
            .Option("name", option => option.Takes(ValueTypeRef.String))
            .ToContribution("acme"));

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var application = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
        });

        application.Handlers.Add(new CommandId("acme.run"), (context, _) =>
        {
            context.Output.WriteLine("hello from handler");
            context.Output.AddData("echo", context.Values.GetValueOrDefault<string>("name"));
            return ValueTask.FromResult(new CommandResult { ExitCode = 0 });
        });

        var result = await application.ExecuteAsync(
            ["run", "--name=ada"],
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("run", result.Envelope.Command);
        Assert.Equal("acme.run", result.Envelope.CommandId?.Value);
        Assert.Equal(ExecutionStatus.Success, result.Envelope.Status);
        Assert.Equal("ada", (string?)result.Envelope.Data?["echo"]);
        Assert.Contains("hello from handler", result.Text, StringComparison.Ordinal);
        Assert.Equal(string.Empty, stdout.ToString());
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public async Task ExecuteAsyncMatchesTheJsonRunEnvelopeContract()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var application = StaticCommandLineApplication.Create("acme", "2.1.0", "Example.")
            .Configure(options => options with
            {
                StandardOutput = stdout,
                StandardError = stderr,
            })
            .Command(
                "acme.build",
                command => command
                    .Summary("Compile.")
                    .Option("jobs", option => option
                        .Takes(ValueTypeRef.Int32)
                        .Default(1)),
                context =>
                {
                    context.Output.WriteLine("working");
                    context.Output.AddData("jobs", context.Values.GetValueOrDefault<int>("jobs"));
                    return 0;
                })
            .Build();

        var runExit = await application.RunAsync(["build", "-j", "4", "--json"], TestContext.Current.CancellationToken);
        var captured = await application.ExecuteAsync(["build", "-j", "4"], TestContext.Current.CancellationToken);

        Assert.Equal(runExit, captured.ExitCode);

        var fromRun = JsonNode.Parse(stdout.ToString().Trim());
        var fromCapture = captured.Envelope.ToJson();

        Assert.True(JsonNode.DeepEquals(fromRun, fromCapture));
    }

    [Fact]
    public async Task ExecuteAsyncReportsUsageDiagnosticsAndNeverRunsTheHandler()
    {
        var ran = false;
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.build",
                command => command
                    .Option("jobs", option => option
                        .Takes(ValueTypeRef.Int32)
                        .Required()),
                _ =>
                {
                    ran = true;
                    return 0;
                })
            .Build();

        var result = await application.ExecuteAsync(["build"], TestContext.Current.CancellationToken);

        Assert.False(ran);
        Assert.Equal(ExitCodes.UsageError, result.ExitCode);
        Assert.Equal(ExecutionStatus.UsageError, result.Envelope.Status);
        Assert.Equal("acme.build", result.Envelope.CommandId?.Value);
        Assert.Contains(
            result.Envelope.Diagnostics,
            diagnostic => diagnostic.Code == DiagnosticCodes.MissingRequiredOption);
    }

    [Fact]
    public async Task ExecuteAsyncDoesNotExpandResponseFiles()
    {
        string? seen = null;
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.echo",
                command => command.Argument("file", argument => argument.Required()),
                context =>
                {
                    seen = context.Values.GetValue<string>("file");
                    return 0;
                })
            .Build();

        var result = await application.ExecuteAsync(["echo", "@literal-value"], TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal("@literal-value", seen);
    }

    [Fact]
    public async Task ExecuteAsyncStillReturnsAnEnvelopeWhenStandardOptionsAreDisabled()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Configure(options => options with { InjectStandardOptions = false })
            .Command("acme.ping", command => command.Summary("Ping."), context =>
            {
                context.Output.AddData("pong", true);
                return 0;
            })
            .Build();

        var result = await application.ExecuteAsync(["ping"], TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.True((bool?)result.Envelope.Data?["pong"]);
        Assert.Equal(OutputEnvelope.CurrentVersion, result.Envelope.ContractVersion);
    }

    [Fact]
    public async Task ExecuteAsyncRedactsSecretsInProseAndData()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.login",
                command => command.Option("token", option => option
                    .Takes(ValueTypeRef.String)
                    .Required()
                    .Secret()),
                context =>
                {
                    var token = context.Values.GetValue<string>("token");
                    context.Output.WriteLine("using " + token);
                    context.Output.AddData("token", token);
                    return 0;
                })
            .Build();

        var result = await application.ExecuteAsync(["login", "--token=super-secret"], TestContext.Current.CancellationToken);

        Assert.DoesNotContain("super-secret", result.Text, StringComparison.Ordinal);
        Assert.Contains(Redaction.Marker, result.Text, StringComparison.Ordinal);
        Assert.Equal(Redaction.Marker, (string?)result.Envelope.Data?["token"]);
    }

    [Fact]
    public async Task ExecuteAsyncMapsHandlerCancellationToACancelledEnvelope()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command("acme.hang", command => command.Summary("Wait."), async (context, cancellationToken) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            })
            .Build();

        using var cancellation = new CancellationTokenSource();
        var pending = application.ExecuteAsync(["hang"], cancellation.Token).AsTask();

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        cancellation.Cancel();

        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Cancelled, result.ExitCode);
        Assert.Equal(ExecutionStatus.Cancelled, result.Envelope.Status);
        Assert.Contains(
            result.Envelope.Diagnostics,
            diagnostic => diagnostic.Code == DiagnosticCodes.Cancelled);
    }
}
