using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// Executes commands in a child process over the stdio protocol.
/// </summary>
/// <remarks>
/// <para>
/// One worker process is started per invocation. The host has already routed, parsed, and bound
/// the command line, so the worker receives the command id, the parsed path, the raw arguments,
/// and the bound values in typed form. Output events stream back into the invocation's
/// <see cref="IOutput"/> as they happen, which means <c>--json</c>, prose redirection, diagnostics,
/// and structured data keep behaving the same as they do in process.
/// </para>
/// <para>
/// The worker is trusted code, the same as a plugin. The transport is a boundary for isolation
/// and process lifecycle, not a sandbox; apply operating-system restrictions if the worker is not
/// trustworthy. Cancellation kills the worker's process tree.
/// </para>
/// </remarks>
public sealed class ProcessInvoker : ICommandInvoker
{
    private readonly ProcessStartInfo _startInfo;

    /// <summary>
    /// Creates an invoker for a named worker.
    /// </summary>
    /// <param name="targetName">The worker name used in <see cref="ProcessInvocationTargets.For"/>.</param>
    /// <param name="startInfo">
    /// How to start the worker. The template is cloned for every invocation; output, error, and
    /// input redirection are enabled on the clone.
    /// </param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="targetName"/> or <paramref name="startInfo"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="targetName"/> is empty or not a valid target name.</exception>
    public ProcessInvoker(string targetName, ProcessStartInfo startInfo)
    {
        Target = ProcessInvocationTargets.For(targetName);
        ArgumentNullException.ThrowIfNull(startInfo);
        _startInfo = startInfo;
    }

    /// <summary>Gets the full invocation target this invoker answers to.</summary>
    public string Target { get; }

    /// <summary>
    /// Gets the callback that answers worker-to-host calls, or <see langword="null"/> when the
    /// worker cannot call back into the host.
    /// </summary>
    /// <remarks>
    /// A worker handler reaches this callback through <see cref="ProcessHost.CallAsync"/>.
    /// The callback runs in the host while the worker waits, and its return value or error is sent
    /// back over the same stdio session without ending the invocation.
    /// </remarks>
    public ProcessHostCallHandler? HostCallHandler { get; init; }

    /// <summary>
    /// Gets an optional wall-clock limit for one invocation, or <see langword="null"/> for no
    /// limit.
    /// </summary>
    /// <remarks>
    /// A non-positive value is treated as no limit. When the limit expires the worker's process
    /// tree is killed and the invocation fails with <see cref="DiagnosticCodes.TransportFailed"/>;
    /// a caller's cancellation still reports <see cref="ExitCodes.Cancelled"/> instead.
    /// </remarks>
    public TimeSpan? Timeout { get; init; }

    /// <inheritdoc/>
    /// <remarks>
    /// Matches by target only. A command whose identifier the worker does not declare is caught by
    /// the worker's error frame and reported as <see cref="DiagnosticCodes.TransportFailed"/>.
    /// </remarks>
    public bool CanInvoke(CommandId commandId, string invocationTarget)
        => string.Equals(invocationTarget, Target, StringComparison.Ordinal);

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public async ValueTask<CommandResult> InvokeAsync(CommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (cancellationToken.IsCancellationRequested)
        {
            return Cancelled(context);
        }

        using var timeoutSource = CreateTimeoutSource(Timeout);
        using var linkedSource = timeoutSource is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        var token = linkedSource?.Token ?? cancellationToken;

        ProcessBoundValues values;

        try
        {
            values = ProcessValueCodec.Encode(context.Values);
        }
        catch (NotSupportedException exception)
        {
            return Failure(
                context.Descriptor.Name,
                $"The command cannot be sent to worker '{Target}': {exception.Message}");
        }

        var request = new ProcessMessage
        {
            Protocol = ProcessProtocol.Version,
            Type = "invoke",
            Id = "1",
            CommandId = context.Descriptor.Id.Value,
            CommandPath = [.. context.CommandPath],
            RawArguments = [.. context.RawArguments],
            Values = values,
            Output = new ProcessOutputSettings
            {
                IsMachineReadable = context.Output.IsMachineReadable,
                SupportsColor = context.Output.SupportsColor,
                Width = context.Output.Width,
            },
        };

        byte[] requestFrame;

        try
        {
            requestFrame = ProcessProtocol.Encode(request);
        }
        catch (Exception exception) when (exception is ProcessProtocolException or JsonException or NotSupportedException or InvalidOperationException)
        {
            return Failure(
                context.Descriptor.Name,
                $"The command cannot be sent to worker '{Target}': {exception.Message}");
        }

        WorkerProcess? worker = null;
        var completed = false;

        try
        {
            worker = WorkerProcess.Start(_startInfo);
            using var cancellationRegistration = token.Register(
                static state => ((WorkerProcess)state!).Kill(),
                worker);
            await worker.WriteFrameAsync(requestFrame, token).ConfigureAwait(false);

            while (true)
            {
                var line = await worker.ReadLineAsync(token).ConfigureAwait(false);

                if (line is null)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return Cancelled(context);
                    }

                    if (timeoutSource?.IsCancellationRequested == true)
                    {
                        return TimedOut(context);
                    }

                    var stderr = await worker.StopAsync().ConfigureAwait(false);
                    var detail = stderr.Length == 0 ? string.Empty : $": {stderr}";

                    return Failure(
                        context.Descriptor.Name,
                        $"Worker '{Target}' closed its output before returning a result{detail}.");
                }

                var message = ProcessProtocol.Deserialize(line);

                if (message.Protocol != ProcessProtocol.Version)
                {
                    throw new ProcessProtocolException(
                        $"Worker '{Target}' sent protocol version {message.Protocol}; expected {ProcessProtocol.Version}.");
                }

                switch (message.Type)
                {
                    case "write":
                        context.Output.Write(message.Text ?? string.Empty);
                        break;

                    case "writeLine":
                        context.Output.WriteLine(message.Text ?? string.Empty);
                        break;

                    case "writeError":
                        context.Output.WriteError(message.Text ?? string.Empty);
                        break;

                    case "writeErrorLine":
                        context.Output.WriteErrorLine(message.Text ?? string.Empty);
                        break;

                    case "diagnostic":
                        context.Output.WriteDiagnostic(ValidDiagnostic(message.Diagnostic));
                        break;

                    case "setData":
                        context.Output.SetData(message.Data);
                        break;

                    case "hostCall":
                        await AnswerHostCallAsync(worker, message, token).ConfigureAwait(false);
                        break;

                    case "error":
                        throw new ProcessProtocolException(message.Message ?? $"Worker '{Target}' reported an error.");

                    case "result":
                        if (message.ExitCode is not { } exitCode)
                        {
                            throw new ProcessProtocolException(
                                $"Worker '{Target}' returned a result without an exit code.");
                        }

                        var diagnostics = ValidDiagnostics(message.Diagnostics);
                        completed = true;
                        return new CommandResult
                        {
                            ExitCode = exitCode,
                            Data = message.Data,
                            NextCommands = ValidNextCommands(message.NextCommands),
                            Diagnostics = [.. diagnostics],
                        };

                    default:
                        throw new ProcessProtocolException(
                            $"Worker '{Target}' sent a '{ProcessProtocol.Limit(message.Type, 128)}' frame where an event or result was expected.");
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            worker?.Kill();
            return cancellationToken.IsCancellationRequested ? Cancelled(context) : TimedOut(context);
        }
        catch (Exception exception)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                worker?.Kill();
                return Cancelled(context);
            }

            if (timeoutSource?.IsCancellationRequested == true)
            {
                worker?.Kill();
                return TimedOut(context);
            }

            var message = exception.Message;

            if (worker is not null)
            {
                worker.Kill();
                var stderr = await worker.StopAsync().ConfigureAwait(false);

                if (stderr.Length > 0 && !message.Contains(stderr, StringComparison.Ordinal))
                {
                    message += $" ({stderr})";
                }
            }

            return Failure(context.Descriptor.Name, message);
        }
        finally
        {
            if (worker is not null)
            {
                worker.CloseInput();

                if (!completed && !worker.HasExited)
                {
                    worker.Kill();
                }

                _ = await worker.StopAsync().ConfigureAwait(false);
                worker.Dispose();
            }
        }
    }

    private async ValueTask AnswerHostCallAsync(
        WorkerProcess worker,
        ProcessMessage message,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message.Id) || string.IsNullOrWhiteSpace(message.Method))
        {
            throw new ProcessProtocolException(
                $"Worker '{Target}' sent a host call without an id or method.");
        }

        if (message.Id.Length > 1024 || message.Method.Length > 4096)
        {
            throw new ProcessProtocolException(
                $"Worker '{Target}' sent a host call with an overlong id or method.");
        }

        var callId = message.Id;
        var method = ProcessProtocol.Limit(message.Method, 256);

        JsonNode? result = null;
        string? error = null;
        var handler = HostCallHandler;

        if (handler is null)
        {
            error = $"Worker '{Target}' asked the host for '{method}', but no host call handler is installed.";
        }
        else
        {
            try
            {
                var pending = handler(message.Method, message.Payload, cancellationToken).AsTask();

                // Observe a late fault if this invocation abandons the handler because its token
                // fired. WaitAsync is what bounds a handler that ignores the token.
                _ = pending.ContinueWith(
                    static task => _ = task.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);

                result = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                error = $"{exception.GetType().Name}: {exception.Message}";
            }
        }

        byte[] frame;

        if (error is null)
        {
            try
            {
                frame = ProcessProtocol.Encode(new ProcessMessage
                {
                    Protocol = ProcessProtocol.Version,
                    Type = "hostCallResult",
                    Id = callId,
                    Payload = result,
                });
            }
            catch (Exception exception) when (exception is ProcessProtocolException or JsonException or NotSupportedException or InvalidOperationException)
            {
                error = $"The host call result could not be serialized: {exception.Message}";
                frame = [];
            }
        }
        else
        {
            frame = [];
        }

        if (error is not null || frame.Length == 0)
        {
            var text = LimitMessage(error ?? "The host call result could not be serialized.");
            frame = ProcessProtocol.Encode(new ProcessMessage
            {
                Protocol = ProcessProtocol.Version,
                Type = "error",
                Id = ProcessProtocol.Limit(callId, 1024),
                Message = text,
            });
        }

        await worker.WriteFrameAsync(frame, cancellationToken).ConfigureAwait(false);
    }

    private const int MaxDiagnosticFieldLength = 64 * 1024;
    private const int MaxDescriptorDepth = 32;
    private static readonly TimeSpan MaximumTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    internal static CancellationTokenSource? CreateTimeoutSource(TimeSpan? timeout)
    {
        if (timeout is not { } declared || declared <= TimeSpan.Zero)
        {
            return null;
        }

        if (declared > MaximumTimeout)
        {
            declared = MaximumTimeout;
        }

        return new CancellationTokenSource(declared);
    }

    private static string LimitMessage(string message)
        => ProcessProtocol.Limit(message, MaxDiagnosticFieldLength);

    internal static void ValidateDescriptorTree(CommandDescriptor command, string target)
    {
        var pending = new Stack<(CommandDescriptor Descriptor, int Depth)>();
        pending.Push((command, 1));

        while (pending.Count > 0)
        {
            var (descriptor, depth) = pending.Pop();

            if (depth > MaxDescriptorDepth)
            {
                throw new ProcessProtocolException(
                    $"Worker '{target}' described a command tree deeper than {MaxDescriptorDepth}.");
            }

            foreach (var option in descriptor.Options)
            {
                if (option is null)
                {
                    throw new ProcessProtocolException(
                        $"Worker '{target}' described a command with a null option.");
                }
            }

            foreach (var argument in descriptor.Arguments)
            {
                if (argument is null)
                {
                    throw new ProcessProtocolException(
                        $"Worker '{target}' described a command with a null argument.");
                }
            }

            foreach (var child in descriptor.Subcommands)
            {
                if (child is null)
                {
                    throw new ProcessProtocolException(
                        $"Worker '{target}' described a command with a null subcommand.");
                }

                pending.Push((child, depth + 1));
            }
        }
    }

    private Diagnostic ValidDiagnostic(Diagnostic? diagnostic)
        => ValidateDiagnostic(diagnostic, Target);

    internal static Diagnostic ValidateDiagnostic(Diagnostic? diagnostic, string target)
    {
        if (diagnostic is null)
        {
            throw new ProcessProtocolException(
                $"Worker '{target}' sent a diagnostic frame without a diagnostic.");
        }

        if (string.IsNullOrWhiteSpace(diagnostic.Code) || diagnostic.Message is null)
        {
            throw new ProcessProtocolException(
                $"Worker '{target}' sent a diagnostic without a code or message.");
        }

        if (!Enum.IsDefined(diagnostic.Severity))
        {
            throw new ProcessProtocolException(
                $"Worker '{target}' sent a diagnostic with an unknown severity.");
        }

        if (!diagnostic.Suggestions.IsDefault)
        {
            foreach (var suggestion in diagnostic.Suggestions)
            {
                if (suggestion is null)
                {
                    throw new ProcessProtocolException(
                        $"Worker '{target}' sent a diagnostic with a null suggestion.");
                }
            }
        }

        return diagnostic with
        {
            NextCommand = diagnostic.NextCommand is null
                ? null
                : ValidateNextCommand(diagnostic.NextCommand, target),
        };
    }

    private NextCommand ValidNextCommand(NextCommand? command)
        => ValidateNextCommand(command, Target);

    private static NextCommand ValidateNextCommand(NextCommand? command, string target)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.Command))
        {
            throw new ProcessProtocolException(
                $"Worker '{target}' sent a next-command hint without a command path.");
        }

        if (!command.Arguments.IsDefault)
        {
            foreach (var argument in command.Arguments)
            {
                if (argument is null)
                {
                    throw new ProcessProtocolException(
                        $"Worker '{target}' sent a next-command hint with a null argument.");
                }
            }
        }

        return command;
    }

    private Diagnostic[] ValidDiagnostics(Diagnostic[]? diagnostics)
    {
        if (diagnostics is null || diagnostics.Length == 0)
        {
            return [];
        }

        var validated = new Diagnostic[diagnostics.Length];

        for (var index = 0; index < diagnostics.Length; index++)
        {
            validated[index] = ValidDiagnostic(diagnostics[index]);
        }

        return validated;
    }

    private ImmutableArray<NextCommand> ValidNextCommands(NextCommand[]? commands)
    {
        if (commands is null || commands.Length == 0)
        {
            return [];
        }

        var validated = ImmutableArray.CreateBuilder<NextCommand>(commands.Length);

        foreach (var command in commands)
        {
            validated.Add(ValidNextCommand(command));
        }

        return validated.ToImmutable();
    }

    private CommandResult TimedOut(CommandContext context)
        => Failure(
            context.Descriptor.Name,
            $"Worker '{Target}' did not finish within {Timeout}.");

    /// <summary>
    /// Asks a worker to describe its commands, using a one-shot stdio session.
    /// </summary>
    internal static async ValueTask<CommandDescriptor[]> DescribeAsync(
        ProcessStartInfo startInfo,
        string target,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        WorkerProcess? worker = null;

        try
        {
            worker = WorkerProcess.Start(startInfo);
            using var cancellationRegistration = cancellationToken.Register(
                static state => ((WorkerProcess)state!).Kill(),
                worker);
            var describeFrame = ProcessProtocol.Encode(new ProcessMessage
            {
                Protocol = ProcessProtocol.Version,
                Type = "describe",
            });
            await worker.WriteFrameAsync(describeFrame, cancellationToken).ConfigureAwait(false);
            worker.CloseInput();

            while (true)
            {
                var line = await worker.ReadLineAsync(cancellationToken).ConfigureAwait(false);

                if (line is null)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var stderr = await worker.StopAsync().ConfigureAwait(false);
                    var detail = stderr.Length == 0 ? string.Empty : $": {stderr}";

                    throw new ProcessProtocolException(
                        $"Worker '{target}' closed its output without describing its commands{detail}.");
                }

                var message = ProcessProtocol.Deserialize(line);

                if (message.Protocol != ProcessProtocol.Version)
                {
                    throw new ProcessProtocolException(
                        $"Worker '{target}' sent protocol version {message.Protocol}; expected {ProcessProtocol.Version}.");
                }

                if (message.Type == "error")
                {
                    throw new ProcessProtocolException(message.Message ?? $"Worker '{target}' reported an error.");
                }

                if (message.Type != "descriptors")
                {
                    throw new ProcessProtocolException(
                        $"Worker '{target}' sent a '{message.Type}' frame where descriptors were expected.");
                }

                if (message.Commands is null)
                {
                    throw new ProcessProtocolException(
                        $"Worker '{target}' sent a descriptors frame without commands.");
                }

                var commands = message.Commands;

                foreach (var command in commands)
                {
                    if (command is null)
                    {
                        throw new ProcessProtocolException($"Worker '{target}' described a null command.");
                    }

                    ValidateDescriptorTree(command, target);
                }

                return commands;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            worker?.Kill();
            throw;
        }
        catch (Exception exception)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                worker?.Kill();
                cancellationToken.ThrowIfCancellationRequested();
            }

            var message = exception.Message;

            if (worker is not null)
            {
                worker.Kill();
                var stderr = await worker.StopAsync().ConfigureAwait(false);

                if (stderr.Length > 0 && !message.Contains(stderr, StringComparison.Ordinal))
                {
                    message += $" ({stderr})";
                }
            }

            throw new InvalidOperationException($"Could not describe worker '{target}': {message}", exception);
        }
        finally
        {
            if (worker is not null)
            {
                _ = await worker.StopAsync().ConfigureAwait(false);
                worker.Dispose();
            }
        }
    }

    private static CommandResult Failure(string target, string message)
        => CommandResult.Failure(Diagnostic.Error(DiagnosticCodes.TransportFailed, message, target));

    private static CommandResult Cancelled(CommandContext context)
        => new()
        {
            ExitCode = ExitCodes.Cancelled,
            Diagnostics =
            [
                Diagnostic.Error(
                    DiagnosticCodes.Cancelled,
                    "The command was interrupted before it finished.",
                    context.Descriptor.Name),
            ],
        };
}
