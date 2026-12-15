using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Process.Tests;

public sealed class CommandWorkerTests
{
    [Fact]
    public async Task DescribeReturnsTheDeclaredCommandTree()
    {
        var descriptor = CommandBuilder.Create("worker.parent", "parent")
            .Summary("Parent command.")
            .Subcommand("worker.child", "child", child => child.Summary("Child command."))
            .Build();
        var worker = new CommandWorker([descriptor], new CommandHandlerRegistry());

        var (exit, frames) = await RunAsync(worker, new ProcessMessage { Type = "describe" });

        Assert.Equal(ExitCodes.Success, exit);
        var response = Assert.Single(frames);
        Assert.Equal("descriptors", response.Type);
        var command = Assert.Single(response.Commands!);
        Assert.Equal(descriptor, command);
        Assert.Equal("worker.child", Assert.Single(command.Subcommands).Id.Value);
    }

    [Fact]
    public async Task InvokeRunsTheHandlerAndStreamsOutputEventsBeforeTheResult()
    {
        var command = CommandBuilder.Create("worker.echo", "echo")
            .Option("count", option => option.Takes(ValueTypeRef.Int32).Default(1))
            .Option("loud", option => option.Short('l'))
            .Argument("name", argument => argument.Required())
            .Build();
        var handlers = new CommandHandlerRegistry();
        var services = new TestServices();
        var sawOptions = new List<bool>();

        handlers.Add(command.Id, (context, _) =>
        {
            sawOptions.Add(context.Output.IsMachineReadable);
            sawOptions.Add(context.Output.Width == 120);
            sawOptions.Add(ReferenceEquals(context.Services, services));

            var name = context.Values.GetValueOrDefault<string>("name");
            var count = context.Values.GetValueOrDefault<int>("count");
            var loud = context.Values.HasFlag("loud");

            context.Output.Write("pre");
            context.Output.WriteLine($"{name}:{count}:{loud}");
            context.Output.WriteError("err");
            context.Output.WriteErrorLine("errline");
            context.Output.WriteDiagnostic(Diagnostic.Warning(DiagnosticCodes.InvalidValue, "careful", "count"));
            context.Output.AddData("name", name);
            context.Output.AddData("count", count);

            return new ValueTask<CommandResult>(new CommandResult
            {
                ExitCode = 7,
                Diagnostics = [Diagnostic.Error(DiagnosticCodes.HandlerFailed, "returned", "echo")],
            });
        });

        var values = new TestValues()
            .Add("name", ValueSource.CommandLine, 1, "Ada")
            .Add("count", ValueSource.CommandLine, 1, 2)
            .Add("loud", ValueSource.CommandLine, 3, true)
            .WithUnparsed("tail");

        var worker = new CommandWorker([command], handlers, services);
        var request = new ProcessMessage
        {
            Type = "invoke",
            Id = "r1",
            CommandId = command.Id.Value,
            CommandPath = ["echo"],
            RawArguments = ["echo", "Ada", "-lll", "--count", "2"],
            Values = ProcessValueCodec.Encode(values),
            Output = new ProcessOutputSettings { IsMachineReadable = true, SupportsColor = false, Width = 120 },
        };

        var (exit, frames) = await RunAsync(worker, request);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([true, true, true], sawOptions);
        Assert.Equal("write", frames[0].Type);
        Assert.Equal("pre", frames[0].Text);
        Assert.Equal("writeLine", frames[1].Type);
        Assert.Equal("Ada:2:True", frames[1].Text);
        Assert.Equal("writeError", frames[2].Type);
        Assert.Equal("err", frames[2].Text);
        Assert.Equal("writeErrorLine", frames[3].Type);
        Assert.Equal("errline", frames[3].Text);
        Assert.Equal("diagnostic", frames[4].Type);
        Assert.Equal(DiagnosticCodes.InvalidValue, frames[4].Diagnostic!.Code);
        Assert.Equal("setData", frames[5].Type);
        Assert.Equal("Ada", frames[5].Data!["name"]!.GetValue<string>());
        Assert.Equal("setData", frames[6].Type);
        Assert.Equal(2, frames[6].Data!["count"]!.GetValue<int>());
        var result = frames[^1];
        Assert.Equal("result", result.Type);
        Assert.Equal("r1", result.Id);
        Assert.Equal(7, result.ExitCode);
        Assert.Equal(DiagnosticCodes.HandlerFailed, Assert.Single(result.Diagnostics!).Code);
    }

    [Fact]
    public async Task InlineSubcommandInvocationResolvesTheSubcommandDescriptor()
    {
        var parent = CommandBuilder.Create("worker.parent", "parent")
            .Summary("Parent.")
            .Subcommand("worker.parent.child", "child", child => child.Summary("Child."))
            .Build();
        var child = Assert.Single(parent.Subcommands);
        var handlers = new CommandHandlerRegistry();
        CommandId? seenId = null;
        ImmutableArray<string> seenPath = default;

        handlers.Add(child.Id, context =>
        {
            seenId = context.Descriptor.Id;
            seenPath = context.CommandPath;
            return 0;
        });

        var worker = new CommandWorker([parent], handlers);
        var request = new ProcessMessage
        {
            Type = "invoke",
            Id = "1",
            CommandId = child.Id.Value,
            CommandPath = ["parent", "child"],
        };

        var (exit, frames) = await RunAsync(worker, request);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(child.Id, seenId);
        Assert.Equal(["parent", "child"], seenPath);
        Assert.Equal(0, Assert.Single(frames).ExitCode);
    }

    [Fact]
    public async Task MissingHandlerReturnsNoHandlerDiagnostic()
    {
        var command = CommandBuilder.Create("worker.orphan", "orphan").Summary("No handler.").Build();
        var worker = new CommandWorker([command], new CommandHandlerRegistry());

        var (_, frames) = await RunAsync(worker, new ProcessMessage
        {
            Type = "invoke",
            Id = "1",
            CommandId = command.Id.Value,
        });

        var result = Assert.Single(frames);
        Assert.Equal("result", result.Type);
        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        Assert.Equal(DiagnosticCodes.NoHandler, Assert.Single(result.Diagnostics!).Code);
    }

    [Fact]
    public async Task HandlerExceptionBecomesHandlerFailedAndTheWorkerKeepsServing()
    {
        var command = CommandBuilder.Create("worker.fail", "fail").Summary("Fail.").Build();
        var handlers = new CommandHandlerRegistry();
        handlers.Add(command.Id, (CommandContext _, CancellationToken _) =>
            throw new InvalidOperationException("boom"));
        var worker = new CommandWorker([command], handlers);

        var (exit, frames) = await RunAsync(
            worker,
            new ProcessMessage { Type = "invoke", Id = "1", CommandId = command.Id.Value },
            new ProcessMessage { Type = "describe" });

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(2, frames.Length);
        Assert.Equal("result", frames[0].Type);
        Assert.Equal(ExitCodes.Failure, frames[0].ExitCode);
        var diagnostic = Assert.Single(frames[0].Diagnostics!);
        Assert.Equal(DiagnosticCodes.HandlerFailed, diagnostic.Code);
        Assert.Contains("InvalidOperationException", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("boom", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal("descriptors", frames[1].Type);
        Assert.Single(frames[1].Commands!);
    }

    [Fact]
    public async Task HandlerCallsTheHostThroughTheScopedChannel()
    {
        var command = CommandBuilder.Create("worker.ask", "ask")
            .Argument("question", argument => argument.Required())
            .Build();
        var handlers = new CommandHandlerRegistry();
        var available = false;
        handlers.Add(command.Id, async (context, cancellationToken) =>
        {
            available = ProcessHost.IsAvailable;
            var answer = await ProcessHost.CallAsync(
                "host.answer",
                new JsonObject { ["question"] = context.Values.GetValueOrDefault<string>("question") },
                cancellationToken);
            context.Output.WriteLine(answer is null ? "(no answer)" : answer.GetValue<string>());
            return CommandResult.Success;
        });

        var worker = new CommandWorker([command], handlers);
        var request = ProcessProtocol.Serialize(new ProcessMessage
        {
            Type = "invoke",
            Id = "1",
            CommandId = command.Id.Value,
            CommandPath = ["ask"],
            Values = ProcessValueCodec.Encode(
                new TestValues().Add("question", ValueSource.CommandLine, 1, "Who?")),
        });
        var response = ProcessProtocol.Serialize(new ProcessMessage
        {
            Type = "hostCallResult",
            Id = "host-1",
            Payload = JsonValue.Create("Ada"),
        });

        Assert.False(ProcessHost.IsAvailable);
        var (exit, frames) = await RunLinesAsync(worker, request, response);
        Assert.False(ProcessHost.IsAvailable);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.True(available);
        Assert.Equal(3, frames.Length);
        Assert.Equal("hostCall", frames[0].Type);
        Assert.Equal("host-1", frames[0].Id);
        Assert.Equal("host.answer", frames[0].Method);
        Assert.Equal("Who?", frames[0].Payload!["question"]!.GetValue<string>());
        Assert.Equal("writeLine", frames[1].Type);
        Assert.Equal("Ada", frames[1].Text);
        Assert.Equal("result", frames[2].Type);
        Assert.Equal(0, frames[2].ExitCode);
    }

    [Fact]
    public async Task HostCallErrorFailsTheHandlerAndTheWorkerKeepsServing()
    {
        var command = CommandBuilder.Create("worker.ask", "ask").Build();
        var handlers = new CommandHandlerRegistry();
        handlers.Add(command.Id, async (context, cancellationToken) =>
        {
            await ProcessHost.CallAsync("host.answer", cancellationToken: cancellationToken);
            return CommandResult.Success;
        });

        var worker = new CommandWorker([command], handlers);
        var request = ProcessProtocol.Serialize(new ProcessMessage
        {
            Type = "invoke",
            Id = "1",
            CommandId = command.Id.Value,
        });
        var response = ProcessProtocol.Serialize(new ProcessMessage
        {
            Type = "error",
            Id = "host-1",
            Message = "the host refused the call",
        });

        var (exit, frames) = await RunLinesAsync(
            worker,
            request,
            response,
            ProcessProtocol.Serialize(new ProcessMessage { Type = "describe" }));

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(3, frames.Length);
        Assert.Equal("hostCall", frames[0].Type);
        Assert.Equal("result", frames[1].Type);
        Assert.Equal(ExitCodes.Failure, frames[1].ExitCode);
        var diagnostic = Assert.Single(frames[1].Diagnostics!);
        Assert.Equal(DiagnosticCodes.HandlerFailed, diagnostic.Code);
        Assert.Contains("the host refused the call", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal("descriptors", frames[2].Type);
    }

    [Fact]
    public async Task AddDataAfterANonObjectPayloadFailsLikeConsoleOutput()
    {
        var command = CommandBuilder.Create("worker.data", "data").Summary("Data.").Build();
        var handlers = new CommandHandlerRegistry();
        handlers.Add(command.Id, context =>
        {
            context.Output.SetData(new JsonArray(JsonValue.Create(1), JsonValue.Create(2)));
            context.Output.AddData("x", 1);
            return 0;
        });
        var worker = new CommandWorker([command], handlers);

        var (_, frames) = await RunAsync(worker, new ProcessMessage
        {
            Type = "invoke",
            Id = "1",
            CommandId = command.Id.Value,
        });

        Assert.Equal("setData", frames[0].Type);
        var result = frames[^1];
        Assert.Equal("result", result.Type);
        Assert.Equal(ExitCodes.Failure, result.ExitCode);
        var diagnostic = Assert.Single(result.Diagnostics!);
        Assert.Equal(DiagnosticCodes.HandlerFailed, diagnostic.Code);
        Assert.Contains("AddData needs an object payload", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownCommandAndMalformedRequestsProduceErrorFrames()
    {
        var command = CommandBuilder.Create("worker.ok", "ok").Summary("Ok.").Build();
        var worker = new CommandWorker([command], new CommandHandlerRegistry());

        var (exit, frames) = await RunAsync(
            worker,
            new ProcessMessage { Type = "invoke", Id = "1", CommandId = "worker.missing" },
            new ProcessMessage { Type = "invoke", Id = "2" },
            new ProcessMessage { Type = "invoke", Id = "3", CommandId = "not an id!" });

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(3, frames.Length);
        Assert.All(frames, frame => Assert.Equal("error", frame.Type));
        Assert.Contains("does not declare", frames[0].Message, StringComparison.Ordinal);
        Assert.Equal("1", frames[0].Id);
        Assert.Contains("missing commandId", frames[1].Message, StringComparison.Ordinal);
        Assert.Contains("Invalid commandId", frames[2].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedValuesProduceAnErrorFrame()
    {
        var command = CommandBuilder.Create("worker.value", "value")
            .Option("count", option => option.Takes(ValueTypeRef.Int32))
            .Build();
        var worker = new CommandWorker([command], new CommandHandlerRegistry());
        var request = new ProcessMessage
        {
            Type = "invoke",
            Id = "1",
            CommandId = command.Id.Value,
            Values = new ProcessBoundValues
            {
                Entries =
                [
                    new ProcessBoundValue
                    {
                        Name = "count",
                        Source = ValueSource.CommandLine,
                        Occurrences = 1,
                        Values = [new ProcessScalar { Kind = "int", Text = "oops" }],
                    },
                ],
            },
        };

        var (_, frames) = await RunAsync(worker, request);

        var error = Assert.Single(frames);
        Assert.Equal("error", error.Type);
        Assert.Contains("Could not read the invocation's values", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedJsonWrongProtocolAndUnknownTypeAreReportedAndTheLoopContinues()
    {
        var command = CommandBuilder.Create("worker.ok", "ok").Summary("Ok.").Build();
        var worker = new CommandWorker([command], new CommandHandlerRegistry());

        var (exit, frames) = await RunLinesAsync(
            worker,
            "not json",
            ProcessProtocol.Serialize(new ProcessMessage { Protocol = 2, Type = "describe" }),
            ProcessProtocol.Serialize(new ProcessMessage { Type = "mystery" }),
            ProcessProtocol.Serialize(new ProcessMessage { Type = "describe" }));

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(4, frames.Length);
        Assert.Equal("error", frames[0].Type);
        Assert.Contains("Invalid JSON frame", frames[0].Message, StringComparison.Ordinal);
        Assert.Equal("error", frames[1].Type);
        Assert.Contains("Unsupported protocol version 2", frames[1].Message, StringComparison.Ordinal);
        Assert.Equal("error", frames[2].Type);
        Assert.Contains("mystery", frames[2].Message, StringComparison.Ordinal);
        Assert.Equal("descriptors", frames[3].Type);
    }

    [Fact]
    public async Task AHostCallThatOutlivesTheHandlerFailsWithAClosedChannelError()
    {
        var command = CommandBuilder.Create("worker.late", "late").Build();
        var handlers = new CommandHandlerRegistry();
        var availableAtStart = false;
        Task<Exception?>? late = null;
        handlers.Add(command.Id, (context, _) =>
        {
            availableAtStart = ProcessHost.IsAvailable;
            late = Task.Run(async () =>
            {
                await Task.Delay(50, Token);
                try
                {
                    await ProcessHost.CallAsync("late.call");
                    return null;
                }
                catch (Exception exception)
                {
                    return exception;
                }
            });
            return new ValueTask<CommandResult>(CommandResult.Success);
        });
        var worker = new CommandWorker([command], handlers);

        var (exit, frames) = await RunAsync(worker, new ProcessMessage
        {
            Type = "invoke",
            Id = "1",
            CommandId = command.Id.Value,
        });

        Assert.Equal(ExitCodes.Success, exit);
        Assert.True(availableAtStart);
        Assert.Equal("result", frames[^1].Type);
        var failure = await late!.WaitAsync(TimeSpan.FromSeconds(5), Token);
        var invalid = Assert.IsType<InvalidOperationException>(failure);
        Assert.Contains("closed", invalid.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnOversizedOutputEventIsSplitIntoProtocolSizedChunks()
    {
        const int length = 200_000;
        var command = CommandBuilder.Create("worker.loud", "loud").Build();
        var handlers = new CommandHandlerRegistry();
        handlers.Add(command.Id, context =>
        {
            context.Output.WriteLine(new string('x', length));
            return 0;
        });
        var worker = new CommandWorker([command], handlers);

        var (exit, frames) = await RunAsync(worker, new ProcessMessage
        {
            Type = "invoke",
            Id = "1",
            CommandId = command.Id.Value,
        });

        Assert.Equal(ExitCodes.Success, exit);
        var output = frames.Where(frame => frame.Type is "write" or "writeLine").ToArray();
        Assert.True(output.Length > 1);
        Assert.All(output, frame => Assert.True(frame.Text!.Length <= 64 * 1024));
        Assert.Equal(length, output.Sum(frame => frame.Text!.Length));
        Assert.Equal("writeLine", output[^1].Type);
        Assert.Equal(0, frames[^1].ExitCode);
    }

    [Fact]
    public async Task AWriteFailureOnTheWorkerOutputReturnsFailure()
    {
        var command = CommandBuilder.Create("worker.write", "write").Build();
        var handlers = new CommandHandlerRegistry();
        handlers.Add(command.Id, context =>
        {
            context.Output.WriteLine("hello");
            return 0;
        });
        var worker = new CommandWorker([command], handlers);
        var request = ProcessProtocol.Serialize(new ProcessMessage
        {
            Type = "invoke",
            Id = "1",
            CommandId = command.Id.Value,
        });

        using var input = new MemoryStream(Encoding.UTF8.GetBytes(request + "\n"));
        using var output = new ThrowingWriteStream();
        var exit = await worker.RunAsync(input, output, Token);

        Assert.Equal(ExitCodes.Failure, exit);
    }

    [Fact]
    public void ProtocolRejectsMissingRequiredFieldsAndWhitespaceTypes()
    {
        Assert.Throws<ProcessProtocolException>(() => ProcessProtocol.Deserialize("{}"));
        Assert.Throws<ProcessProtocolException>(() => ProcessProtocol.Deserialize("{\"type\":\"describe\"}"));
        Assert.Throws<ProcessProtocolException>(() => ProcessProtocol.Deserialize("{\"protocol\":1,\"type\":\"  \"}"));
    }

    [Fact]
    public void EncodingAcceptsAFrameExactlyAtTheLimitAndRejectsOneByteMore()
    {
        var empty = ProcessProtocol.Encode(new ProcessMessage { Type = "writeLine", Text = string.Empty });
        var exactLength = ProcessProtocol.MaxFrameBytes - 1 - empty.Length;
        var exact = ProcessProtocol.Encode(new ProcessMessage
        {
            Type = "writeLine",
            Text = new string('x', exactLength),
        });

        Assert.Equal(ProcessProtocol.MaxFrameBytes - 1, exact.Length);
        Assert.Throws<ProcessProtocolException>(() => ProcessProtocol.Encode(new ProcessMessage
        {
            Type = "writeLine",
            Text = new string('x', exactLength + 1),
        }));
    }

    [Fact]
    public async Task OversizedFrameStopsTheWorkerWithUsageError()
    {
        var command = CommandBuilder.Create("worker.ok", "ok").Summary("Ok.").Build();
        var worker = new CommandWorker([command], new CommandHandlerRegistry());
        var oversized = new byte[ProcessProtocol.MaxFrameBytes + 16];
        Array.Fill(oversized, (byte)'x');
        oversized[^1] = (byte)'\n';

        using var input = new MemoryStream(oversized);
        using var output = new MemoryStream();
        var exit = await worker.RunAsync(input, output, TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, exit);
        var response = ProcessProtocol.Deserialize(
            Encoding.UTF8.GetString(output.ToArray()).TrimEnd('\n'));
        Assert.Equal("error", response.Type);
        Assert.Contains("exceeds", response.Message, StringComparison.Ordinal);
    }


    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<(int Exit, ProcessMessage[] Frames)> RunAsync(
        CommandWorker worker,
        params ProcessMessage[] requests)
        => await RunLinesAsync(worker, [.. requests.Select(ProcessProtocol.Serialize)]);

    private static async Task<(int Exit, ProcessMessage[] Frames)> RunLinesAsync(
        CommandWorker worker,
        params string[] lines)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n"));
        using var output = new MemoryStream();
        var exit = await worker.RunAsync(input, output, Token);
        var raw = Encoding.UTF8.GetString(output.ToArray());
        var frames = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(ProcessProtocol.Deserialize)
            .ToArray();

        return (exit, frames);
    }
    private sealed class TestServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class ThrowingWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => throw new IOException("worker output closed");

        public override void Write(ReadOnlySpan<byte> buffer)
            => throw new IOException("worker output closed");
    }
}
