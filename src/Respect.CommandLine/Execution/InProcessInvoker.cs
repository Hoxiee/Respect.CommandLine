namespace Respect.CommandLine;

/// <summary>
/// Runs a command by calling its handler in this process.
/// </summary>
/// <remarks>
/// <para>
/// One implementation of <see cref="ICommandInvoker"/> among the ones a host may install. It is
/// deliberately unremarkable — resolve a handler, call it, translate what comes back — because the
/// interesting property is that the application talks only to the interface. A future invoker that
/// spawns a process and speaks the descriptor format over a pipe plugs in beside this one without
/// the core changing.
/// </para>
/// <para>
/// Exceptions are translated rather than propagated. A handler that throws is a bug, but the
/// contract a caller depends on is that a run produces an exit code and, in machine mode, exactly
/// one envelope; letting the exception escape would break that. <c>RethrowExceptions</c> exists for
/// tests and for a host that would rather crash than continue.
/// </para>
/// </remarks>
public sealed class InProcessInvoker : ICommandInvoker
{
    private readonly ICommandHandlerResolver _resolver;

    /// <summary>
    /// Creates an invoker over a resolver.
    /// </summary>
    /// <param name="resolver">Resolves a handler by command id.</param>
    /// <param name="rethrowExceptions">Whether a handler's exception should propagate.</param>
    /// <exception cref="ArgumentNullException"><paramref name="resolver"/> is <see langword="null"/>.</exception>
    public InProcessInvoker(ICommandHandlerResolver resolver, bool rethrowExceptions = false)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        _resolver = resolver;
        RethrowExceptions = rethrowExceptions;
    }

    /// <summary>Gets a value indicating whether a handler's exception propagates.</summary>
    public bool RethrowExceptions { get; }

    /// <inheritdoc/>
    /// <remarks>
    /// An empty target counts as in-process: a contribution that says nothing about how it should
    /// be invoked is asking for the default.
    /// </remarks>
    public bool CanInvoke(CommandId commandId, string invocationTarget)
        => (string.IsNullOrEmpty(invocationTarget) || invocationTarget == InvocationTargets.InProcess)
            && _resolver.TryResolve(commandId, out _);

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public ValueTask<CommandResult> InvokeAsync(CommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        ICommandHandler? handler;

        try
        {
            if (!_resolver.TryResolve(context.Descriptor.Id, out handler) || handler is null)
            {
                return ValueTask.FromResult(CommandResult.Failure(
                    Diagnostic.Error(
                        DiagnosticCodes.NoHandler,
                        $"No handler is registered for '{context.Descriptor.Id.Value}'.",
                        context.Descriptor.Name)));
            }
        }
        catch (Exception exception) when (!RethrowExceptions)
        {
            return ValueTask.FromResult(CommandResult.Failure(
                Diagnostic.Error(
                    DiagnosticCodes.HandlerFailed,
                    $"Resolving a handler for '{context.Descriptor.Name}' failed: " +
                    $"{exception.GetType().Name}: {exception.Message}",
                    context.Descriptor.Name)));
        }

        try
        {
            var execution = handler.ExecuteAsync(context, cancellationToken);

            if (execution.IsCompletedSuccessfully)
            {
                return execution;
            }

            return AwaitHandlerAsync(execution, context.Descriptor.Name);
        }
        catch (OperationCanceledException)
        {
            return ValueTask.FromResult(Cancelled(context.Descriptor.Name));
        }
        catch (Exception exception) when (!RethrowExceptions)
        {
            return ValueTask.FromResult(Failed(context.Descriptor.Name, exception));
        }
    }

    private async ValueTask<CommandResult> AwaitHandlerAsync(
        ValueTask<CommandResult> execution,
        string commandName)
    {
        try
        {
            return await execution.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled(commandName);
        }
        catch (Exception exception) when (!RethrowExceptions)
        {
            return Failed(commandName, exception);
        }
    }

    private static CommandResult Cancelled(string commandName)
        => new()
        {
            ExitCode = ExitCodes.Cancelled,
            Diagnostics =
            [
                Diagnostic.Error(
                    DiagnosticCodes.Cancelled,
                    "The command was interrupted before it finished.",
                    commandName),
            ],
        };

    private static CommandResult Failed(string commandName, Exception exception)
        => CommandResult.Failure(
            Diagnostic.Error(
                DiagnosticCodes.HandlerFailed,
                // The type name is in the message because "Object reference not set" without it is
                // unactionable, and a stack trace on standard error is not this layer's decision.
                $"{commandName} failed: {exception.GetType().Name}: {exception.Message}",
                commandName));
}
