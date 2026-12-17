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
                    Details = System.Text.Json.JsonDocument.Parse(
                        """{"path":"src/App.csproj","line":12,"retryable":false}""").RootElement.Clone(),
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
        Assert.Equal("src/App.csproj", diagnostic.Details!.Value.GetProperty("path").GetString());
        Assert.Equal(12, diagnostic.Details!.Value.GetProperty("line").GetInt32());

        var validated = ProcessInvoker.ValidateDiagnostic(diagnostic, "worker");
        Assert.Equal("src/App.csproj", validated.Details!.Value.GetProperty("path").GetString());
        Assert.Equal(12, validated.Details!.Value.GetProperty("line").GetInt32());
        Assert.False(validated.Details!.Value.GetProperty("retryable").GetBoolean());
    }

    [Fact]
    public void ProtocolFrameDepthLimitRejectsDeepDiagnosticDetails()
    {
        var message = new ProcessMessage
        {
            Type = "result",
            Id = "1",
            ExitCode = 0,
            Diagnostics =
            [
                new Diagnostic
                {
                    Code = DiagnosticCodes.HandlerFailed,
                    Severity = DiagnosticSeverity.Error,
                    Message = "Deep.",
                    Details = DeepDetails(200),
                },
            ],
        };

        var exception = Assert.Throws<ProcessProtocolException>(() => ProcessProtocol.Serialize(message));

        Assert.Contains(ProcessProtocol.MaxJsonDepth.ToString(), exception.Message, StringComparison.Ordinal);
        Assert.Contains("depth", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("details", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WorkerReportsTypedLimitForDeepDiagnosticDetailsInsteadOfDroppingThem()
    {
        var command = CommandBuilder.Create("worker.deep", "deep").Build();
        var handlers = new CommandHandlerRegistry();
        handlers.Add(command.Id, (_, _) => ValueTask.FromResult(new CommandResult
        {
            ExitCode = 0,
            Diagnostics =
            [
                new Diagnostic
                {
                    Code = DiagnosticCodes.ValidationFailed,
                    Severity = DiagnosticSeverity.Warning,
                    Message = "Deep details.",
                    Details = DeepDetails(200),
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
        var error = ProcessProtocol.Deserialize(lines[^1]);
        Assert.Equal("error", error.Type);
        Assert.NotNull(error.Message);
        Assert.Contains(ProcessProtocol.MaxJsonDepth.ToString(), error.Message, StringComparison.Ordinal);
        Assert.Contains("depth", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static System.Text.Json.JsonElement DeepDetails(int depth)
    {
        var builder = new StringBuilder();

        for (var index = 0; index < depth; index++)
        {
            builder.Append("{\"n\":");
        }

        builder.Append('1');

        for (var index = 0; index < depth; index++)
        {
            builder.Append('}');
        }

        using var document = System.Text.Json.JsonDocument.Parse(
            builder.ToString(),
            new System.Text.Json.JsonDocumentOptions { MaxDepth = depth + 16 });
        return document.RootElement.Clone();
    }
}
