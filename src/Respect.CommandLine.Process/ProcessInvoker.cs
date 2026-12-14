using System.Diagnostics;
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

        WorkerProcess? worker = null;
        var completed = false;

        try
        {
            worker = WorkerProcess.Start(_startInfo);
            using var cancellationRegistration = cancellationToken.Register(
                static state => ((WorkerProcess)state!).Kill(),
                worker);
            worker.Write(request);

            while (true)
            {
                var line = await worker.ReadLineAsync(cancellationToken).ConfigureAwait(false);

                if (line is null)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return Cancelled(context);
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
                        if (message.Diagnostic is null)
                        {
                            throw new ProcessProtocolException(
                                $"Worker '{Target}' sent a diagnostic frame without a diagnostic.");
                        }

                        context.Output.WriteDiagnostic(message.Diagnostic);
                        break;

                    case "setData":
                        context.Output.SetData(message.Data);
                        break;

                    case "hostCall":
                        await AnswerHostCallAsync(worker, message, cancellationToken).ConfigureAwait(false);
                        break;

                    case "error":
                        throw new ProcessProtocolException(message.Message ?? $"Worker '{Target}' reported an error.");

                    case "result":
                        if (message.ExitCode is not { } exitCode)
                        {
                            throw new ProcessProtocolException(
                                $"Worker '{Target}' returned a result without an exit code.");
                        }

                        completed = true;
                        return new CommandResult
                        {
                            ExitCode = exitCode,
                            Diagnostics = message.Diagnostics is { Length: > 0 } diagnostics ? [.. diagnostics] : [],
                        };

                    default:
                        throw new ProcessProtocolException(
                            $"Worker '{Target}' sent a '{message.Type}' frame where an event or result was expected.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            worker?.Kill();
            return Cancelled(context);
        }
        catch (Exception exception)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                worker?.Kill();
                return Cancelled(context);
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

        JsonNode? result = null;
        string? error = null;
        var handler = HostCallHandler;

        if (handler is null)
        {
            error = $"Worker '{Target}' asked the host for '{message.Method}', but no host call handler is installed.";
        }
        else
        {
            try
            {
                result = await handler(message.Method, message.Payload, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                error = exception.Message;
            }
        }

        worker.Write(error is null
            ? new ProcessMessage
            {
                Protocol = ProcessProtocol.Version,
                Type = "hostCallResult",
                Id = message.Id,
                Payload = result,
            }
            : new ProcessMessage
            {
                Protocol = ProcessProtocol.Version,
                Type = "error",
                Id = message.Id,
                Message = error,
            });
    }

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
            worker.Write(new ProcessMessage
            {
                Protocol = ProcessProtocol.Version,
                Type = "describe",
            });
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

                var commands = message.Commands ?? [];

                foreach (var command in commands)
                {
                    if (command is null)
                    {
                        throw new ProcessProtocolException($"Worker '{target}' described a null command.");
                    }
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
