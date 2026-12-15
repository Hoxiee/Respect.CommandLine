using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Process.Tests;

public sealed class ProcessStructuredResultTests
{
    [Fact]
    public async Task WorkerResultFrameCarriesStructuredDataAndNextCommands()
    {
        var command = CommandBuilder.Create("worker.structured", "structured").Build();
        var handlers = new CommandHandlerRegistry();
        handlers.Add(command.Id, (_, _) => ValueTask.FromResult(new CommandResult
        {
            ExitCode = 0,
            Data = new JsonObject { ["built"] = true },
            NextCommands =
            [
                new NextCommand
                {
                    Command = "publish",
                    Arguments = ["--target", "linux x64"],
                    Title = "Publish",
                    Reason = "Build succeeded.",
                },
            ],
            Diagnostics =
            [
                new Diagnostic
                {
                    Code = DiagnosticCodes.ValidationFailed,
                    Severity = DiagnosticSeverity.Warning,
                    Message = "Careful.",
                    Remedy = "Retry.",
                    NextCommand = new NextCommand { Command = "retry" },
                },
            ],
        }));

        var worker = new CommandWorker([command], handlers);
        var request = ProcessProtocol.Serialize(new ProcessMessage
        {
            Type = "invoke",
            Id = "1",
            CommandId = command.Id.Value,
        });

        using var input = new MemoryStream(Encoding.UTF8.GetBytes(request + "\n"));
        using var output = new MemoryStream();
        var exit = await worker.RunAsync(input, output, TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, exit);

        var lines = Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var result = ProcessProtocol.Deserialize(lines[^1]);
        Assert.Equal("result", result.Type);
        Assert.True((bool?)result.Data!["built"]);
        var next = Assert.Single(result.NextCommands!);
        Assert.Equal("publish", next.Command);
        Assert.Equal("--target", next.Arguments[0]);
        Assert.Equal("linux x64", next.Arguments[1]);
        Assert.Equal("Publish", next.Title);
        Assert.Equal("Build succeeded.", next.Reason);
        var diagnostic = Assert.Single(result.Diagnostics!);
        Assert.Equal("Retry.", diagnostic.Remedy);
        Assert.Equal("retry", diagnostic.NextCommand!.Command);
    }
}
