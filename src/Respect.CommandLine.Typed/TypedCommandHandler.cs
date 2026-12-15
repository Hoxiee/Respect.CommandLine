namespace Respect.CommandLine.Typed;

/// <summary>
/// Adapts an <see cref="ITypedCommandHandler{TArgs}"/> to the untyped <see cref="ICommandHandler"/> contract.
/// </summary>
/// <typeparam name="TArgs">The generated arguments type.</typeparam>
/// <remarks>
/// Binding happens immediately before the typed handler runs. A binder mismatch becomes a usage
/// error carrying the generated <see cref="Diagnostic"/>, so no handler code runs with invalid
/// or missing arguments.
/// </remarks>
public sealed class TypedCommandHandler<TArgs> : ICommandHandler
    where TArgs : class, ITypedCommand<TArgs>
{
    private readonly ITypedCommandHandler<TArgs> _handler;

    /// <summary>Initializes the adapter with the typed handler.</summary>
    /// <param name="handler">The typed handler to invoke after binding.</param>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    public TypedCommandHandler(ITypedCommandHandler<TArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _handler = handler;
    }

    /// <summary>
    /// Binds the invocation values and runs the typed handler.
    /// </summary>
    /// <param name="context">The invocation context.</param>
    /// <param name="cancellationToken">Signalled when the invocation is cancelled.</param>
    /// <returns>The handler result, or a usage error when binding fails.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!TArgs.TryBind(context.Values, out var arguments, out var diagnostic))
        {
            var failure = diagnostic ?? Diagnostic.Error(
                DiagnosticCodes.InvalidValue,
                "The command arguments could not be bound.");

            return ValueTask.FromResult(CommandResult.Failure(failure, ExitCodes.UsageError));
        }

        return _handler.ExecuteAsync(arguments, context, cancellationToken);
    }
}
