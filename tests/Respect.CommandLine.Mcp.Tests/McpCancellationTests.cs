using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Mcp.Tests;

public sealed class McpCancellationTests
{
    [Fact]
    public async Task CancellationNotificationStopsInFlightToolAndSuppressesItsResponse()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.wait",
                command => command.Summary("Wait forever."),
                async (context, token) =>
                {
                    started.TrySetResult();

                    try
                    {
                        await Task.Delay(Timeout.Infinite, token);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled.TrySetResult();
                        throw;
                    }

                    return 0;
                })
            .Build();

        var server = McpServer.Create(application);
        using var input = new AppendableInputStream();
        using var output = new MemoryStream();
        var runner = server.RunAsync(input, output, cancellationToken).AsTask();

        input.AppendLine(McpTestWire.ModernRequest(
            7,
            "tools/call",
            """{"name":"acme.wait","arguments":{}}"""));

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        input.AppendLine(McpTestWire.Notification(
            "notifications/cancelled",
            """{"requestId":7,"reason":"user stopped"}"""));

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        input.CompleteInput();

        var exitCode = await runner.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, Encoding.UTF8.GetString(output.ToArray()));
    }

    [Fact]
    public async Task EndOfInputLetsInFlightToolsFinishAndWriteTheirResponses()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.wait",
                command => command.Summary("Wait."),
                async (context, token) =>
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(token);
                    context.Output.AddData("done", true);
                    return 0;
                })
            .Build();

        var server = McpServer.Create(application);
        using var input = new AppendableInputStream();
        using var output = new MemoryStream();
        var runner = server.RunAsync(input, output, cancellationToken).AsTask();

        input.AppendLine(McpTestWire.ModernRequest(
            1,
            "tools/call",
            """{"name":"acme.wait","arguments":{}}"""));

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        input.CompleteInput();
        release.TrySetResult();

        var exitCode = await runner.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        Assert.Equal(0, exitCode);

        var text = Encoding.UTF8.GetString(output.ToArray());
        var message = JsonNode.Parse(text.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0])!.AsObject();
        Assert.Equal(1, (int?)message["id"]);
        Assert.True((bool?)message["result"]!["structuredContent"]!["data"]!["done"]);
    }
}
