using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class StructuredResultTests
{
    [Fact]
    public async Task HandlerDataAndNextCommandsReachTheEnvelope()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.build", "build").ToContribution("acme"));

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
        });

        app.Handlers.Add(new CommandId("acme.build"), (context, _) =>
        {
            context.Output.WriteLine("working");
            return ValueTask.FromResult(new CommandResult
            {
                ExitCode = 0,
                Data = new JsonObject { ["built"] = true },
                NextCommands =
                [
                    new NextCommand
                    {
                        Command = "publish",
                        CommandId = new CommandId("acme.publish"),
                        Arguments = ["--target", "linux x64"],
                        Title = "Publish",
                        Reason = "Build succeeded.",
                    },
                ],
            });
        });

        var exit = await app.RunAsync(["build", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Contains("working", stderr.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("working", stdout.ToString(), StringComparison.Ordinal);

        var envelope = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
        Assert.Equal(2, (int?)envelope["contractVersion"]);
        Assert.True((bool?)envelope["data"]!["built"]);
        var next = envelope["nextCommands"]!.AsArray()[0]!.AsObject();
        Assert.Equal("publish", (string?)next["command"]);
        Assert.Equal("acme.publish", (string?)next["commandId"]);
        Assert.Equal("--target", (string?)next["arguments"]![0]);
        Assert.Equal("linux x64", (string?)next["arguments"]![1]);
        Assert.Equal("Publish", (string?)next["title"]);
        Assert.Equal("Build succeeded.", (string?)next["reason"]);
    }

    [Fact]
    public void DiagnosticGuidanceRendersInTextAndKeepsStructuredFields()
    {
        var diagnostic = new Diagnostic
        {
            Code = DiagnosticCodes.InvalidValue,
            Severity = DiagnosticSeverity.Error,
            Message = "The target is missing.",
            Remedy = "Pass --target.",
            NextCommand = new NextCommand
            {
                Command = "build",
                Arguments = ["--target", "linux x64"],
                Title = "Retry",
            },
        };

        var text = ConsoleOutput.Format(diagnostic);

        Assert.Contains("remedy: Pass --target.", text, StringComparison.Ordinal);
        Assert.Contains("next: build --target 'linux x64'", text, StringComparison.Ordinal);

        var json = JsonNode.Parse(
            System.Text.Json.JsonSerializer.Serialize(
                diagnostic,
                CommandModelJson.Options))!.AsObject();
        Assert.Equal("Pass --target.", (string?)json["remedy"]);
        Assert.Equal("build", (string?)json["nextCommand"]!["command"]);
    }

    [Fact]
    public async Task HandlerResultDataWinsOverEarlierStreamedData()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.run", "run").ToContribution("acme"));

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
        });

        app.Handlers.Add(new CommandId("acme.run"), (context, _) =>
        {
            context.Output.SetData(new JsonObject { ["old"] = 1 });
            return ValueTask.FromResult(new CommandResult
            {
                ExitCode = 0,
                Data = new JsonObject { ["new"] = 2 },
            });
        });

        var exit = await app.RunAsync(["run", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        var envelope = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
        Assert.Equal(2, (int?)envelope["data"]!["new"]);
        Assert.Null(envelope["data"]!["old"]);
    }
}
