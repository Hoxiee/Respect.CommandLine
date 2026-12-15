namespace Respect.CommandLine.Typed;

/// <summary>
/// The implementation of a typed command, receiving the bound arguments.
/// </summary>
/// <typeparam name="TArgs">The generated arguments type.</typeparam>
public interface ITypedCommandHandler<TArgs>
    where TArgs : class, ITypedCommand<TArgs>
{
    /// <summary>Executes the command with its bound arguments.</summary>
    /// <param name="arguments">The bound arguments.</param>
    /// <param name="context">The invocation context.</param>
    /// <param name="cancellationToken">Signalled when the invocation is cancelled.</param>
    /// <returns>The command result.</returns>
    ValueTask<CommandResult> ExecuteAsync(TArgs arguments, CommandContext context, CancellationToken cancellationToken);
}
