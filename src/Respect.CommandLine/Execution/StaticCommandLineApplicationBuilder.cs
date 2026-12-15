using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Builds a <see cref="StaticCommandLineApplication"/> whose command tree is closed on
/// <see cref="Build"/>.
/// </summary>
/// <remarks>
/// <para>
/// The builder is the only mutable phase. It accepts root descriptors and handlers as plain
/// values, validates the whole tree when <see cref="Build"/> runs, and copies both into the
/// application. A builder that is kept and changed later cannot alter an application it already
/// built.
/// </para>
/// <para>
/// The common setup reads as one chain; uncommon <see cref="ApplicationOptions"/> settings use
/// <see cref="Configure"/> with a record <c>with</c> expression.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var app = StaticCommandLineApplication.Create("acme", "1.0.0")
///     .Summary("Acme developer tools.")
///     .Command("acme.build", build => build
///         .Summary("Compile a project.")
///         .Argument("project", argument => argument.Required()),
///         context =&gt;
///         {
///             context.Output.WriteLine($"Building {context.Values.GetValueOrDefault&lt;string&gt;("project")}.");
///             return 0;
///         })
///     .Build();
///
/// return await app.RunAsync(args);
/// </code>
/// </example>
public sealed class StaticCommandLineApplicationBuilder
{
    private readonly List<CommandDescriptor> _commands = [];
    private readonly Dictionary<CommandId, ICommandHandler> _handlers = [];
    private readonly List<(CommandId Id, Func<CommandCatalog, ICommandHandler> Factory)> _deferredHandlers = [];
    private readonly List<Action<StaticCommandLineApplication>> _builtCallbacks = [];
    private readonly Dictionary<CommandId, List<ICommandValidator>> _validators = [];
    private ApplicationOptions _options;

    internal StaticCommandLineApplicationBuilder(ApplicationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>Gets the options accumulated so far.</summary>
    public ApplicationOptions Options => _options;

    /// <summary>Sets the program name used in help, version output, and the synopsis.</summary>
    /// <param name="name">The program name.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Name(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        _options = _options with { Name = name };
        return this;
    }

    /// <summary>Sets the version reported by <c>--version</c>.</summary>
    /// <param name="version">The version text.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="version"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Version(string version)
    {
        ArgumentNullException.ThrowIfNull(version);
        _options = _options with { Version = version };
        return this;
    }

    /// <summary>Sets the one-line summary shown in root help.</summary>
    /// <param name="summary">The summary text.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="summary"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Summary(string summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        _options = _options with { Summary = summary };
        return this;
    }

    /// <summary>Sets the longer description shown in root help.</summary>
    /// <param name="description">The description text.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="description"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Description(string description)
    {
        ArgumentNullException.ThrowIfNull(description);
        _options = _options with { Description = description };
        return this;
    }

    /// <summary>Sets the service provider handed to handlers.</summary>
    /// <param name="services">The services, or <see langword="null"/> to remove them.</param>
    /// <returns>This builder.</returns>
    public StaticCommandLineApplicationBuilder Services(IServiceProvider? services)
    {
        _options = _options with { Services = services };
        return this;
    }

    /// <summary>Sets the writer standard output goes to, or <see langword="null"/> for the console.</summary>
    /// <param name="writer">The writer.</param>
    /// <returns>This builder.</returns>
    public StaticCommandLineApplicationBuilder StandardOutput(TextWriter? writer)
    {
        _options = _options with { StandardOutput = writer };
        return this;
    }

    /// <summary>Sets the writer standard error goes to, or <see langword="null"/> for the console.</summary>
    /// <param name="writer">The writer.</param>
    /// <returns>This builder.</returns>
    public StaticCommandLineApplicationBuilder StandardError(TextWriter? writer)
    {
        _options = _options with { StandardError = writer };
        return this;
    }

    /// <summary>Applies a record update to the application options.</summary>
    /// <param name="configure">The update function, usually an options <c>with</c> expression.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="configure"/> returned <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Configure(Func<ApplicationOptions, ApplicationOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _options = configure(_options)
            ?? throw new InvalidOperationException("The options configuration returned null.");
        return this;
    }

    /// <summary>Adds a root command without a handler, for a command group.</summary>
    /// <param name="command">The command descriptor.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(CommandDescriptor command)
    {
        ArgumentNullException.ThrowIfNull(command);
        _commands.Add(command);
        return this;
    }

    /// <summary>Adds a root command and its handler.</summary>
    /// <param name="command">The command descriptor.</param>
    /// <param name="handler">The handler.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(CommandDescriptor command, ICommandHandler handler)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(handler);
        AddHandler(command.Id, handler);
        _commands.Add(command);
        return this;
    }

    /// <summary>Adds a root command and a synchronous exit-code handler.</summary>
    /// <param name="command">The command descriptor.</param>
    /// <param name="handler">The handler; its return value becomes the exit code.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(CommandDescriptor command, Func<CommandContext, int> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Command(command, FromExitCode(handler));
    }

    /// <summary>Adds a root command and an asynchronous exit-code handler.</summary>
    /// <param name="command">The command descriptor.</param>
    /// <param name="handler">The handler; its return value becomes the exit code.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(
        CommandDescriptor command,
        Func<CommandContext, CancellationToken, ValueTask<int>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Command(command, FromExitCode(handler));
    }

    /// <summary>Adds a root command and an asynchronous result handler.</summary>
    /// <param name="command">The command descriptor.</param>
    /// <param name="handler">The handler.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(
        CommandDescriptor command,
        Func<CommandContext, CancellationToken, ValueTask<CommandResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Command(command, new DelegateCommandHandler(handler));
    }

    /// <summary>
    /// Adds a bare root command, building it from an identifier.
    /// </summary>
    /// <param name="id">The command identifier; its last segment becomes the command name.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(string id)
        => Command(BuildCommand(id, configure: null));

    /// <summary>
    /// Adds a bare root command, building it from an identifier and a configuration callback.
    /// </summary>
    /// <param name="id">The command identifier; its last segment becomes the default command name.</param>
    /// <param name="configure">Configures the command, or <see langword="null"/> for a bare leaf.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(string id, Action<CommandBuilder>? configure)
        => Command(BuildCommand(id, configure));

    /// <summary>Adds a root command built from its identifier and a handler.</summary>
    /// <param name="id">The command identifier; its last segment becomes the default command name.</param>
    /// <param name="handler">The handler; its return value becomes the exit code.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(string id, Func<CommandContext, int> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Command(BuildCommand(id, configure: null), FromExitCode(handler));
    }

    /// <summary>Adds a root command built from its identifier and an asynchronous exit-code handler.</summary>
    /// <param name="id">The command identifier; its last segment becomes the default command name.</param>
    /// <param name="handler">The handler; its return value becomes the exit code.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(
        string id,
        Func<CommandContext, CancellationToken, ValueTask<int>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Command(BuildCommand(id, configure: null), FromExitCode(handler));
    }

    /// <summary>Adds a root command built from its identifier and an asynchronous result handler.</summary>
    /// <param name="id">The command identifier; its last segment becomes the default command name.</param>
    /// <param name="handler">The handler.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(
        string id,
        Func<CommandContext, CancellationToken, ValueTask<CommandResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Command(BuildCommand(id, configure: null), new DelegateCommandHandler(handler));
    }

    /// <summary>Adds a root command built from its identifier and a handler object.</summary>
    /// <param name="id">The command identifier; its last segment becomes the default command name.</param>
    /// <param name="handler">The handler.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(string id, ICommandHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Command(BuildCommand(id, configure: null), handler);
    }

    /// <summary>Adds a configured root command and a synchronous exit-code handler.</summary>
    /// <param name="id">The command identifier; its last segment becomes the default command name.</param>
    /// <param name="configure">Configures the command.</param>
    /// <param name="handler">The handler; its return value becomes the exit code.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(
        string id,
        Action<CommandBuilder>? configure,
        Func<CommandContext, int> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Command(BuildCommand(id, configure), FromExitCode(handler));
    }

    /// <summary>Adds a configured root command and an asynchronous exit-code handler.</summary>
    /// <param name="id">The command identifier; its last segment becomes the default command name.</param>
    /// <param name="configure">Configures the command.</param>
    /// <param name="handler">The handler; its return value becomes the exit code.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(
        string id,
        Action<CommandBuilder>? configure,
        Func<CommandContext, CancellationToken, ValueTask<int>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Command(BuildCommand(id, configure), FromExitCode(handler));
    }

    /// <summary>Adds a configured root command and an asynchronous result handler.</summary>
    /// <param name="id">The command identifier; its last segment becomes the default command name.</param>
    /// <param name="configure">Configures the command.</param>
    /// <param name="handler">The handler.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(
        string id,
        Action<CommandBuilder>? configure,
        Func<CommandContext, CancellationToken, ValueTask<CommandResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Command(BuildCommand(id, configure), new DelegateCommandHandler(handler));
    }

    /// <summary>Adds a configured root command and a handler object.</summary>
    /// <param name="id">The command identifier; its last segment becomes the default command name.</param>
    /// <param name="configure">Configures the command.</param>
    /// <param name="handler">The handler.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="id"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Command(
        string id,
        Action<CommandBuilder>? configure,
        ICommandHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Command(BuildCommand(id, configure), handler);
    }

    /// <summary>Registers the handler for a command already added, usually an inline subcommand.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="handler">The handler.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="commandId"/> is empty or already has a handler.</exception>
    public StaticCommandLineApplicationBuilder Handler(CommandId commandId, ICommandHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        AddHandler(commandId, handler);
        return this;
    }

    /// <summary>Registers a synchronous exit-code handler for a command already added.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="handler">The handler; its return value becomes the exit code.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Handler(CommandId commandId, Func<CommandContext, int> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Handler(commandId, FromExitCode(handler));
    }

    /// <summary>Registers an asynchronous exit-code handler for a command already added.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="handler">The handler; its return value becomes the exit code.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Handler(
        CommandId commandId,
        Func<CommandContext, CancellationToken, ValueTask<int>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Handler(commandId, FromExitCode(handler));
    }

    /// <summary>Registers an asynchronous result handler for a command already added.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="handler">The handler.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Handler(
        CommandId commandId,
        Func<CommandContext, CancellationToken, ValueTask<CommandResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Handler(commandId, new DelegateCommandHandler(handler));
    }

    /// <summary>Registers the handler for a command already added, taking the identifier as a string.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="handler">The handler.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="commandId"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="commandId"/> is not a valid identifier or already has a handler.</exception>
    public StaticCommandLineApplicationBuilder Handler(string commandId, ICommandHandler handler)
    {
        ArgumentNullException.ThrowIfNull(commandId);
        ArgumentNullException.ThrowIfNull(handler);
        return Handler(new CommandId(commandId), handler);
    }

    /// <summary>Registers a synchronous exit-code handler for a command already added.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="handler">The handler; its return value becomes the exit code.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="commandId"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Handler(string commandId, Func<CommandContext, int> handler)
    {
        ArgumentNullException.ThrowIfNull(commandId);
        ArgumentNullException.ThrowIfNull(handler);
        return Handler(new CommandId(commandId), handler);
    }

    /// <summary>Registers an asynchronous exit-code handler for a command already added.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="handler">The handler; its return value becomes the exit code.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="commandId"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Handler(
        string commandId,
        Func<CommandContext, CancellationToken, ValueTask<int>> handler)
    {
        ArgumentNullException.ThrowIfNull(commandId);
        ArgumentNullException.ThrowIfNull(handler);
        return Handler(new CommandId(commandId), handler);
    }

    /// <summary>Registers an asynchronous result handler for a command already added.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="handler">The handler.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="commandId"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Handler(
        string commandId,
        Func<CommandContext, CancellationToken, ValueTask<CommandResult>> handler)
    {
        ArgumentNullException.ThrowIfNull(commandId);
        ArgumentNullException.ThrowIfNull(handler);
        return Handler(new CommandId(commandId), handler);
    }

    /// <summary>Registers a validator for a command already added.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="validator">The validator.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="validator"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="commandId"/> is empty.</exception>
    public StaticCommandLineApplicationBuilder Validator(CommandId commandId, ICommandValidator validator)
    {
        ArgumentNullException.ThrowIfNull(validator);

        if (commandId.IsEmpty)
        {
            throw new ArgumentException("A validator needs a non-empty command identifier.", nameof(commandId));
        }

        if (!_validators.TryGetValue(commandId, out var list))
        {
            list = [];
            _validators.Add(commandId, list);
        }

        list.Add(validator);
        return this;
    }

    /// <summary>Registers a synchronous validator written as a delegate.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="validator">The validator.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="validator"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Validator(
        CommandId commandId,
        Action<CommandValidationContext> validator)
    {
        ArgumentNullException.ThrowIfNull(validator);

        return Validator(
            commandId,
            (context, _) =>
            {
                validator(context);
                return ValueTask.CompletedTask;
            });
    }

    /// <summary>Registers an asynchronous validator written as a delegate.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="validator">The validator.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="validator"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Validator(
        CommandId commandId,
        Func<CommandValidationContext, CancellationToken, ValueTask> validator)
    {
        ArgumentNullException.ThrowIfNull(validator);
        return Validator(commandId, new DelegateCommandValidator(validator));
    }

    /// <summary>Registers a validator for a command already added, taking the identifier as a string.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="validator">The validator.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="commandId"/> or <paramref name="validator"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Validator(string commandId, ICommandValidator validator)
    {
        ArgumentNullException.ThrowIfNull(commandId);
        return Validator(new CommandId(commandId), validator);
    }

    /// <summary>Registers a synchronous validator for a command already added, taking its identifier as a string.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="validator">The validator.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="commandId"/> or <paramref name="validator"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Validator(
        string commandId,
        Action<CommandValidationContext> validator)
    {
        ArgumentNullException.ThrowIfNull(commandId);
        return Validator(new CommandId(commandId), validator);
    }

    /// <summary>Registers an asynchronous validator for a command already added, taking its identifier as a string.</summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="validator">The validator.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="commandId"/> or <paramref name="validator"/> is <see langword="null"/>.</exception>
    public StaticCommandLineApplicationBuilder Validator(
        string commandId,
        Func<CommandValidationContext, CancellationToken, ValueTask> validator)
    {
        ArgumentNullException.ThrowIfNull(commandId);
        return Validator(new CommandId(commandId), validator);
    }

    /// <summary>
    /// Validates the declared commands, compiles the immutable tree, and returns the closed application.
    /// </summary>
    /// <returns>The closed application.</returns>
    /// <exception cref="CommandRegistrationException">
    /// A descriptor is invalid, two commands share an identifier, or two commands claim the same
    /// name. <see cref="CommandRegistrationException.Diagnostics"/> carries every error.
    /// </exception>
    /// <exception cref="ArgumentException">A handler names a command identifier that is not in the tree.</exception>
    /// <remarks>
    /// The returned application owns copies of the command tree and handlers. Continuing to call
    /// builder methods afterwards does not change it.
    /// </remarks>
    public StaticCommandLineApplication Build()
    {
        var contributions = new CommandContribution[_commands.Count];

        for (var index = 0; index < _commands.Count; index++)
        {
            contributions[index] = new CommandContribution
            {
                Descriptor = _commands[index],
                SourceId = _options.Name,
                Priority = CommandContribution.BuiltInPriority,
            };
        }

        var catalog = CatalogBuilder.Build(
            contributions,
            ConflictPolicy.Fail,
            version: 0,
            providerFailures: Array.Empty<Diagnostic>());

        var errors = ImmutableArray.CreateBuilder<Diagnostic>();

        foreach (var diagnostic in catalog.Diagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Error)
            {
                errors.Add(diagnostic);
            }
        }

        if (errors.Count > 0)
        {
            var built = errors.ToImmutable();
            throw new CommandRegistrationException(
                "The static command set is invalid." + Environment.NewLine +
                string.Join(Environment.NewLine, built.Select(static diagnostic => diagnostic.ToString())),
                built);
        }

        var handlers = new CommandHandlerRegistry();

        foreach (var pair in _handlers)
        {
            if (!catalog.TryGetById(pair.Key, out _))
            {
                throw new ArgumentException(
                    $"No command with identifier '{pair.Key}' is declared in the static command set.");
            }

            handlers.Add(pair.Key, pair.Value);
        }

        foreach (var deferred in _deferredHandlers)
        {
            if (!catalog.TryGetById(deferred.Id, out _))
            {
                throw new ArgumentException(
                    $"No command with identifier '{deferred.Id}' is declared in the static command set.");
            }

            handlers.Add(deferred.Id, deferred.Factory(catalog));
        }

        var validators = new CommandValidatorRegistry();

        foreach (var pair in _validators)
        {
            if (!catalog.TryGetById(pair.Key, out _))
            {
                throw new ArgumentException(
                    $"No command with identifier '{pair.Key}' is declared in the static command set.");
            }

            foreach (var validator in pair.Value)
            {
                validators.Add(pair.Key, validator);
            }
        }

        var application = new StaticCommandLineApplication(catalog, _options, handlers, validators);

        foreach (var callback in _builtCallbacks)
        {
            callback(application);
        }

        return application;
    }

    /// <summary>
    /// Registers a callback that receives the sealed application once <see cref="Build"/> finishes.
    /// </summary>
    /// <remarks>
    /// Used by optional packages whose handlers need to execute the application they are installed
    /// in — the MCP server is the first — without giving the closed facade a general mutation seam.
    /// </remarks>
    internal void OnBuilt(Action<StaticCommandLineApplication> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _builtCallbacks.Add(callback);
    }

    /// <summary>
    /// Registers a handler factory that receives the freshly compiled catalog at build time.
    /// </summary>
    /// <remarks>Used by the optional completion package to close over this build's exact tree.</remarks>
    internal void DeferredHandler(CommandId commandId, Func<CommandCatalog, ICommandHandler> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);

        if (commandId.IsEmpty)
        {
            throw new ArgumentException("A handler needs a non-empty command identifier.", nameof(commandId));
        }

        if (_handlers.ContainsKey(commandId) || _deferredHandlers.Exists(entry => entry.Id == commandId))
        {
            throw new ArgumentException($"A handler is already registered for '{commandId}'.", nameof(commandId));
        }

        _deferredHandlers.Add((commandId, factory));
    }

    private void AddHandler(CommandId commandId, ICommandHandler handler)
    {
        if (commandId.IsEmpty)
        {
            throw new ArgumentException("A handler needs a non-empty command identifier.", nameof(commandId));
        }

        if (!_handlers.TryAdd(commandId, handler))
        {
            throw new ArgumentException($"A handler is already registered for '{commandId}'.", nameof(commandId));
        }
    }

    private static CommandDescriptor BuildCommand(string id, Action<CommandBuilder>? configure)
    {
        ArgumentNullException.ThrowIfNull(id);

        var builder = CommandBuilder.Create(id);
        configure?.Invoke(builder);
        return builder.Build();
    }

    private static DelegateCommandHandler FromExitCode(Func<CommandContext, int> handler)
        => new(
            (context, _) => new ValueTask<CommandResult>(CommandResult.FromExitCode(handler(context))));

    private static DelegateCommandHandler FromExitCode(
        Func<CommandContext, CancellationToken, ValueTask<int>> handler)
        => new(async (context, cancellationToken) =>
            CommandResult.FromExitCode(await handler(context, cancellationToken).ConfigureAwait(false)));
}
