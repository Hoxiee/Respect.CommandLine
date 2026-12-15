using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Maps a command's stable identifier to validators that run before its handler.
/// </summary>
/// <remarks>
/// Validators are executable code, so they live beside <see cref="CommandHandlerRegistry"/> and
/// outside <see cref="CommandDescriptor"/>. Registration is additive: several validators may
/// guard one command and all run in registration order. This registry is thread-safe; an
/// invocation takes a snapshot of the validators before running them.
/// </remarks>
public sealed class CommandValidatorRegistry
{
    private readonly object _gate = new();
    private Dictionary<CommandId, ImmutableArray<ICommandValidator>>? _validators;

    /// <summary>Gets the identifiers that currently have at least one validator.</summary>
    public ImmutableArray<CommandId> Ids
    {
        get
        {
            lock (_gate)
            {
                return _validators is { Count: > 0 } validators ? [.. validators.Keys] : [];
            }
        }
    }

    /// <summary>Registers a validator.</summary>
    /// <param name="commandId">The command's identifier.</param>
    /// <param name="validator">The validator.</param>
    /// <returns>This registry, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="validator"/> is <see langword="null"/>.</exception>
    public CommandValidatorRegistry Add(CommandId commandId, ICommandValidator validator)
    {
        ArgumentNullException.ThrowIfNull(validator);

        lock (_gate)
        {
            var map = _validators ??= [];
            map[commandId] = map.TryGetValue(commandId, out var existing)
                ? existing.Add(validator)
                : [validator];
        }

        return this;
    }

    /// <summary>Registers a synchronous validator written as a delegate.</summary>
    /// <param name="commandId">The command's identifier.</param>
    /// <param name="validator">The validator.</param>
    /// <returns>This registry, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="validator"/> is <see langword="null"/>.</exception>
    public CommandValidatorRegistry Add(CommandId commandId, Action<CommandValidationContext> validator)
    {
        ArgumentNullException.ThrowIfNull(validator);

        return Add(
            commandId,
            (context, _) =>
            {
                validator(context);
                return ValueTask.CompletedTask;
            });
    }

    /// <summary>Registers an asynchronous validator written as a delegate.</summary>
    /// <param name="commandId">The command's identifier.</param>
    /// <param name="validator">The validator.</param>
    /// <returns>This registry, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="validator"/> is <see langword="null"/>.</exception>
    public CommandValidatorRegistry Add(
        CommandId commandId,
        Func<CommandValidationContext, CancellationToken, ValueTask> validator)
    {
        ArgumentNullException.ThrowIfNull(validator);
        return Add(commandId, new DelegateCommandValidator(validator));
    }

    /// <summary>Removes every validator registered for a command.</summary>
    /// <param name="commandId">The command's identifier.</param>
    /// <returns><see langword="true"/> if at least one validator was registered.</returns>
    public bool Remove(CommandId commandId)
    {
        lock (_gate)
        {
            return _validators is { } validators && validators.Remove(commandId);
        }
    }

    internal bool TryGet(CommandId commandId, out ImmutableArray<ICommandValidator> validators)
    {
        lock (_gate)
        {
            if (_validators is { } map && map.TryGetValue(commandId, out validators))
            {
                return true;
            }
        }

        validators = [];
        return false;
    }
}

/// <summary>An <see cref="ICommandValidator"/> over a delegate.</summary>
internal sealed class DelegateCommandValidator(
    Func<CommandValidationContext, CancellationToken, ValueTask> validator) : ICommandValidator
{
    /// <inheritdoc/>
    public ValueTask ValidateAsync(CommandValidationContext context, CancellationToken cancellationToken)
        => validator(context, cancellationToken);
}
