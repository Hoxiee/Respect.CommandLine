using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// Hosts command handlers over the stdio protocol so a parent process can invoke them.
/// </summary>
/// <remarks>
/// <para>
/// The worker owns the descriptors and the handlers; the host owns routing, parsing, binding, and
/// the output envelope. A request carries a command id and the host's bound values; the worker
/// reconstructs a <see cref="CommandContext"/> whose <see cref="IOutput"/> streams events back to
/// the host. Prose, diagnostics, data, <c>--json</c> behavior, and exit codes therefore stay
/// identical to in-process execution without sharing any code beyond the command id.
/// </para>
/// <para>
/// The loop serves requests sequentially until standard input closes. Each request is answered
/// with zero or more output events followed by a single <c>result</c> or <c>error</c> frame.
/// While a handler runs, <see cref="ProcessHost.CallAsync"/> lets it call back into the host;
/// the host answers through <see cref="ProcessInvoker.HostCallHandler"/>.
/// Framing, the message shapes, and the value encoding are documented in
/// <c>docs/out-of-process.md</c>.
/// </para>
/// </remarks>
public sealed class CommandWorker
{
    private readonly CommandDescriptor[] _commands;
    private readonly Dictionary<CommandId, CommandDescriptor> _descriptors;
    private readonly ICommandHandlerResolver _handlers;
    private readonly IServiceProvider? _services;

    /// <summary>
    /// Creates a worker over the commands it declares.
    /// </summary>
    /// <param name="commands">
    /// The top-level command trees. Inline subcommands are indexed by their identifiers too, so a
    /// handler can be resolved for any command in the tree.
    /// </param>
    /// <param name="handlers">Resolves the handler for a command identifier.</param>
    /// <param name="services">The worker's service provider, passed through to handlers, or <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="commands"/> or <paramref name="handlers"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// A command entry is <see langword="null"/>, or two commands in the trees share an identifier.
    /// </exception>
    public CommandWorker(
        IReadOnlyList<CommandDescriptor> commands,
        ICommandHandlerResolver handlers,
        IServiceProvider? services = null)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(handlers);

        var array = new CommandDescriptor[commands.Count];

        for (var index = 0; index < array.Length; index++)
        {
            array[index] = commands[index]
                ?? throw new ArgumentException("Commands must not contain null.", nameof(commands));
        }

        _commands = array;
        _descriptors = Index(array);
        _handlers = handlers;
        _services = services;
    }

    /// <summary>
    /// Serves requests over the process's standard input and output until input closes.
    /// </summary>
    /// <returns><see cref="ExitCodes.Success"/>, or <see cref="ExitCodes.UsageError"/> after a fatal framing error.</returns>
    public async ValueTask<int> RunAsync()
        => await RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), CancellationToken.None).ConfigureAwait(false);

    /// <summary>
    /// Serves requests over the given streams until input closes.
    /// </summary>
    /// <param name="input">The request stream, one JSON frame per line.</param>
    /// <param name="output">The event stream, one JSON frame per line.</param>
    /// <param name="cancellationToken">Signalled to stop serving requests.</param>
    /// <returns><see cref="ExitCodes.Success"/>, or <see cref="ExitCodes.UsageError"/> after a fatal framing error.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> or <paramref name="output"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async ValueTask<int> RunAsync(
        Stream input,
        Stream output,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        var reader = new ProcessLineReader(input);
        var writer = new ProcessFrameWriter(output);

        while (true)
        {
            string? line;

            try
            {
                line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ProcessProtocolException exception)
            {
                writer.Write(Error(null, exception.Message));
                return ExitCodes.UsageError;
            }

            if (line is null)
            {
                return ExitCodes.Success;
            }

            ProcessMessage message;

            try
            {
                message = ProcessProtocol.Deserialize(line);
            }
            catch (ProcessProtocolException exception)
            {
                writer.Write(Error(null, exception.Message));
                continue;
            }

            if (message.Protocol != ProcessProtocol.Version)
            {
                writer.Write(Error(
                    message.Id,
                    $"Unsupported protocol version {message.Protocol}; this worker speaks {ProcessProtocol.Version}."));
                continue;
            }

            switch (message.Type)
            {
                case "describe":
                    writer.Write(new ProcessMessage
                    {
                        Protocol = ProcessProtocol.Version,
                        Type = "descriptors",
                        Id = message.Id,
                        Commands = _commands,
                    });
                    break;

                case "invoke":
                    await InvokeAsync(message, reader, writer, cancellationToken).ConfigureAwait(false);
                    break;

                default:
                    writer.Write(Error(message.Id, $"Unknown message type '{message.Type}'."));
                    break;
            }
        }
    }

    private async ValueTask InvokeAsync(
        ProcessMessage message,
        ProcessLineReader reader,
        ProcessFrameWriter writer,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message.CommandId))
        {
            writer.Write(Error(message.Id, "Invoke request is missing commandId."));
            return;
        }

        if (!CommandId.TryCreate(message.CommandId, out var commandId, out var error))
        {
            writer.Write(Error(message.Id, $"Invalid commandId '{message.CommandId}': {error}"));
            return;
        }

        if (!_descriptors.TryGetValue(commandId, out var descriptor))
        {
            writer.Write(Error(message.Id, $"The worker does not declare command '{message.CommandId}'."));
            return;
        }

        CommandContext context;

        try
        {
            ImmutableArray<string> commandPath = message.CommandPath is null ? [] : [.. message.CommandPath];
            ImmutableArray<string> rawArguments = message.RawArguments is null ? [] : [.. message.RawArguments];
            var values = ProcessValueCodec.Decode(message.Values);
            var output = new WorkerOutput(writer, message.Output ?? new ProcessOutputSettings());

            context = new CommandContext
            {
                Descriptor = descriptor,
                CommandPath = commandPath,
                Values = values,
                Output = output,
                Services = _services,
                RawArguments = rawArguments,
            };
        }
        catch (ProcessProtocolException exception)
        {
            writer.Write(Error(message.Id, $"Could not read the invocation's values: {exception.Message}"));
            return;
        }

        CommandResult result;

        if (!_handlers.TryResolve(commandId, out var handler) || handler is null)
        {
            result = CommandResult.Failure(Diagnostic.Error(
                DiagnosticCodes.NoHandler,
                $"No handler is registered for '{commandId.Value}'.",
                descriptor.Name));
        }
        else
        {
            using var hostScope = ProcessHost.Enter(reader, writer, cancellationToken);

            try
            {
                result = await handler.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                result = new CommandResult
                {
                    ExitCode = ExitCodes.Cancelled,
                    Diagnostics =
                    [
                        Diagnostic.Error(
                            DiagnosticCodes.Cancelled,
                            "The command was interrupted before it finished.",
                            descriptor.Name),
                    ],
                };
            }
            catch (Exception exception)
            {
                result = CommandResult.Failure(Diagnostic.Error(
                    DiagnosticCodes.HandlerFailed,
                    $"{descriptor.Name} failed: {exception.GetType().Name}: {exception.Message}",
                    descriptor.Name));
            }
        }

        writer.Write(new ProcessMessage
        {
            Protocol = ProcessProtocol.Version,
            Type = "result",
            Id = message.Id,
            ExitCode = result.ExitCode,
            Diagnostics = result.Diagnostics.IsDefaultOrEmpty ? null : [.. result.Diagnostics],
        });
    }

    private static ProcessMessage Error(string? id, string message)
        => new()
        {
            Protocol = ProcessProtocol.Version,
            Type = "error",
            Id = id,
            Message = message,
        };

    private static Dictionary<CommandId, CommandDescriptor> Index(CommandDescriptor[] commands)
    {
        var index = new Dictionary<CommandId, CommandDescriptor>();
        var pending = new Stack<CommandDescriptor>(commands);

        while (pending.Count > 0)
        {
            var command = pending.Pop();

            if (!index.TryAdd(command.Id, command))
            {
                throw new ArgumentException(
                    $"Two commands in the worker share the identifier '{command.Id.Value}'.",
                    nameof(commands));
            }

            foreach (var subcommand in command.Subcommands)
            {
                pending.Push(subcommand);
            }
        }

        return index;
    }

    /// <summary>
    /// The worker-side <see cref="IOutput"/>: every write becomes a protocol event, and structured
    /// data is mirrored locally so <see cref="AddData"/> rejects a non-object payload exactly as
    /// <see cref="ConsoleOutput"/> does in process.
    /// </summary>
    private sealed class WorkerOutput(ProcessFrameWriter writer, ProcessOutputSettings settings) : IOutput
    {
        private readonly object _gate = new();
        private JsonNode? _data;

        public bool IsMachineReadable => settings.IsMachineReadable;

        public bool SupportsColor => settings.SupportsColor;

        public int Width => settings.Width;

        public void Write(string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            writer.Write(new ProcessMessage { Type = "write", Text = text });
        }

        public void WriteLine(string text = "")
        {
            ArgumentNullException.ThrowIfNull(text);
            writer.Write(new ProcessMessage { Type = "writeLine", Text = text });
        }

        public void WriteError(string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            writer.Write(new ProcessMessage { Type = "writeError", Text = text });
        }

        public void WriteErrorLine(string text = "")
        {
            ArgumentNullException.ThrowIfNull(text);
            writer.Write(new ProcessMessage { Type = "writeErrorLine", Text = text });
        }

        public void WriteDiagnostic(Diagnostic diagnostic)
        {
            ArgumentNullException.ThrowIfNull(diagnostic);
            writer.Write(new ProcessMessage { Type = "diagnostic", Diagnostic = diagnostic });
        }

        public void SetData(JsonNode? payload)
        {
            JsonNode? copy;

            lock (_gate)
            {
                _data = payload?.DeepClone();
                copy = _data?.DeepClone();
            }

            writer.Write(new ProcessMessage { Type = "setData", Data = copy });
        }

        public void AddData(string key, JsonNode? value)
        {
            ArgumentNullException.ThrowIfNull(key);

            JsonNode? copy;

            lock (_gate)
            {
                if (_data is null)
                {
                    _data = new JsonObject();
                }

                if (_data is not JsonObject payload)
                {
                    throw new InvalidOperationException(
                        "AddData needs an object payload; this command already set one that is not an object.");
                }

                payload[key] = value?.DeepClone();
                copy = _data.DeepClone();
            }

            writer.Write(new ProcessMessage { Type = "setData", Data = copy });
        }
    }
}
