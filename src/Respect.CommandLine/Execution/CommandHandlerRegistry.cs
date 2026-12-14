using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Maps a command's stable identifier to the code that runs it.
/// </summary>
/// <remarks>
/// <para>
/// This is the other half of the central decision: a descriptor is data and carries no delegate,
/// so the delegate has to live somewhere, and it lives here, keyed by <see cref="CommandId"/>.
/// The split is what lets the same descriptor be served in this process, in another one, or by
/// nothing at all — a command declared by a plugin whose handler failed to load is a command that
/// still appears in help and reports a missing handler when invoked, rather than a startup crash.
/// </para>
/// <para>
/// Registration is last-wins. A plugin reloading its handlers must not have to unregister first,
/// and the guard against a plugin hijacking a built-in is ownership: the host decides which
/// registry the application uses.
/// </para>
/// </remarks>
public sealed class CommandHandlerRegistry : ICommandHandlerResolver
{
    private readonly object _gate = new();
    private Dictionary<CommandId, ICommandHandler>? _handlers;
    private ImmutableArray<ICommandHandlerResolver> _resolvers = [];

    /// <summary>Gets the identifiers that currently have a handler, in no particular order.</summary>
    public ImmutableArray<CommandId> Ids
    {
        get
        {
            lock (_gate)
            {
                return _handlers is { Count: > 0 } handlers ? [.. handlers.Keys] : [];
            }
        }
    }

    /// <summary>
    /// Registers a handler.
    /// </summary>
    /// <param name="commandId">The command's identifier.</param>
    /// <param name="handler">The handler.</param>
    /// <returns>This registry, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    public CommandHandlerRegistry Add(CommandId commandId, ICommandHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_gate)
        {
            (_handlers ??= [])[commandId] = handler;
        }

        return this;
    }

    /// <summary>
    /// Registers a handler written as a delegate.
    /// </summary>
    /// <param name="commandId">The command's identifier.</param>
    /// <param name="handler">The delegate.</param>
    /// <returns>This registry, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    public CommandHandlerRegistry Add(
        CommandId commandId,
        Func<CommandContext, CancellationToken, ValueTask<CommandResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Add(commandId, new DelegateCommandHandler(handler));
    }

    /// <summary>
    /// Registers a synchronous handler that reports only an exit code.
    /// </summary>
    /// <param name="commandId">The command's identifier.</param>
    /// <param name="handler">The delegate; its return value becomes the exit code.</param>
    /// <returns>This registry, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    public CommandHandlerRegistry Add(CommandId commandId, Func<CommandContext, int> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Add(
            commandId,
            (context, _) => new ValueTask<CommandResult>(CommandResult.FromExitCode(handler(context))));
    }

    /// <summary>
    /// Removes a handler.
    /// </summary>
    /// <param name="commandId">The command's identifier.</param>
    /// <returns><see langword="true"/> if one was registered.</returns>
    public bool Remove(CommandId commandId)
    {
        lock (_gate)
        {
            return _handlers is { } handlers && handlers.Remove(commandId);
        }
    }

    /// <summary>
    /// Adds a whole resolver, consulted after the handlers registered by identifier.
    /// </summary>
    /// <param name="resolver">The resolver to consult.</param>
    /// <returns>A token whose disposal removes it again.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resolver"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// The counterpart of <see cref="CommandRegistry.RegisterSource"/>, and needed for the same
    /// reason: a plugin that arrives at run time owns the code behind its commands, and
    /// <see cref="ICommandHandlerResolver"/> cannot be enumerated, so a host cannot copy the
    /// handlers out of it one by one. It adds the plugin's resolver instead, and drops it on
    /// unload by disposing this token.
    /// </para>
    /// <para>
    /// Handlers registered by identifier win, so a host keeps the last word over what a plugin
    /// claims to run.
    /// </para>
    /// </remarks>
    public IDisposable AddResolver(ICommandHandlerResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);

        ImmutableInterlocked.Update(ref _resolvers, static (list, added) => list.Add(added), resolver);

        return new Registration(() =>
            ImmutableInterlocked.Update(ref _resolvers, static (list, removed) => list.Remove(removed), resolver));
    }

    /// <inheritdoc/>
    public bool TryResolve(CommandId commandId, out ICommandHandler? handler)
    {
        lock (_gate)
        {
            if (_handlers is { } handlers && handlers.TryGetValue(commandId, out handler))
            {
                return true;
            }
        }

        // Read once: a plugin may be unloading on another thread while a command is being
        // resolved, and a run already under way must not observe the list changing under it.
        foreach (var resolver in _resolvers)
        {
            if (resolver.TryResolve(commandId, out handler))
            {
                return true;
            }
        }

        handler = null;

        return false;
    }

    private sealed class Registration(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}

/// <summary>
/// An <see cref="ICommandHandler"/> over a delegate.
/// </summary>
internal sealed class DelegateCommandHandler(
    Func<CommandContext, CancellationToken, ValueTask<CommandResult>> handler) : ICommandHandler
{
    /// <inheritdoc/>
    public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
        => handler(context, cancellationToken);
}

/// <summary>
/// Resolves through several resolvers in order, first hit winning.
/// </summary>
internal sealed class CompositeHandlerResolver(params ICommandHandlerResolver[] resolvers) : ICommandHandlerResolver
{
    /// <inheritdoc/>
    public bool TryResolve(CommandId commandId, out ICommandHandler? handler)
    {
        foreach (var resolver in resolvers)
        {
            if (resolver.TryResolve(commandId, out handler))
            {
                return true;
            }
        }

        handler = null;
        return false;
    }
}
