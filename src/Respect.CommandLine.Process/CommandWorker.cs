using System.Collections.Immutable;
using System.Text.Json;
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
    /// <returns>
    /// <see cref="ExitCodes.Success"/>, <see cref="ExitCodes.Failure"/> when the output stream
    /// cannot be written, or <see cref="ExitCodes.UsageError"/> after a fatal framing error.
    /// </returns>
    public async ValueTask<int> RunAsync()
        => await RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), CancellationToken.None).ConfigureAwait(false);

    /// <summary>
    /// Serves requests over the given streams until input closes.
    /// </summary>
    /// <param name="input">The request stream, one JSON frame per line.</param>
    /// <param name="output">The event stream, one JSON frame per line.</param>
    /// <param name="cancellationToken">Signalled to stop serving requests.</param>
    /// <returns>
    /// <see cref="ExitCodes.Success"/>, <see cref="ExitCodes.Failure"/> when the output stream
    /// cannot be written, or <see cref="ExitCodes.UsageError"/> after a fatal framing error.
    /// </returns>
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
        using var writer = new ProcessFrameWriter(output);

        try
        {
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
                        try
                        {
                            writer.Write(new ProcessMessage
                            {
                                Protocol = ProcessProtocol.Version,
                                Type = "descriptors",
                                Id = message.Id,
                                Commands = _commands,
                            });
                        }
                        catch (Exception exception) when (exception is ProcessProtocolException or JsonException or NotSupportedException or InvalidOperationException)
                        {
                            writer.Write(Error(message.Id, "The descriptors could not be sent: " + exception.Message));
                        }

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
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // The peer closed the pipe. Nothing can be reported to it, and exiting cleanly is
            // better than an unhandled exception that looks like a crash to the host.
            return ExitCodes.Failure;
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
            var commandPath = ValidateStrings(message.CommandPath, "commandPath");
            var rawArguments = ValidateStrings(message.RawArguments, "rawArguments");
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

        try
        {
            writer.Write(new ProcessMessage
            {
                Protocol = ProcessProtocol.Version,
                Type = "result",
                Id = message.Id,
                ExitCode = result.ExitCode,
                Data = result.Data,
                NextCommands = CleanNextCommands(result.NextCommands),
                Diagnostics = CleanDiagnostics(result.Diagnostics),
            });
        }
        catch (Exception exception) when (exception is ProcessProtocolException or JsonException or NotSupportedException or InvalidOperationException)
        {
            writer.Write(Error(message.Id, "The result frame could not be sent: " + exception.Message));
        }
    }

    private static ImmutableArray<string> ValidateStrings(string[]? values, string field)
    {
        if (values is null || values.Length == 0)
        {
            return [];
        }

        var builder = ImmutableArray.CreateBuilder<string>(values.Length);

        foreach (var value in values)
        {
            if (value is null)
            {
                throw new ProcessProtocolException($"Invoke request '{field}' contains a null entry.");
            }

            builder.Add(value);
        }

        return builder.MoveToImmutable();
    }

    private static Diagnostic[]? CleanDiagnostics(ImmutableArray<Diagnostic> diagnostics)
    {
        if (diagnostics.IsDefaultOrEmpty)
        {
            return null;
        }

        var cleaned = new List<Diagnostic>(diagnostics.Length);

        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic is not null)
            {
                cleaned.Add(diagnostic);
            }
        }

        return cleaned.Count == 0 ? null : [.. cleaned];
    }

    private static NextCommand[]? CleanNextCommands(ImmutableArray<NextCommand> commands)
    {
        if (commands.IsDefaultOrEmpty)
        {
            return null;
        }

        var cleaned = new List<NextCommand>(commands.Length);

        foreach (var command in commands)
        {
            if (command is not null)
            {
                cleaned.Add(command);
            }
        }

        return cleaned.Count == 0 ? null : [.. cleaned];
    }

    private static ProcessMessage Error(string? id, string message)
        => new()
        {
            Protocol = ProcessProtocol.Version,
            Type = "error",

            // A peer-controlled id or error text close to the frame limit must not make the
            // error frame itself too large to send; the transport turns that into a silent crash.
            Id = id is null ? null : ProcessProtocol.Limit(id, 1024),
            Message = ProcessProtocol.Limit(message, 16 * 1024),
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
                pending.Push(subcommand
                    ?? throw new ArgumentException(
                        $"Command '{command.Id.Value}' contains a null subcommand.",
                        nameof(commands)));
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
        // A single write event may not exceed the protocol's 1 MiB frame cap. Dividing prose into
        // bounded chunks keeps a large print from turning into a transport failure; 64K UTF-16
        // code units is at most ~384 KiB even when every character is JSON-escaped.
        private const int MaxTextChunkChars = 64 * 1024;

        private readonly object _gate = new();
        private JsonNode? _data;

        public bool IsMachineReadable => settings.IsMachineReadable;

        public bool SupportsColor => settings.SupportsColor;

        public int Width => settings.Width > 0 ? settings.Width : 80;

        public void Write(string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            WriteText(text, "write", "write");
        }

        public void WriteLine(string text = "")
        {
            ArgumentNullException.ThrowIfNull(text);
            WriteText(text, "write", "writeLine");
        }

        public void WriteError(string text)
        {
            ArgumentNullException.ThrowIfNull(text);
            WriteText(text, "writeError", "writeError");
        }

        public void WriteErrorLine(string text = "")
        {
            ArgumentNullException.ThrowIfNull(text);
            WriteText(text, "writeError", "writeErrorLine");
        }

        public void WriteDiagnostic(Diagnostic diagnostic)
        {
            ArgumentNullException.ThrowIfNull(diagnostic);
            WriteEvent(new ProcessMessage { Type = "diagnostic", Diagnostic = diagnostic });
        }

        public void SetData(JsonNode? payload)
        {
            JsonNode? copy;

            lock (_gate)
            {
                _data = payload?.DeepClone();
                copy = _data?.DeepClone();
            }

            WriteEvent(new ProcessMessage { Type = "setData", Data = copy });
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

            WriteEvent(new ProcessMessage { Type = "setData", Data = copy });
        }

        private void WriteText(string text, string prefixType, string finalType)
        {
            lock (_gate)
            {
                if (text.Length == 0)
                {
                    WriteEvent(new ProcessMessage { Type = finalType, Text = string.Empty });
                    return;
                }

                var offset = 0;

                while (offset < text.Length)
                {
                    var length = Math.Min(MaxTextChunkChars, text.Length - offset);

                    // Never split a surrogate pair across two frames; each half would become a
                    // replacement character in JSON and silently corrupt the handler's output.
                    if (offset + length < text.Length && char.IsHighSurrogate(text[offset + length - 1]))
                    {
                        length--;
                    }

                    var isLast = offset + length >= text.Length;

                    WriteEvent(new ProcessMessage
                    {
                        Type = isLast ? finalType : prefixType,
                        Text = text.Substring(offset, length),
                    });

                    offset += length;
                }
            }
        }

        private void WriteEvent(ProcessMessage message)
        {
            try
            {
                writer.Write(message);
            }
            catch (ProcessProtocolException exception)
            {
                throw new InvalidOperationException(exception.Message, exception);
            }
        }
    }
}
