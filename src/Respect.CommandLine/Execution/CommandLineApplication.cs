using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// Runs a command line against a command registry.
/// </summary>
/// <remarks>
/// <para>
/// The orchestration, in a fixed order: snapshot the catalog, route, build the syntax, parse,
/// bind, then hand off to an invoker. Each step is a function that already exists and is tested on
/// its own; this class contributes only the order and the decisions about what a failure at each
/// step means. That is why it is worth reading as a list rather than as logic.
/// </para>
/// <para>
/// Every exit path produces one exit code, and in machine-readable mode exactly one
/// <see cref="OutputEnvelope"/> on standard output — including the paths where nothing ran. A
/// consumer that pipes this into <c>jq</c> can always parse what it got.
/// </para>
/// </remarks>
public sealed class CommandLineApplication
{
    private static readonly OptionDescriptor HelpOption = new()
    {
        Name = "help",
        Short = 'h',
        Summary = "Show help and exit.",
    };

    private static readonly OptionDescriptor VersionOption = new()
    {
        Name = "version",
        Summary = "Show the version and exit.",
    };

    private static readonly OptionDescriptor JsonOption = new()
    {
        Name = "json",
        Summary = "Write a machine-readable result envelope on standard output.",
    };

    private static readonly OptionDescriptor NoColorOption = new()
    {
        Name = "no-color",
        Summary = "Disable ANSI styling.",
    };

    private static readonly ParserOptions DefaultInjectedParser = ParserOptions.Default with
    {
        GlobalOptions = EnabledStandardOptions(StandardOptions.All),
    };

    private readonly ParserOptions _parser;
    private readonly CommandRegistry? _registry;
    private readonly CommandCatalog? _closedCatalog;
    private BindingOptions? _bindingDefaults;
    private readonly object _invokerGate = new();
    private ConditionalWeakTable<CatalogCommand, CommandSyntax>? _syntaxCache;
    private SyntaxSlot? _lastSyntax;
    private ImmutableArray<ICommandInvoker> _invokers;
    private RootSyntaxSlot? _rootSyntax;

    /// <summary>
    /// Creates an application over a registry.
    /// </summary>
    /// <param name="registry">The registry whose catalog each run is served from.</param>
    /// <param name="options">The options, or <see langword="null"/> for the defaults.</param>
    /// <exception cref="ArgumentNullException"><paramref name="registry"/> is <see langword="null"/>.</exception>
    public CommandLineApplication(CommandRegistry registry, ApplicationOptions? options = null)
        : this(
            registry ?? throw new ArgumentNullException(nameof(registry)),
            closedCatalog: null,
            options,
            new CommandHandlerRegistry(),
            new CommandValidatorRegistry())
    {
    }

    /// <summary>
    /// Creates an application over an immutable catalog, without a mutable registry behind it.
    /// </summary>
    internal CommandLineApplication(
        CommandCatalog catalog,
        ApplicationOptions? options,
        CommandHandlerRegistry handlers,
        CommandValidatorRegistry? validators = null)
        : this(
            registry: null,
            closedCatalog: catalog ?? throw new ArgumentNullException(nameof(catalog)),
            options,
            handlers ?? throw new ArgumentNullException(nameof(handlers)),
            validators ?? new CommandValidatorRegistry())
    {
    }

    private CommandLineApplication(
        CommandRegistry? registry,
        CommandCatalog? closedCatalog,
        ApplicationOptions? options,
        CommandHandlerRegistry handlers,
        CommandValidatorRegistry validators)
    {
        _registry = registry;
        _closedCatalog = closedCatalog;
        Options = options ?? new ApplicationOptions();
        Handlers = handlers;
        Validators = validators;
        _parser = BuildParserOptions(Options);

        var resolver = Options.Handlers is null
            ? (ICommandHandlerResolver)Handlers
            : new CompositeHandlerResolver(Handlers, Options.Handlers);

        _invokers = Options.Invokers.IsDefaultOrEmpty
            ? [new InProcessInvoker(resolver, Options.RethrowHandlerExceptions)]
            : Options.Invokers;
    }

    /// <summary>Gets the registry each run takes its catalog snapshot from.</summary>
    /// <remarks>
    /// A <see cref="StaticCommandLineApplication"/> is backed by a closed catalog and has no
    /// registry; it does not expose this object at all.
    /// </remarks>
    public CommandRegistry Registry => _registry
        ?? throw new InvalidOperationException("This application has a closed command set and no registry.");

    /// <summary>Gets the options this application was built with.</summary>
    public ApplicationOptions Options { get; }

    /// <summary>
    /// Gets the parser options actually used for this run: the host's options plus the framework's
    /// injected globals and the resolved POSIX mode.
    /// </summary>
    /// <remarks>
    /// Completion and other host-side helpers must use this rather than
    /// <see cref="ApplicationOptions.Parser"/>; the two differ exactly where the framework adds a
    /// standard option, and a completion that reads the raw declaration would not offer it.
    /// </remarks>
    public ParserOptions EffectiveParser => _parser;

    /// <summary>Gets or sets the candidate limit registered by the completion package.</summary>
    /// <remarks>Used by a snapshot writer so a cached answer is truncated exactly like a live one.</remarks>
    internal int? CompletionMaxItems { get; set; }

    /// <summary>
    /// Appends an invoker to this application's chain.
    /// </summary>
    /// <param name="invoker">The invoker to append.</param>
    /// <remarks>
    /// A host that discovers an invoker after construction (for example a worker transport loaded
    /// with a plugin) uses this rather than rebuilding the application. Existing invokers keep
    /// their precedence: the in-process invoker installed by default stays first, and a transport
    /// answers only the invocation targets it declares.
    /// </remarks>
    /// <returns>
    /// A token that removes the invoker when disposed. Disposing more than once is harmless, and
    /// the token must be held for as long as the plugin that supplied the invoker is loaded.
    /// </returns>
    public IDisposable AddInvoker(ICommandInvoker invoker)
    {
        ArgumentNullException.ThrowIfNull(invoker);

        lock (_invokerGate)
        {
            _invokers = _invokers.Add(invoker);
        }

        return new InvokerRegistration(this, invoker);
    }

    /// <summary>Gets the handler registry the default in-process invoker resolves through.</summary>
    /// <remarks>
    /// The short path for a host with built-in commands:
    /// <c>app.Handlers.Add("acme.build", context =&gt; 0)</c>.
    /// </remarks>
    public CommandHandlerRegistry Handlers { get; }

    /// <summary>Gets the validator registry consulted after binding and before invocation.</summary>
    public CommandValidatorRegistry Validators { get; }

    /// <summary>
    /// Runs one command line.
    /// </summary>
    /// <param name="arguments">The arguments, without the program name.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The process exit code.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is <see langword="null"/>.</exception>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "ApiDesign",
        "RS0027:API with optional parameter(s) should have the most parameters amongst its public overloads",
        Justification = "The string overload takes a string, not IReadOnlyList<string>; the overloads cannot make each other ambiguous.")]
    public ValueTask<int> RunAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        ImmutableArray<InputToken>? expandedTokens = null;
        ImmutableArray<Diagnostic> inputDiagnostics = [];

        if (Options.ResponseFiles.Enabled && ResponseFileExpander.ContainsResponseFileToken(arguments))
        {
            var expansion = ResponseFileExpander.Expand(arguments, Options.ResponseFiles);
            expandedTokens = expansion.Tokens;
            inputDiagnostics = expansion.Diagnostics;
        }

        return RunPreparedAsync(arguments, expandedTokens, inputDiagnostics, cancellationToken);
    }

    /// <summary>
    /// Runs one command line and returns its structured outcome instead of writing it out.
    /// </summary>
    /// <param name="arguments">
    /// The arguments, without the program name. They are treated as literal tokens: response files
    /// are not expanded and no shell-style splitting is performed.
    /// </param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>
    /// The exit code, the redacted <see cref="OutputEnvelope"/> the run produced, and the human
    /// text written through the output lanes.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// The run is executed in machine-readable mode on private writers, so it neither writes to
    /// the configured standard writers nor depends on <c>--json</c> being accepted by the host's
    /// standard options. This is the seam an embedded host — an MCP server, a GUI shell, a test —
    /// uses when it wants the result rather than the rendering.
    /// </para>
    /// <para>
    /// The envelope carries the same redaction, fixed keys, diagnostics, follow-up commands and
    /// fallback handling as a normal <c>--json</c> run. <see cref="CommandExecutionResult.Text"/>
    /// carries the human lane: handler prose and explicit error lines, in the order they were
    /// written. Standard response-file expansion is skipped because these arguments are supplied
    /// programmatically, not typed on a command line.
    /// </para>
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "ApiDesign",
        "RS0027:API with optional parameter(s) should have the most parameters amongst its public overloads",
        Justification = "The options overload takes a distinct host-services type and is additive.")]
    public ValueTask<CommandExecutionResult> ExecuteAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return ExecuteCapturedAsync(arguments, progress: null, cancellationToken);
    }

    /// <summary>
    /// Runs one command line with optional host services and returns its structured outcome.
    /// </summary>
    /// <param name="arguments">
    /// The arguments, without the program name. They are treated as literal tokens: response files
    /// are not expanded and no shell-style splitting is performed.
    /// </param>
    /// <param name="options">Optional host services such as a progress reporter.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The exit code, the redacted output envelope, and the human text produced.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    public ValueTask<CommandExecutionResult> ExecuteAsync(
        IReadOnlyList<string> arguments,
        CommandExecutionOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(options);
        return ExecuteCapturedAsync(arguments, options.Progress, cancellationToken);
    }

#pragma warning disable RS0026 // Convenience overloads next to the explicit-options forms.
    /// <summary>
    /// Runs a command from a structured JSON object and returns its captured outcome.
    /// </summary>
    /// <param name="commandId">The stable identifier of the command to run.</param>
    /// <param name="arguments">
    /// The structured input object. Property names are the declared option and argument names,
    /// without dashes; a command with <see cref="CommandDescriptor.AllowUnmatchedTokens"/> also
    /// accepts a <c>passthrough</c> array when that name is not declared.
    /// </param>
    /// <param name="options">Optional host services such as a progress reporter.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>
    /// The exit code, the redacted output envelope, and the human text produced, identical to an
    /// equivalent argv invocation.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="arguments"/> is not a JSON object.</exception>
    public ValueTask<CommandExecutionResult> ExecuteAsync(
        CommandId commandId,
        JsonElement arguments,
        CommandExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var input = StructuredArgumentInput.FromElement(arguments, nameof(arguments)).CloneElement();
        return ExecuteStructuredAsync(commandId, input, options?.Progress, cancellationToken);
    }

    /// <summary>
    /// Runs a command from a structured JSON object and returns its captured outcome.
    /// </summary>
    /// <param name="commandId">The stable identifier of the command to run.</param>
    /// <param name="arguments">The structured input object.</param>
    /// <param name="options">Optional host services such as a progress reporter.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>
    /// The exit code, the redacted output envelope, and the human text produced, identical to an
    /// equivalent argv invocation.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is <see langword="null"/>.</exception>
    public ValueTask<CommandExecutionResult> ExecuteAsync(
        CommandId commandId,
        JsonObject arguments,
        CommandExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var input = StructuredArgumentInput.FromObject(arguments);
        return ExecuteStructuredAsync(commandId, input, options?.Progress, cancellationToken);
    }

    /// <summary>
    /// Runs a command from a structured property map and returns its captured outcome.
    /// </summary>
    /// <param name="commandId">The stable identifier of the command to run.</param>
    /// <param name="arguments">The structured input object.</param>
    /// <param name="options">Optional host services such as a progress reporter.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>
    /// The exit code, the redacted output envelope, and the human text produced, identical to an
    /// equivalent argv invocation.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is <see langword="null"/>.</exception>
    public ValueTask<CommandExecutionResult> ExecuteAsync(
        CommandId commandId,
        IReadOnlyDictionary<string, JsonNode?> arguments,
        CommandExecutionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var input = StructuredArgumentInput.FromMap(arguments);
        return ExecuteStructuredAsync(commandId, input, options?.Progress, cancellationToken);
    }
#pragma warning restore RS0026

    private async ValueTask<CommandExecutionResult> ExecuteStructuredAsync(
        CommandId commandId,
        StructuredArgumentInput input,
        IProgressReporter? progress,
        CancellationToken cancellationToken)
    {
        var token = BeginConsoleCancellation(cancellationToken, out var cancellation, out var interrupt);

        try
        {
            token.ThrowIfCancellationRequested();
            var catalog = _closedCatalog
                ?? await _registry!.GetCatalogAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            if (Options.FailOnCatalogErrors && (catalog.HasErrors || HasError(Options.InitialDiagnostics)))
            {
                return await ExecuteCapturedAsync(
                    [], progress, token, attachConsoleCancellation: false).ConfigureAwait(false);
            }

            if (!catalog.TryGetById(commandId, out var command) || command is null)
            {
                return StructuredFailure(
                    catalog,
                    [],
                    null,
                    syntax: null,
                    routeWarnings: [],
                    input: null,
                    [Diagnostic.Error(DiagnosticCodes.UnknownCommand, $"Unknown command '{commandId.Value}'.", commandId.Value)]);
            }

            var syntax = GetSyntax(catalog, command);
            var routeWarnings = StructuredRouteWarnings(catalog, command);
            var maxSuggestions = _parser.EnableSuggestions ? _parser.MaxSuggestions : 0;
            var schema = StructuredArgumentSchema.Create(syntax, maxSuggestions, _parser.StrictRepeats);

            if (!schema.Diagnostics.IsEmpty)
            {
                return StructuredFailure(
                    catalog,
                    command.Path,
                    command.Id,
                    syntax,
                    routeWarnings,
                    input,
                    schema.Diagnostics);
            }

            var plan = StructuredArgumentConverter.Plan(schema, input);

            if (!plan.IsSuccess)
            {
                return StructuredFailure(
                    catalog,
                    command.Path,
                    command.Id,
                    syntax,
                    routeWarnings,
                    input,
                    plan.Diagnostics);
            }

            var arguments = new List<string>(command.Path.Length + plan.Arguments!.Count);
            arguments.AddRange(command.Path);
            arguments.AddRange(plan.Arguments);

            return await ExecuteCapturedAsync(
                arguments, progress, token, attachConsoleCancellation: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CancelledStructuredResult(progress);
        }
        finally
        {
            EndConsoleCancellation(cancellation, interrupt);
        }
    }

    private ImmutableArray<Diagnostic> StructuredRouteWarnings(CommandCatalog catalog, CatalogCommand command)
    {
        var route = CommandRouter.Route(catalog, command.Path, _parser);
        return route.Command is not null && route.Command.Id == command.Id
            ? Warnings(route.Diagnostics)
            : [];
    }

    private CommandExecutionResult StructuredFailure(
        CommandCatalog catalog,
        ImmutableArray<string> path,
        CommandId? commandId,
        CommandSyntax? syntax,
        ImmutableArray<Diagnostic> routeWarnings,
        StructuredArgumentInput? input,
        ImmutableArray<Diagnostic> diagnostics)
    {
        // Early structured failures still go through the same redaction and diagnostic
        // composition as an argv run; a bare result object here would bypass host diagnostics,
        // catalog warnings, route deprecations, and every registered secret.
        var redaction = Options.Redaction?.Clone() ?? new SecretRedactor();
        var secretsAccepted = SeedStructuredSecrets(syntax, input, redaction);
        var terminal = Options.Terminal ?? TerminalCapabilities.Detect(Options.EnvironmentVariableReader);
        var standardError = new StringWriter();
        var output = new ConsoleOutput(
            terminal,
            machineReadable: true,
            new StringWriter(),
            standardError,
            redaction);
        Report(output, Options.InitialDiagnostics);
        Report(output, catalog.Diagnostics);

        if (syntax is not null)
        {
            Report(output, syntax.Diagnostics);
        }

        if (!secretsAccepted)
        {
            // Registration is atomic: one oversized or over-capacity secret leaves even the
            // ordinary secrets unregistered, so nothing derived from the input can be printed
            // safely. Fail closed with the same diagnostic the argv path emits.
            output.WriteDiagnostic(SecretRejectedDiagnostic(
                syntax?.Command.Name ?? commandId?.Value ?? Options.Name));
        }
        else
        {
            Report(output, routeWarnings);
            Report(output, diagnostics);
        }

        var exitCode = Complete(output, path, commandId, ExitCodes.UsageError);
        return CreateResult(path, commandId, output, exitCode, standardError.ToString());
    }

    private static bool SeedStructuredSecrets(
        CommandSyntax? syntax,
        StructuredArgumentInput? input,
        SecretRedactor redactor)
    {
        if (syntax is null || input is not { } arguments)
        {
            return true;
        }

        var occurrences = new List<StructuredArgumentValue>();

        return SeedSecrets(
            syntax,
            redactor,
            (option, secrets) =>
            {
                occurrences.Clear();
                arguments.CollectOccurrences(option.Name, occurrences);

                foreach (var value in occurrences)
                {
                    CollectStructuredSecrets(value, secrets);
                }
            },
            (argument, secrets) =>
            {
                occurrences.Clear();
                arguments.CollectOccurrences(argument.Name, occurrences);

                foreach (var value in occurrences)
                {
                    CollectStructuredSecrets(value, secrets);
                }
            });
    }

    private static void CollectStructuredSecrets(StructuredArgumentValue value, List<string?> secrets)
    {
        if (value.IsNull)
        {
            return;
        }

        if (value.TryGetArray(out var array))
        {
            while (array.MoveNext(out var item))
            {
                CollectStructuredSecretScalar(item, secrets);
            }

            return;
        }

        CollectStructuredSecretScalar(value, secrets);
    }

    private static void CollectStructuredSecretScalar(StructuredArgumentValue value, List<string?> secrets)
    {
        if (value.TryGetElement(out var element))
        {
            secrets.Add(element.ValueKind == JsonValueKind.String
                ? element.GetString()
                : element.GetRawText());
        }
    }

    /// <summary>
    /// Splits one command-line string and runs it.
    /// </summary>
    /// <param name="commandLine">The line to split and run, without the program name.</param>
    /// <returns>The process exit code.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="commandLine"/> is <see langword="null"/>.</exception>
    public ValueTask<int> RunAsync(string commandLine) => RunAsync(commandLine, CancellationToken.None);

    /// <summary>
    /// Splits one command-line string and runs it.
    /// </summary>
    /// <param name="commandLine">The line to split and run, without the program name.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The process exit code.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="commandLine"/> is <see langword="null"/>.</exception>
    public ValueTask<int> RunAsync(
        string commandLine,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commandLine);

        var tokenized = CommandLineTokenizer.Tokenize(commandLine);
        var arguments = tokenized.Tokens;
        var tokens = InputToken.From(arguments);
        var inputDiagnostics = tokenized.Diagnostics;

        if (Options.ResponseFiles.Enabled && ResponseFileExpander.ContainsResponseFileToken(arguments))
        {
            var expansion = ResponseFileExpander.Expand(arguments, Options.ResponseFiles);
            tokens = expansion.Tokens;

            if (!expansion.Diagnostics.IsEmpty)
            {
                var combined = ImmutableArray.CreateBuilder<Diagnostic>(
                    inputDiagnostics.Length + expansion.Diagnostics.Length);
                combined.AddRange(inputDiagnostics);
                combined.AddRange(expansion.Diagnostics);
                inputDiagnostics = combined.ToImmutable();
            }
        }

        return RunPreparedAsync(arguments, tokens, inputDiagnostics, cancellationToken);
    }

    private async ValueTask<CommandExecutionResult> ExecuteCapturedAsync(
        IReadOnlyList<string> arguments,
        IProgressReporter? progress,
        CancellationToken cancellationToken,
        bool attachConsoleCancellation = true)
    {
        var redaction = Options.Redaction?.Clone() ?? new SecretRedactor();
        var prescan = Prescan(arguments);
        var terminal = Options.Terminal ?? TerminalCapabilities.Detect(Options.EnvironmentVariableReader);
        var standardOutput = new StringWriter();
        var standardError = new StringWriter();
        var output = new ConsoleOutput(
            terminal,
            machineReadable: true,
            standardOutput,
            standardError,
            redaction);
        var slot = new OutputSlot { Redactor = redaction, Output = output, Progress = progress };

        CancellationTokenSource? cancellation = null;
        CancellationToken token = cancellationToken;
        ConsoleCancelEventHandler? interrupt = null;

        if (attachConsoleCancellation)
        {
            token = BeginConsoleCancellation(cancellationToken, out cancellation, out interrupt);
        }

        int exitCode;

        try
        {
            exitCode = await RunCoreAsync(
                    arguments,
                    expandedTokens: null,
                    inputDiagnostics: [],
                    prescan,
                    terminal,
                    slot,
                    token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CancelledResult(slot, output, standardError);
        }
        finally
        {
            EndConsoleCancellation(cancellation, interrupt);
        }

        return CreateResult(
            slot.RoutePath,
            slot.RouteCommandId,
            output,
            exitCode,
            standardError.ToString());
    }

    private CancellationToken BeginConsoleCancellation(
        CancellationToken cancellationToken,
        out CancellationTokenSource? cancellation,
        out ConsoleCancelEventHandler? interrupt)
    {
        cancellation = null;
        interrupt = null;

        if (!Options.HandleConsoleCancellation)
        {
            return cancellationToken;
        }

        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cancellation = source;
        interrupt = (_, e) =>
        {
            e.Cancel = true;
            source.Cancel();
        };

        Console.CancelKeyPress += interrupt;
        return source.Token;
    }

    private static void EndConsoleCancellation(
        CancellationTokenSource? cancellation,
        ConsoleCancelEventHandler? interrupt)
    {
        if (interrupt is not null)
        {
            Console.CancelKeyPress -= interrupt;
        }

        cancellation?.Dispose();
    }

    private CommandExecutionResult CancelledStructuredResult(IProgressReporter? progress)
    {
        var redaction = Options.Redaction?.Clone() ?? new SecretRedactor();
        var terminal = Options.Terminal ?? TerminalCapabilities.Detect(Options.EnvironmentVariableReader);
        var standardError = new StringWriter();
        var output = new ConsoleOutput(
            terminal,
            machineReadable: true,
            new StringWriter(),
            standardError,
            redaction);
        var slot = new OutputSlot { Redactor = redaction, Output = output, Progress = progress };
        return CancelledResult(slot, output, standardError);
    }

    private CommandExecutionResult CancelledResult(
        OutputSlot slot,
        ConsoleOutput output,
        StringWriter standardError)
    {
        ReportInitialDiagnostics(slot, output);
        output.WriteDiagnostic(Diagnostic.Error(
            DiagnosticCodes.Cancelled, "The run was interrupted before it finished."));
        var exitCode = Complete(output, slot.RoutePath, slot.RouteCommandId, ExitCodes.Cancelled);
        return CreateResult(
            slot.RoutePath,
            slot.RouteCommandId,
            output,
            exitCode,
            standardError.ToString());
    }

    private static CommandExecutionResult CreateResult(
        ImmutableArray<string> path,
        CommandId? commandId,
        ConsoleOutput output,
        int exitCode,
        string text)
    {
        var envelope = output.WrittenEnvelope ?? new OutputEnvelope
        {
            Command = path.IsDefaultOrEmpty ? null : string.Join(' ', path),
            CommandId = commandId,
            Status = OutputEnvelope.StatusFor(exitCode),
            ExitCode = exitCode,
            Data = output.Data,
            NextCommands = output.NextCommands,
            Diagnostics = output.Diagnostics,
        };

        return new CommandExecutionResult
        {
            ExitCode = exitCode,
            Envelope = envelope,
            Text = text,
        };
    }

    private async ValueTask<int> RunPreparedAsync(
        IReadOnlyList<string> arguments,
        ImmutableArray<InputToken>? expandedTokens,
        ImmutableArray<Diagnostic> inputDiagnostics,
        CancellationToken cancellationToken)
    {
        var redaction = Options.Redaction?.Clone() ?? new SecretRedactor();
        var prescan = expandedTokens is { } tokens ? Prescan(tokens) : Prescan(arguments);
        var terminal = Options.Terminal ?? TerminalCapabilities.Detect(Options.EnvironmentVariableReader);
        var output = new OutputSlot { Redactor = redaction };

        if (!prescan.Json && !prescan.NoColor)
        {
            output.Output = new ConsoleOutput(
                terminal, machineReadable: false, Options.StandardOutput, Options.StandardError, redaction);
        }

        CancellationTokenSource? cancellation = null;
        var token = cancellationToken;
        ConsoleCancelEventHandler? interrupt = null;

        if (Options.HandleConsoleCancellation)
        {
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            token = cancellation.Token;

            // e.Cancel keeps the process alive long enough for the handler to unwind, which is the
            // difference between exit 130 with a message and a half-written file.
            interrupt = (_, e) =>
            {
                e.Cancel = true;
                cancellation.Cancel();
            };

            Console.CancelKeyPress += interrupt;
        }

        try
        {
            if (TryRunFast(
                arguments,
                expandedTokens,
                inputDiagnostics,
                prescan,
                terminal,
                output,
                token,
                out var fast))
            {
                return await fast.ConfigureAwait(false);
            }

            return await RunCoreAsync(
                    arguments, expandedTokens, inputDiagnostics, prescan, terminal, output, token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var current = output.Output;

            if (current is null)
            {
                // The run can be cancelled before routing has told us which command the line
                // names. The root syntax is the most specific answer available then, and it is
                // also the only one that matters for --json and --no-color: both are globals.
                if (prescan.NoColor && OwnsGlobal(NoColorOption))
                {
                    terminal = terminal with { SupportsColor = false };
                }

                current = new ConsoleOutput(
                    terminal,
                    prescan.Json && OwnsGlobal(JsonOption),
                    Options.StandardOutput,
                    Options.StandardError,
                    output.Redactor);
                output.Output = current;
            }

            ReportInitialDiagnostics(output, current);
            current.WriteDiagnostic(Diagnostic.Error(
                DiagnosticCodes.Cancelled, "The run was interrupted before it finished."));

            return Complete(current, output.RoutePath, output.RouteCommandId, ExitCodes.Cancelled);
        }
        finally
        {
            if (interrupt is not null)
            {
                Console.CancelKeyPress -= interrupt;
            }

            cancellation?.Dispose();
        }
    }

    private static ValueTask<CommandResult?> InvokeWithTelemetryAsync(
        CommandDescriptor descriptor,
        ImmutableArray<string> path,
        ICommandInvoker invoker,
        CommandContext context,
        CancellationToken cancellationToken)
    {
        // The dependency-free default path never touches DiagnosticSource or creates an async
        // state machine when the invoker already completed. Telemetry-aware hosts and handlers
        // that actually suspend still take the full traced path below.
        if (!RespectDiagnostics.IsEnabled)
        {
            return InvokeWithoutTelemetryAsync(invoker, context, cancellationToken);
        }

        return InvokeTracedAsync(descriptor, path, invoker, context, cancellationToken);
    }

    private static ValueTask<CommandResult?> InvokeWithoutTelemetryAsync(
        ICommandInvoker invoker,
        CommandContext context,
        CancellationToken cancellationToken)
    {
        var invocation = invoker.InvokeAsync(context, cancellationToken);

        if (invocation.IsCompletedSuccessfully)
        {
            return new ValueTask<CommandResult?>(invocation.Result);
        }

        return AwaitInvocationAsync(invocation);
    }

    private static async ValueTask<CommandResult?> AwaitInvocationAsync(ValueTask<CommandResult> invocation)
        => await invocation.ConfigureAwait(false);

    private static async ValueTask<CommandResult?> InvokeTracedAsync(
        CommandDescriptor descriptor,
        ImmutableArray<string> path,
        ICommandInvoker invoker,
        CommandContext context,
        CancellationToken cancellationToken)
    {
        using var activity = RespectDiagnostics.StartCommand(descriptor, path);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var exitCode = ExitCodes.Failure;
        Exception? exception = null;

        try
        {
            var result = await invoker.InvokeAsync(context, cancellationToken).ConfigureAwait(false);
            exitCode = result?.ExitCode ?? ExitCodes.Failure;
            return result;
        }
        catch (OperationCanceledException cancelled)
        {
            exitCode = ExitCodes.Cancelled;
            exception = cancelled;
            throw;
        }
        catch (Exception failure)
        {
            exception = failure;
            throw;
        }
        finally
        {
            RespectDiagnostics.RecordCommand(
                descriptor.Id,
                activity,
                exitCode,
                System.Diagnostics.Stopwatch.GetElapsedTime(started),
                exception);
        }
    }

    private async ValueTask<int> RunCoreAsync(
        IReadOnlyList<string> arguments,
        ImmutableArray<InputToken>? expandedTokens,
        ImmutableArray<Diagnostic> inputDiagnostics,
        StandardFlags prescan,
        TerminalCapabilities terminal,
        OutputSlot slot,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var catalog = _closedCatalog
            ?? await _registry!.GetCatalogAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var output = slot.Output;
        var inputHasErrors = HasError(inputDiagnostics);

        if (Options.FailOnCatalogErrors && (catalog.HasErrors || HasError(Options.InitialDiagnostics)))
        {
            if (output is null && prescan.NoColor && OwnsGlobal(NoColorOption))
            {
                terminal = terminal with { SupportsColor = false };
            }

            var machineReadable = prescan.Json && OwnsGlobal(JsonOption);
            output ??= new ConsoleOutput(
                terminal, machineReadable, Options.StandardOutput, Options.StandardError, slot.Redactor);
            slot.Output = output;

            ReportInitialDiagnostics(slot, output);
            Report(output, catalog.Diagnostics);
            Report(output, inputDiagnostics);
            return Complete(output, [], null, ExitCodes.ConfigurationError);
        }

        var route = expandedTokens is { } tokens
            ? CommandRouter.Route(catalog, tokens, _parser)
            : CommandRouter.Route(catalog, arguments, _parser);
        CommandDescriptor? descriptor = null;
        CommandSyntax syntax;

        if (route.IsResolved)
        {
            syntax = GetSyntax(catalog, route.Command!);
            descriptor = syntax.Command;
            slot.RoutePath = route.Path;
            slot.RouteCommandId = route.Command!.Id;
        }
        else
        {
            syntax = RootSyntax(catalog);
        }
        var flags = ResolveStandardFlags(prescan, syntax);

        if (flags.NoColor)
        {
            terminal = terminal with { SupportsColor = false };
        }

        output ??= new ConsoleOutput(terminal, flags.Json, Options.StandardOutput, Options.StandardError, slot.Redactor);
        slot.Output = output;

        if (!route.IsResolved)
        {
            return RunUnresolved(
                catalog,
                syntax,
                route,
                flags,
                terminal,
                output,
                slot,
                inputDiagnostics,
                inputHasErrors);
        }

        var command = route.Command!;
        descriptor ??= command.ToDescriptor();

        // Built where it is needed rather than up front. Every branch below that asks for one goes
        // straight on to end the run, and the path that matters — a command line that parses and
        // runs — asks for none: walking the subtree for shadowed commands to describe help nobody
        // requested is work with no reader.
        HelpRequest Request() => new()
        {
            Syntax = syntax,
            InvocationPath = [Options.Name, .. route.Path],

            // Carried beside the descriptor because a descriptor cannot hold two children of one
            // name — which is the very situation that produced these. Without this, a command a
            // user can dispatch by its qualified name is absent from the help of its own parent.
            Shadowed = ShadowedCommand.Within(command),
        };

        // Parse before any diagnostic is written: a late --json/--no-color/--help/--version hidden
        // behind an option that consumed `--` must change the output mode and the help decision
        // before the first byte reaches standard error.
        var parse = ArgumentParser.Parse(syntax, route.Remaining, _parser);

        // Register secret command-line tokens before any parser diagnostic can quote them. A
        // malformed value for a secret option must be redacted even though the command never runs.
        var secretsAccepted = SeedSecrets(syntax, parse, slot.Redactor);

        AdoptLateStandardFlags(ref output, terminal, syntax, parse, slot.Redactor);
        slot.Output = output;

        ReportInitialDiagnostics(slot, output);

        // Registration problems are reported but do not by themselves fail the run: a conflict
        // between two plugins is not a reason to refuse a command line that touches neither.
        Report(output, catalog.Diagnostics);
        Report(output, syntax.Diagnostics);

        Report(output, inputDiagnostics);

        if (!secretsAccepted)
        {
            output.WriteDiagnostic(SecretRejectedDiagnostic(descriptor.Name));
            EmitUsage(output, Request(), Owns(syntax, HelpOption));
            return Complete(output, route.Path, command.Id, ExitCodes.UsageError);
        }

        // A response file or quoted command line that could not be read is an input error, not a
        // usage detail help is allowed to hide: the missing arguments might be exactly the ones
        // the user asked about.
        if (inputHasErrors)
        {
            EmitUsage(output, Request(), Owns(syntax, HelpOption));
            return Complete(output, route.Path, command.Id, ExitCodes.UsageError);
        }

        // The route's warnings — deprecations, chiefly — were collected while walking the whole
        // route, intermediate commands included, and are reported on every resolved path so that
        // `app old-cmd sub` warns about `old-cmd` and not only about the command it landed on,
        // `--help` included. Only the warnings: an error the router found on a resolved path was
        // left in the remaining tokens, and the parser reports it from there with the operand's
        // real index, so reporting both would say it twice. The final command's own deprecation
        // is in here too — the router warned about it as it walked past — which is why nothing
        // else in this method says it again.
        Report(output, Warnings(route.Diagnostics));

        var helpRequested = flags.Help
            || (Owns(syntax, HelpOption) && parse.TryGetOption(HelpOption.Name, out _));

        // Checked before the parse diagnostics are reported: someone who asked for help while also
        // mistyping something needs the help, and printing both would bury it.
        if (helpRequested)
        {
            return Complete(
                output,
                route.Path,
                command.Id,
                EmitHelp(output, Request(), catalog, isRoot: false, isExplicitHelp: true)
                    ? ExitCodes.Success
                    : ExitCodes.Failure);
        }

        if (Owns(syntax, VersionOption) && parse.TryGetOption(VersionOption.Name, out _))
        {
            EmitVersion(output);
            return Complete(output, route.Path, command.Id, ExitCodes.Success);
        }

        Report(output, parse.Diagnostics);

        if (parse.HasErrors)
        {
            EmitUsage(output, Request(), Owns(syntax, HelpOption));
            return Complete(output, route.Path, command.Id, ExitCodes.UsageError);
        }

        var binding = ValueBinder.Bind(
            parse,
            Options.ConfigurationSources.IsEmpty
                ? BindingDefaults()
                : BindingDefaults().WithCommandPath(route.Path));

        var boundSecretsAccepted = SeedBoundSecrets(syntax, binding.Values, slot.Redactor);
        Report(output, binding.Diagnostics);

        if (!boundSecretsAccepted)
        {
            output.WriteDiagnostic(SecretRejectedDiagnostic(descriptor.Name));
            EmitUsage(output, Request(), Owns(syntax, HelpOption));
            return Complete(output, route.Path, command.Id, ExitCodes.UsageError);
        }

        if (binding.HasErrors)
        {
            EmitUsage(output, Request(), Owns(syntax, HelpOption));
            return Complete(output, route.Path, command.Id, ExitCodes.UsageError);
        }

        var rawArguments = new string[arguments.Count];

        for (var index = 0; index < rawArguments.Length; index++)
        {
            rawArguments[index] = arguments[index] ?? string.Empty;
        }

        var rawArgumentsArray = ImmutableCollectionsMarshal.AsImmutableArray(rawArguments);

        if (Validators.TryGet(command.Id, out var validators) && !validators.IsEmpty)
        {
            var validation = new CommandValidationContext
            {
                Descriptor = descriptor,
                Values = binding.Values,
                CommandPath = route.Path,
                RawArguments = rawArgumentsArray,
                Services = Options.Services,
                Redaction = slot.Redactor,
            };

            try
            {
                foreach (var validator in validators)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await validator.ValidateAsync(validation, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (!Options.RethrowHandlerExceptions)
            {
                output.WriteDiagnostic(Diagnostic.Error(
                    DiagnosticCodes.HandlerFailed,
                    $"Validating '{descriptor.Name}' failed: " +
                    $"{exception.GetType().Name}: {exception.Message}",
                    descriptor.Name));

                return Complete(output, route.Path, command.Id, ExitCodes.Failure);
            }

            Report(output, validation.Diagnostics);

            if (validation.HasErrors)
            {
                EmitUsage(output, Request(), Owns(syntax, HelpOption));
                return Complete(output, route.Path, command.Id, ExitCodes.UsageError);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        ICommandInvoker? invoker;

        try
        {
            invoker = SelectInvoker(command);
        }
        catch (Exception exception) when (!Options.RethrowHandlerExceptions)
        {
            output.WriteDiagnostic(Diagnostic.Error(
                DiagnosticCodes.HandlerFailed,
                $"Selecting an invoker for '{descriptor.Name}' failed: " +
                $"{exception.GetType().Name}: {exception.Message}",
                descriptor.Name));

            return Complete(output, route.Path, command.Id, ExitCodes.Failure);
        }

        if (invoker is null)
        {
            // A group invoked bare named a place in the tree, not a command. That it is a usage
            // error and not an empty success has to be said out loud: a machine consumer that
            // sees only exit 2 with no diagnostic cannot tell this from a crash.
            if (descriptor.HasSubcommands)
            {
                output.WriteDiagnostic(Diagnostic.Error(
                    DiagnosticCodes.MissingSubcommand,
                    $"'{string.Join(' ', route.Path)}' requires a subcommand.",
                    descriptor.Name));

                EmitUsage(output, Request(), Owns(syntax, HelpOption));
                return Complete(output, route.Path, command.Id, ExitCodes.UsageError);
            }

            output.WriteDiagnostic(Diagnostic.Error(
                DiagnosticCodes.NoHandler,
                $"'{string.Join(' ', route.Path)}' has no handler in this application.",
                descriptor.Name));

            return Complete(output, route.Path, command.Id, ExitCodes.Failure);
        }

        var context = new CommandContext
        {
            Descriptor = descriptor,
            CommandPath = route.Path,
            Values = binding.Values,
            Output = output,
            Redaction = slot.Redactor,
            Services = Options.Services,
            Progress = slot.Progress,
            RawArguments = rawArgumentsArray,
        };

        CommandResult? result;

        try
        {
            result = await InvokeWithTelemetryAsync(
                descriptor,
                route.Path,
                invoker,
                context,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (!Options.RethrowHandlerExceptions)
        {
            output.WriteDiagnostic(Diagnostic.Error(
                DiagnosticCodes.HandlerFailed,
                $"{descriptor.Name} failed in its invoker: " +
                $"{exception.GetType().Name}: {exception.Message}",
                descriptor.Name));

            return Complete(output, route.Path, command.Id, ExitCodes.Failure);
        }

        if (result is null)
        {
            output.WriteDiagnostic(Diagnostic.Error(
                DiagnosticCodes.HandlerFailed,
                $"{descriptor.Name} returned a null result.",
                descriptor.Name));

            return Complete(output, route.Path, command.Id, ExitCodes.Failure);
        }

        if (result.Data is not null)
        {
            output.SetData(result.Data);
        }

        output.SetNextCommands(result.NextCommands);
        Report(output, result.Diagnostics);

        return Complete(output, route.Path, command.Id, result.ExitCode);
    }

    /// <summary>
    /// Runs the common successful invocation path without compiling the full error/help/JSON
    /// pipeline state machine on the first call.
    /// </summary>
    /// <remarks>
    /// A one-shot CLI spends most of its cold start in JIT work. Plain invocation is the path
    /// that matters for process startup, while help, --json, usage errors, validation, secrets,
    /// and async handlers stay on the full pipeline. This method declines as soon as any of
    /// those apply, before writing output or invoking handlers, so behavior stays identical.
    /// </remarks>
    private bool TryRunFast(
        IReadOnlyList<string> arguments,
        ImmutableArray<InputToken>? expandedTokens,
        ImmutableArray<Diagnostic> inputDiagnostics,
        StandardFlags prescan,
        TerminalCapabilities terminal,
        OutputSlot slot,
        CancellationToken cancellationToken,
        out ValueTask<int> result)
    {
        result = default;

        if (prescan.Help || prescan.Version || prescan.Json || prescan.NoColor
            || !Options.InitialDiagnostics.IsEmpty
            || !inputDiagnostics.IsEmpty)
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();

        CommandCatalog catalog;

        if (_closedCatalog is { } closed)
        {
            catalog = closed;
        }
        else
        {
            var pending = _registry!.GetCatalogAsync(cancellationToken);

            if (!pending.IsCompletedSuccessfully)
            {
                return false;
            }

            catalog = pending.Result;
        }

        if (catalog.HasErrors || !catalog.Diagnostics.IsEmpty)
        {
            return false;
        }

        var route = expandedTokens is { } tokens
            ? CommandRouter.Route(catalog, tokens, _parser)
            : CommandRouter.Route(catalog, arguments, _parser);

        if (!route.IsResolved || route.HasErrors || !route.Diagnostics.IsEmpty)
        {
            return false;
        }

        var command = route.Command!;
        var syntax = GetSyntax(catalog, command);

        if (!syntax.Diagnostics.IsEmpty || HasSecretDeclaration(syntax))
        {
            return false;
        }

        var flags = ResolveStandardFlags(prescan, syntax);

        if (flags.Help || flags.Version || flags.Json || flags.NoColor)
        {
            return false;
        }

        if (Validators.TryGet(command.Id, out var validators) && !validators.IsEmpty)
        {
            return false;
        }

        var parse = ArgumentParser.Parse(syntax, route.Remaining, _parser);

        if (parse.HasErrors || !parse.Diagnostics.IsEmpty)
        {
            return false;
        }

        if ((Owns(syntax, HelpOption) && parse.TryGetOption(HelpOption.Name, out _))
            || (Owns(syntax, VersionOption) && parse.TryGetOption(VersionOption.Name, out _))
            || (Owns(syntax, NoColorOption) && parse.TryGetOption(NoColorOption.Name, out _))
            || (Owns(syntax, JsonOption) && parse.TryGetOption(JsonOption.Name, out _)))
        {
            return false;
        }

        slot.RoutePath = route.Path;
        slot.RouteCommandId = command.Id;
        slot.InitialDiagnosticsReported = true;

        var output = slot.Output
            ?? new ConsoleOutput(terminal, machineReadable: false, Options.StandardOutput, Options.StandardError, slot.Redactor);
        slot.Output = output;

        var binding = ValueBinder.Bind(
            parse,
            Options.ConfigurationSources.IsEmpty
                ? BindingDefaults()
                : BindingDefaults().WithCommandPath(route.Path));

        if (!binding.Diagnostics.IsEmpty)
        {
            Report(output, binding.Diagnostics);
        }

        if (binding.HasErrors)
        {
            EmitUsage(output, ResolvedRequest(syntax, command, route.Path), Owns(syntax, HelpOption));
            result = ValueTask.FromResult(Complete(output, route.Path, command.Id, ExitCodes.UsageError));
            return true;
        }

        var rawArguments = new string[arguments.Count];

        for (var index = 0; index < rawArguments.Length; index++)
        {
            rawArguments[index] = arguments[index] ?? string.Empty;
        }

        var rawArgumentsArray = ImmutableCollectionsMarshal.AsImmutableArray(rawArguments);
        result = InvokeResolvedAsync(
            syntax,
            command,
            syntax.Command,
            route,
            output,
            slot,
            binding.Values,
            rawArgumentsArray,
            cancellationToken);
        return true;
    }

    private static bool HasSecretDeclaration(CommandSyntax syntax)
    {
        foreach (var option in syntax.Options)
        {
            if (option?.Secret == true)
            {
                return true;
            }
        }

        foreach (var argument in syntax.Arguments)
        {
            if (argument?.Secret == true)
            {
                return true;
            }
        }

        return false;
    }

    private HelpRequest ResolvedRequest(CommandSyntax syntax, CatalogCommand command, ImmutableArray<string> path)
        => new()
        {
            Syntax = syntax,
            InvocationPath = [Options.Name, .. path],
            Shadowed = ShadowedCommand.Within(command),
        };

    private ValueTask<int> InvokeResolvedAsync(
        CommandSyntax syntax,
        CatalogCommand command,
        CommandDescriptor descriptor,
        RouteResult route,
        ConsoleOutput output,
        OutputSlot slot,
        IParsedValues values,
        ImmutableArray<string> rawArgumentsArray,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ICommandInvoker? invoker;

        try
        {
            invoker = SelectInvoker(command);
        }
        catch (Exception exception) when (!Options.RethrowHandlerExceptions)
        {
            output.WriteDiagnostic(Diagnostic.Error(
                DiagnosticCodes.HandlerFailed,
                $"Selecting an invoker for '{descriptor.Name}' failed: " +
                $"{exception.GetType().Name}: {exception.Message}",
                descriptor.Name));

            return ValueTask.FromResult(Complete(output, route.Path, command.Id, ExitCodes.Failure));
        }

        if (invoker is null)
        {
            return ValueTask.FromResult(HandleMissingInvoker(syntax, command, descriptor, route, output));
        }

        var context = new CommandContext
        {
            Descriptor = descriptor,
            CommandPath = route.Path,
            Values = values,
            Output = output,
            Redaction = slot.Redactor,
            Services = Options.Services,
            Progress = slot.Progress,
            RawArguments = rawArgumentsArray,
        };

        ValueTask<CommandResult?> invocation;

        try
        {
            invocation = InvokeWithTelemetryAsync(descriptor, route.Path, invoker, context, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (!Options.RethrowHandlerExceptions)
        {
            output.WriteDiagnostic(Diagnostic.Error(
                DiagnosticCodes.HandlerFailed,
                $"{descriptor.Name} failed in its invoker: " +
                $"{exception.GetType().Name}: {exception.Message}",
                descriptor.Name));

            return ValueTask.FromResult(Complete(output, route.Path, command.Id, ExitCodes.Failure));
        }

        if (invocation.IsCompletedSuccessfully)
        {
            return ValueTask.FromResult(CompleteInvocationResult(
                output, invocation.Result, route.Path, command.Id, descriptor.Name));
        }

        return AwaitInvocationAndCompleteAsync(invocation, output, route.Path, command.Id, descriptor.Name);
    }

    private async ValueTask<int> AwaitInvocationAndCompleteAsync(
        ValueTask<CommandResult?> invocation,
        ConsoleOutput output,
        ImmutableArray<string> path,
        CommandId commandId,
        string commandName)
    {
        CommandResult? result;

        try
        {
            result = await invocation.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (!Options.RethrowHandlerExceptions)
        {
            output.WriteDiagnostic(Diagnostic.Error(
                DiagnosticCodes.HandlerFailed,
                $"{commandName} failed in its invoker: " +
                $"{exception.GetType().Name}: {exception.Message}",
                commandName));

            return Complete(output, path, commandId, ExitCodes.Failure);
        }

        return CompleteInvocationResult(output, result, path, commandId, commandName);
    }

    private static int CompleteInvocationResult(
        ConsoleOutput output,
        CommandResult? result,
        ImmutableArray<string> path,
        CommandId commandId,
        string commandName)
    {
        if (result is null)
        {
            output.WriteDiagnostic(Diagnostic.Error(
                DiagnosticCodes.HandlerFailed,
                $"{commandName} returned a null result.",
                commandName));

            return Complete(output, path, commandId, ExitCodes.Failure);
        }

        if (result.Data is not null)
        {
            output.SetData(result.Data);
        }

        output.SetNextCommands(result.NextCommands);
        Report(output, result.Diagnostics);

        return Complete(output, path, commandId, result.ExitCode);
    }

    private int HandleMissingInvoker(
        CommandSyntax syntax,
        CatalogCommand command,
        CommandDescriptor descriptor,
        RouteResult route,
        ConsoleOutput output)
    {
        // A group invoked bare named a place in the tree, not a command. That it is a usage
        // error and not an empty success has to be said out loud: a machine consumer that
        // sees only exit 2 with no diagnostic cannot tell this from a crash.
        if (descriptor.HasSubcommands)
        {
            output.WriteDiagnostic(Diagnostic.Error(
                DiagnosticCodes.MissingSubcommand,
                $"'{string.Join(' ', route.Path)}' requires a subcommand.",
                descriptor.Name));

            EmitUsage(output, ResolvedRequest(syntax, command, route.Path), Owns(syntax, HelpOption));
            return Complete(output, route.Path, command.Id, ExitCodes.UsageError);
        }

        output.WriteDiagnostic(Diagnostic.Error(
            DiagnosticCodes.NoHandler,
            $"'{string.Join(' ', route.Path)}' has no handler in this application.",
            descriptor.Name));

        return Complete(output, route.Path, command.Id, ExitCodes.Failure);
    }

    private int RunUnresolved(
        CommandCatalog catalog,
        CommandSyntax rootSyntax,
        RouteResult route,
        StandardFlags flags,
        TerminalCapabilities terminal,
        ConsoleOutput output,
        OutputSlot slot,
        ImmutableArray<Diagnostic> inputDiagnostics,
        bool inputHasErrors)
    {
        ParseResult? rootParse = null;
        var rootSecretsAccepted = true;

        if (!route.Remaining.IsEmpty)
        {
            rootParse = ArgumentParser.Parse(rootSyntax, route.Remaining, _parser);
            rootSecretsAccepted = SeedSecrets(rootSyntax, rootParse, slot.Redactor);

            // The prescan is intentionally value-blind and stops at the first `--`. When an
            // option consumes that `--` as its value, a later --json/--no-color/--help/
            // --version is a real option to the parser even though the prescan never saw it.
            // Adopt those spellings from the actual parse before deciding the output mode.
            if (Owns(rootSyntax, HelpOption) && rootParse.TryGetOption(HelpOption.Name, out _))
            {
                flags = flags with { HelpLong = true };
            }

            if (Owns(rootSyntax, VersionOption) && rootParse.TryGetOption(VersionOption.Name, out _))
            {
                flags = flags with { Version = true };
            }

            AdoptLateStandardFlags(ref output, terminal, rootSyntax, rootParse, slot.Redactor);
            slot.Output = output;
        }

        // Deferred until after late standard flags are adopted: what the host already knows
        // belongs on stderr in text mode, but inside the envelope once --json is recognised.
        ReportInitialDiagnostics(slot, output);
        Report(output, catalog.Diagnostics);
        Report(output, inputDiagnostics);

        if (inputHasErrors)
        {
            Report(output, route.Diagnostics);
            EmitUsage(output, RootRequest(catalog, rootSyntax), Owns(rootSyntax, HelpOption));
            return Complete(output, [], null, ExitCodes.UsageError);
        }

        if (!rootSecretsAccepted)
        {
            output.WriteDiagnostic(SecretRejectedDiagnostic(rootSyntax.Command.Name));
            EmitUsage(output, RootRequest(catalog, rootSyntax), Owns(rootSyntax, HelpOption));
            return Complete(output, [], null, ExitCodes.UsageError);
        }

        if (flags.Version && !flags.Help)
        {
            // Reported before the version line, not swallowed: `acme --version buld` is still
            // a user who mistyped a command, and answering it with a version and exit 0 while
            // quietly dropping the RCL1001 would tell them all is well. The exit stays 0 —
            // the version request itself was granted — and the diagnostic rides along to
            // stderr, or into the envelope under --json.
            Report(output, route.Diagnostics);

            EmitVersion(output);
            return Complete(output, [], null, ExitCodes.Success);
        }

        Report(output, route.Diagnostics);

        var rootRequest = RootRequest(catalog, rootSyntax);

        if (rootParse is not null)
        {
            Report(output, WithoutDuplicatedUnknownCommands(rootParse.Diagnostics, route.Diagnostics));

            if (flags.Help)
            {
                return Complete(
                    output,
                    [],
                    null,
                    EmitHelp(output, rootRequest, catalog, isRoot: true, isExplicitHelp: true)
                        ? ExitCodes.Success
                        : ExitCodes.Failure);
            }

            // A line made only of valid global options names no command, but it is not a
            // usage error: there is nothing the user got wrong and, until now, there was
            // nothing to read either. An invalid option is still a usage error, and the
            // route's own errors (an unknown command, for example) must not be swallowed.
            if (route.HasErrors || rootParse.HasErrors || inputHasErrors)
            {
                EmitUsage(output, rootRequest, Owns(rootSyntax, HelpOption));
                return Complete(output, [], null, ExitCodes.UsageError);
            }

            return Complete(
                output,
                [],
                null,
                EmitHelp(output, rootRequest, catalog, isRoot: true, isExplicitHelp: flags.Help)
                    ? ExitCodes.Success
                    : ExitCodes.Failure);
        }

        // A bare invocation is a request for help, not a mistake: full help, standard output,
        // exit 0. An unknown command is a mistake, and a mistake is answered on standard
        // error with a usage reminder — printing the whole help there instead would bury the
        // one line that says what went wrong, and printing it on standard output would mean
        // `app buld 2>/dev/null` shows help and hides the error.
        if (route.HasErrors || inputHasErrors)
        {
            EmitUsage(output, rootRequest, Owns(rootSyntax, HelpOption));
            return Complete(output, [], null, ExitCodes.UsageError);
        }

        return Complete(
            output,
            [],
            null,
            EmitHelp(output, rootRequest, catalog, isRoot: true, isExplicitHelp: flags.Help)
                ? ExitCodes.Success
                : ExitCodes.Failure);
    }

    internal static ParserOptions BuildParserOptions(ApplicationOptions options)
    {
        var parser = options.Parser;

        if (options.HonorPosixlyCorrect && !parser.PosixlyCorrect)
        {
            string? posixlyCorrect;

            try
            {
                posixlyCorrect = options.EnvironmentVariableReader("POSIXLY_CORRECT");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                posixlyCorrect = null;
            }

            if (posixlyCorrect is not null)
            {
                parser = parser with { PosixlyCorrect = true };
            }
        }

        var enabled = options.InjectStandardOptions ? options.StandardOptions : StandardOptions.None;

        if (enabled == StandardOptions.None)
        {
            return parser;
        }

        if (ReferenceEquals(parser, ParserOptions.Default) && enabled == StandardOptions.All)
        {
            return DefaultInjectedParser;
        }

        var globals = parser.GlobalOptions;
        ImmutableArray<OptionDescriptor>.Builder? merged = null;
        var enabledOptions = EnabledStandardOptions(enabled);

        foreach (var injected in enabledOptions)
        {
            var taken = merged is null
                ? HasLongForm(globals, injected.Name)
                : HasLongForm(merged, injected.Name);

            if (taken)
            {
                continue;
            }

            merged ??= globals.ToBuilder();
            merged.Add(injected);
        }

        return merged is null ? parser : parser with { GlobalOptions = merged.ToImmutable() };
    }

    private static bool HasLongForm(ImmutableArray<OptionDescriptor> globals, string name)
    {
        foreach (var option in globals)
        {
            if (string.Equals(option.Name, name, StringComparison.Ordinal))
            {
                return true;
            }

            foreach (var alias in option.Aliases)
            {
                if (string.Equals(alias, name, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            if (option.SupportsNegation &&
                string.Equals(option.GetNegatedName(), name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasLongForm(ImmutableArray<OptionDescriptor>.Builder globals, string name)
    {
        foreach (var option in globals)
        {
            if (string.Equals(option.Name, name, StringComparison.Ordinal))
            {
                return true;
            }

            foreach (var alias in option.Aliases)
            {
                if (string.Equals(alias, name, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            if (option.SupportsNegation &&
                string.Equals(option.GetNegatedName(), name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static ImmutableArray<OptionDescriptor> EnabledStandardOptions(StandardOptions enabled)
    {
        var options = ImmutableArray.CreateBuilder<OptionDescriptor>(4);

        if ((enabled & StandardOptions.Help) != 0)
        {
            options.Add(HelpOption);
        }

        if ((enabled & StandardOptions.Version) != 0)
        {
            options.Add(VersionOption);
        }

        if ((enabled & StandardOptions.Json) != 0)
        {
            options.Add(JsonOption);
        }

        if ((enabled & StandardOptions.NoColor) != 0)
        {
            options.Add(NoColorOption);
        }

        return options.ToImmutable();
    }

    private static StandardFlags ResolveStandardFlags(StandardFlags prescan, CommandSyntax syntax)
        => new(
            prescan.HelpLong && Owns(syntax, HelpOption),
            prescan.HelpShort && ReferenceEquals(syntax.ResolveShort('h'), HelpOption),
            prescan.Version && Owns(syntax, VersionOption),
            prescan.Json && Owns(syntax, JsonOption),
            prescan.NoColor && Owns(syntax, NoColorOption));

    private bool OwnsGlobal(OptionDescriptor option)
    {
        var root = new CommandDescriptor
        {
            Id = Options.RootCommandId,
            Name = Options.Name,
        };

        return Owns(CommandSyntax.Create(root, _parser), option);
    }

    private static bool Owns(CommandSyntax syntax, OptionDescriptor option)
        => ReferenceEquals(
            syntax.ResolveLong(option.Name, allowAbbreviation: false).Option,
            option);

    /// <summary>
    /// Reads exact standard spellings from the raw arguments before their effective owner is known.
    /// </summary>
    /// <remarks>
    /// The scan is deliberately literal: only the exact tokens and only before <c>--</c>. It records
    /// candidates before routing, then <see cref="ResolveStandardFlags"/> keeps only spellings whose
    /// effective <see cref="CommandSyntax"/> still resolves to the descriptor injected by the
    /// framework. A host alias, short name, generated negation, or command-local option therefore
    /// keeps its own meaning. The scan still lets help and machine-readable output affect failures
    /// that cannot be parsed successfully.
    /// <para>
    /// The scan is deliberately not value-aware: `--output --json` records a json candidate even
    /// though the parser will consume the token as the output value. This is the documented
    /// standard-token precedence that makes `--help` work on a command line that cannot be parsed;
    /// a value that happens to be spelled like one of the four standard tokens therefore selects
    /// the framework behaviour. Callers that need a literal value must use the attached form or
    /// `--`.
    /// </para>
    /// </remarks>
    private static StandardFlags Prescan(IReadOnlyList<string> arguments)
    {
        var helpLong = false;
        var helpShort = false;
        var version = false;
        var json = false;
        var noColor = false;

        foreach (var argument in arguments)
        {
            if (argument == "--")
            {
                break;
            }

            switch (argument)
            {
                case "--help":
                    helpLong = true;
                    break;
                case "-h":
                    helpShort = true;
                    break;
                case "--version":
                    version = true;
                    break;
                case "--json":
                    json = true;
                    break;
                case "--no-color":
                    noColor = true;
                    break;
                default:
                    break;
            }
        }

        return new StandardFlags(helpLong, helpShort, version, json, noColor);
    }

    private static StandardFlags Prescan(ImmutableArray<InputToken> tokens)
    {
        var helpLong = false;
        var helpShort = false;
        var version = false;
        var json = false;
        var noColor = false;

        foreach (var token in tokens)
        {
            var argument = token.Text;

            if (argument == "--")
            {
                break;
            }

            switch (argument)
            {
                case "--help":
                    helpLong = true;
                    break;
                case "-h":
                    helpShort = true;
                    break;
                case "--version":
                    version = true;
                    break;
                case "--json":
                    json = true;
                    break;
                case "--no-color":
                    noColor = true;
                    break;
                default:
                    break;
            }
        }

        return new StandardFlags(helpLong, helpShort, version, json, noColor);
    }

    private static bool SeedSecrets(CommandSyntax syntax, ParseResult parse, SecretRedactor redactor)
        => SeedSecrets(
            syntax,
            redactor,
            (option, secrets) =>
            {
                if (!parse.TryGetOption(option.Name, out var parsed))
                {
                    return;
                }

                foreach (var value in parsed.Values)
                {
                    secrets.Add(value.Text);
                }
            },
            (argument, secrets) =>
            {
                if (!parse.TryGetArgument(argument.Name, out var parsed))
                {
                    return;
                }

                foreach (var value in parsed.Values)
                {
                    secrets.Add(value.Text);
                }
            });

    private static bool SeedSecrets(
        CommandSyntax syntax,
        SecretRedactor redactor,
        Action<OptionDescriptor, List<string?>> collectOptionValues,
        Action<ArgumentDescriptor, List<string?>> collectArgumentValues)
    {
        var secrets = new List<string?>();

        foreach (var option in syntax.Options)
        {
            if (option?.Secret != true)
            {
                continue;
            }

            if (option.DefaultValue is { Length: > 0 } declared)
            {
                secrets.Add(declared);
            }

            collectOptionValues(option, secrets);
        }

        foreach (var argument in syntax.Arguments)
        {
            if (argument?.Secret != true)
            {
                continue;
            }

            if (argument.DefaultValue is { Length: > 0 } declared)
            {
                secrets.Add(declared);
            }

            collectArgumentValues(argument, secrets);
        }

        return redactor.AddSecrets(secrets);
    }

    private static bool SeedBoundSecrets(CommandSyntax syntax, IParsedValues values, SecretRedactor redactor)
    {
        var secrets = new List<string?>();

        foreach (var option in syntax.Options)
        {
            if (option?.Secret == true)
            {
                CollectBoundSecretValues(values, option.Name, secrets);
            }
        }

        foreach (var argument in syntax.Arguments)
        {
            if (argument?.Secret == true)
            {
                CollectBoundSecretValues(values, argument.Name, secrets);
            }
        }

        return redactor.AddSecrets(secrets);
    }

    private static void CollectBoundSecretValues(IParsedValues values, string name, List<string?> secrets)
    {
        foreach (var value in values.GetRawValues(name))
        {
            if (value is null)
            {
                continue;
            }

            secrets.Add(value is string text ? text : DefaultValueText.From(value));
        }
    }

    private static Diagnostic SecretRejectedDiagnostic(string target)
        => Diagnostic.Error(
            DiagnosticCodes.SecretRejected,
            $"A secret value for '{target}' exceeds the maximum length of {SecretRedactor.MaxSecretLength} characters " +
            "and cannot be redacted safely. Shorten the secret or pass it through a different channel.",
            target);

    private static bool HasError(ImmutableArray<Diagnostic> diagnostics)
    {
        if (diagnostics.IsDefaultOrEmpty)
        {
            return false;
        }

        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic is not null && diagnostic.Severity == DiagnosticSeverity.Error)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Picks out the warnings, leaving the errors behind.
    /// </summary>
    /// <remarks>
    /// Used for the route's diagnostics on a resolved path, where the errors have already had
    /// their say through the parser — see <see cref="RunCoreAsync"/>.
    /// </remarks>
    private static ImmutableArray<Diagnostic> Warnings(ImmutableArray<Diagnostic> diagnostics)
    {
        if (diagnostics.IsDefaultOrEmpty)
        {
            return [];
        }

        var warnings = ImmutableArray.CreateBuilder<Diagnostic>(diagnostics.Length);

        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic is not null && diagnostic.Severity == DiagnosticSeverity.Warning)
            {
                warnings.Add(diagnostic);
            }
        }

        return warnings.ToImmutable();
    }

    /// <summary>
    /// Drops the parser's restatement of an unknown command the router already reported.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An unresolved root reaches the parser with the offending token still on the line, so both
    /// layers see the same mistake: the router calls it <c>Unknown command 'buld'</c> with the
    /// catalog's suggestions, and the parser calls it <c>'buld' is not an acme command</c> with the
    /// same suggestions. The router's is the better one — it walked the tree and knows where the
    /// word was expected — so it stays and the parser's restatement is dropped here.
    /// </para>
    /// <para>
    /// Matched on code and target rather than on position, because the two layers number the token
    /// differently: the parser's indices are relative to what the router left it, and both messages
    /// name the same word. Anything else the parser found is still reported.
    /// </para>
    /// </remarks>
    private static ImmutableArray<Diagnostic> WithoutDuplicatedUnknownCommands(
        ImmutableArray<Diagnostic> parsed,
        ImmutableArray<Diagnostic> routed)
    {
        if (parsed.IsDefaultOrEmpty || routed.IsDefaultOrEmpty)
        {
            return parsed;
        }

        HashSet<string>? targets = null;

        foreach (var diagnostic in routed)
        {
            if (diagnostic is not null
                && diagnostic.Code == DiagnosticCodes.UnknownCommand
                && diagnostic.Severity == DiagnosticSeverity.Error
                && diagnostic.Target is { } target)
            {
                targets ??= new HashSet<string>(StringComparer.Ordinal);
                targets.Add(target);
            }
        }

        if (targets is null)
        {
            return parsed;
        }

        var kept = ImmutableArray.CreateBuilder<Diagnostic>(parsed.Length);

        foreach (var diagnostic in parsed)
        {
            if (diagnostic is null)
            {
                continue;
            }

            if (diagnostic.Code == DiagnosticCodes.UnknownCommand
                && diagnostic.Target is { } target
                && targets.Contains(target))
            {
                continue;
            }

            kept.Add(diagnostic);
        }

        return kept.ToImmutable();
    }

    private void ReportInitialDiagnostics(OutputSlot slot, ConsoleOutput output)
    {
        if (slot.InitialDiagnosticsReported)
        {
            return;
        }

        Report(output, Options.InitialDiagnostics);
        slot.InitialDiagnosticsReported = true;
    }

    private static void Report(ConsoleOutput output, ImmutableArray<Diagnostic> diagnostics)
    {
        if (diagnostics.IsDefaultOrEmpty)
        {
            return;
        }

        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic is not null)
            {
                output.WriteDiagnostic(diagnostic);
            }
        }
    }

    private ICommandInvoker? SelectInvoker(CatalogCommand command)
    {
        ImmutableArray<ICommandInvoker> invokers;

        lock (_invokerGate)
        {
            invokers = _invokers;
        }

        foreach (var invoker in invokers)
        {
            if (invoker.CanInvoke(command.Id, command.InvocationTarget))
            {
                return invoker;
            }
        }

        return null;
    }

    private CommandSyntax GetSyntax(CommandCatalog catalog, CatalogCommand command)
    {
        // One immutable slot, read and written as a unit: two plain fields let a concurrent run
        // observe one command's syntax paired with another command and parse the wrong option table.
        var last = Volatile.Read(ref _lastSyntax);

        if (last is not null && ReferenceEquals(last.Command, command))
        {
            return last.Syntax;
        }

        var cache = Volatile.Read(ref _syntaxCache);

        if (cache is null)
        {
            if (last is null)
            {
                var first = CreateSyntax(catalog, command);
                Volatile.Write(ref _lastSyntax, new SyntaxSlot(command, first));
                return first;
            }

            var created = new ConditionalWeakTable<CatalogCommand, CommandSyntax>();
            created.GetValue(last.Command, _ => last.Syntax);
            cache = Interlocked.CompareExchange(ref _syntaxCache, created, null) ?? created;
        }

        var syntax = cache.GetValue(command, _ => CreateSyntax(catalog, command));
        Volatile.Write(ref _lastSyntax, new SyntaxSlot(command, syntax));
        return syntax;
    }

    private CommandSyntax CreateSyntax(CommandCatalog catalog, CatalogCommand command)
    {
        var projected = command.ToDescriptor();
        var full = command.FullDescriptor;
        var descriptor = ReferenceEquals(projected, full)
            ? projected
            : full with { Subcommands = projected.Subcommands };

        return CommandSyntax.Create(descriptor, _parser, catalog.GetRecursiveOptions(command));
    }

    private BindingOptions BindingDefaults()
    {
        if (Volatile.Read(ref _bindingDefaults) is { } cached)
        {
            return cached;
        }

        var defaults = Options.ConfigurationSources.IsEmpty
            && ReferenceEquals(Options.Converters, ValueConverterRegistry.Default)
            && Options.EnvironmentVariableReader == BindingOptions.DefaultEnvironmentVariableReader
            ? ValueBinder.DefaultBindingOptions
            : new BindingOptions
            {
                Converters = Options.Converters,
                ConfigurationSources = Options.ConfigurationSources,
                EnvironmentVariableReader = Options.EnvironmentVariableReader,
            };

        Volatile.Write(ref _bindingDefaults, defaults);
        return defaults;
    }

    private CommandSyntax RootSyntax(CommandCatalog catalog)
    {
        var cached = Volatile.Read(ref _rootSyntax);

        if (cached is not null && ReferenceEquals(cached.Catalog, catalog))
        {
            return cached.Syntax;
        }

        var root = new CommandDescriptor
        {
            Id = Options.RootCommandId,
            Name = Options.Name,
            Summary = Options.Summary,
            Description = Options.Description,
            Subcommands = catalog.ToDescriptors(),
        };

        var syntax = CommandSyntax.Create(root, _parser);
        Volatile.Write(ref _rootSyntax, new RootSyntaxSlot(catalog, syntax));
        return syntax;
    }

    private HelpRequest RootRequest(CommandCatalog catalog, CommandSyntax syntax)
    {
        return new HelpRequest
        {
            Syntax = syntax,
            InvocationPath = [Options.Name],

            // Every collision in the tree, not just the ones at the root: root help is the one
            // place that answers "what can this program run?", and the answer includes them.
            Shadowed = ShadowedCommand.Within(catalog),
        };
    }

    private bool EmitHelp(
        ConsoleOutput output,
        HelpRequest request,
        CommandCatalog catalog,
        bool isRoot,
        bool isExplicitHelp)
    {
        if (output.IsMachineReadable)
        {
            try
            {
                output.SetData(JsonHelpRenderer.Document(request));
                return true;
            }
            catch (Exception exception) when (IsSerializationFailure(exception))
            {
                output.SetData(null);
                output.WriteDiagnostic(Diagnostic.Error(
                    DiagnosticCodes.HandlerFailed,
                    $"The help model could not be serialized as JSON: " +
                    $"{exception.GetType().Name}: {exception.Message}",
                    request.Syntax.Command.Name));
                return false;
            }
        }

        var model = HelpModel.For(request);

        if (Options.Help.Renderer is { } renderer)
        {
            var context = new HelpRenderContext
            {
                Request = request,
                Model = model,
                Output = output,
                Options = Options,
                Catalog = catalog,
                IsRoot = isRoot,
                IsExplicitHelp = isExplicitHelp,
            };

            if (renderer(context))
            {
                return true;
            }
        }

        output.Write(TextHelpRenderer.RenderWithOptions(
            model, Options.Help.Resolve(output.Width, output.SupportsColor)));
        return true;
    }

    /// <summary>
    /// Writes the short usage reminder that answers a usage error.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The same <c>USAGE</c> block the full help renders — heading, then the invocation line
    /// indented under it — drawn from the same model, so the two cannot drift apart, and coloured
    /// by the host's help policy so the parts read apart at a glance. It goes to standard error,
    /// where the diagnostic that caused it went, followed by <c>Try '… --help' …</c>.
    /// </para>
    /// <para>
    /// The invocation line is never wrapped, unlike every other line this framework prints: it is
    /// something people copy, and a copied line that a terminal folded is a line that no longer
    /// runs.
    /// </para>
    /// </remarks>
    private void EmitUsage(ConsoleOutput output, HelpRequest request, bool hasFrameworkHelp)
    {
        if (output.IsMachineReadable)
        {
            // The envelope already carries the diagnostics, and its standard output belongs to it
            // alone. A usage reminder is advice for a human; there is no human here.
            return;
        }

        var model = HelpModel.ForUsage(request);
        var render = Options.Help.Resolve(output.Width, output.SupportsColor);
        var theme = render.Theme;
        var colon = render.HeadingsEndWithColon;

        foreach (var section in model.Sections)
        {
            if (section.Kind != HelpSectionKind.Synopsis)
            {
                continue;
            }

            output.WriteErrorLine();
            output.WriteErrorLine(theme.Style(
                theme.Heading,
                TextSanitizer.Escape(colon ? section.Heading + ":" : section.Heading)));

            foreach (var line in section.Paragraphs)
            {
                output.WriteErrorLine("  " + TextSanitizer.Escape(line));
            }
        }

        if (hasFrameworkHelp)
        {
            output.WriteErrorLine();
            output.WriteErrorLine($"Try '{TextSanitizer.Escape(model.InvocationName)} --help' for more information.");
        }
    }

    private void EmitVersion(ConsoleOutput output)
    {
        if (output.IsMachineReadable)
        {
            output.SetData(new JsonObject
            {
                ["name"] = JsonValue.Create(Options.Name),
                ["version"] = JsonValue.Create(Options.Version),

                // The number a plugin host checks before it loads anything of ours.
                ["contractVersion"] = JsonValue.Create(ContractVersion.Current),
            });

            return;
        }

        output.WriteLine(TextSanitizer.Escape($"{Options.Name} {Options.Version}"));
    }

    private void AdoptLateStandardFlags(
        ref ConsoleOutput output,
        TerminalCapabilities terminal,
        CommandSyntax syntax,
        ParseResult parse,
        SecretRedactor redaction)
    {
        if (Owns(syntax, NoColorOption) && parse.TryGetOption(NoColorOption.Name, out _))
        {
            output.DisableColor();
            terminal = terminal with { SupportsColor = false };
        }

        if (output.IsMachineReadable
            || !Owns(syntax, JsonOption)
            || !parse.TryGetOption(JsonOption.Name, out _))
        {
            return;
        }

        // The line asked for --json but the prescan missed it because an option consumed the `--`
        // that stood before it. Diagnostics are deferred until after adoption, so replace the
        // output with the machine-readable one and carry any diagnostics already recorded into
        // its envelope.
        var machine = new ConsoleOutput(
            terminal with { SupportsColor = false },
            machineReadable: true,
            Options.StandardOutput,
            Options.StandardError,
            redaction);

        foreach (var diagnostic in output.Diagnostics)
        {
            machine.WriteDiagnostic(diagnostic);
        }

        output = machine;
    }

    private static int Complete(
        ConsoleOutput output,
        ImmutableArray<string> path,
        CommandId? commandId,
        int exitCode)
    {
        if (output.IsMachineReadable)
        {
            var command = path.IsDefaultOrEmpty ? null : string.Join(' ', path);
            var diagnostics = output.Diagnostics;

            try
            {
                output.WriteEnvelope(new OutputEnvelope
                {
                    Command = command,
                    CommandId = commandId,
                    Status = OutputEnvelope.StatusFor(exitCode),
                    ExitCode = exitCode,
                    Data = output.Data,
                    NextCommands = output.NextCommands,
                    Diagnostics = diagnostics,
                });
            }
            catch (Exception exception) when (IsSerializationFailure(exception))
            {
                // The promise is one parseable document on standard output. A handler (or a
                // worker's setData event) can hand over a node the serializer refuses — too deep,
                // unsupported by the mode, or otherwise invalid. Keep the promise: replace the
                // payload with null, report why, and fail the run instead of letting the
                // exception escape with a stack trace and no envelope.
                var failedExit = exitCode == ExitCodes.Success ? ExitCodes.Failure : exitCode;

                output.WriteEnvelope(new OutputEnvelope
                {
                    Command = command,
                    CommandId = commandId,
                    Status = ExecutionStatus.Failure,
                    ExitCode = failedExit,
                    Data = null,
                    Diagnostics =
                    [
                        .. diagnostics,
                        Diagnostic.Error(
                            DiagnosticCodes.HandlerFailed,
                            $"The command produced structured output that could not be serialized as JSON: " +
                            $"{exception.GetType().Name}: {exception.Message}",
                            commandId?.Value),
                    ],
                });

                return failedExit;
            }
        }
        else
        {
            output.Flush();
        }

        return output.OutputFaulted && exitCode == ExitCodes.Success
            ? ExitCodes.Failure
            : exitCode;
    }

    private static bool IsSerializationFailure(Exception exception)
        => exception is JsonException
            or NotSupportedException
            or InvalidOperationException
            or ArgumentException;

    private sealed record SyntaxSlot(CatalogCommand Command, CommandSyntax Syntax);

    private sealed record RootSyntaxSlot(CommandCatalog Catalog, CommandSyntax Syntax);

    private sealed class OutputSlot
    {
        public ConsoleOutput? Output { get; set; }

        public SecretRedactor Redactor { get; init; } = new();

        public IProgressReporter? Progress { get; init; }

        public ImmutableArray<string> RoutePath { get; set; }

        public CommandId? RouteCommandId { get; set; }

        public bool InitialDiagnosticsReported { get; set; }
    }

    private readonly record struct StandardFlags(
        bool HelpLong,
        bool HelpShort,
        bool Version,
        bool Json,
        bool NoColor)
    {
        public bool Help => HelpLong || HelpShort;
    }

    /// <summary>
    /// Removes a late invoker when the plugin that supplied it unloads.
    /// </summary>
    private sealed class InvokerRegistration(CommandLineApplication application, ICommandInvoker invoker)
        : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            lock (application._invokerGate)
            {
                application._invokers = application._invokers.Remove(invoker);
            }
        }
    }
}
