using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    private ConditionalWeakTable<CommandDescriptor, CommandSyntax>? _syntaxCache;
    private ConditionalWeakTable<CommandDescriptor, CommandSyntax>.CreateValueCallback? _syntaxFactory;
    private CommandDescriptor? _lastSyntaxDescriptor;
    private CommandSyntax? _lastSyntax;
    private ImmutableArray<ICommandInvoker> _invokers;
    private CommandCatalog? _rootSyntaxCatalog;
    private CommandSyntax? _rootSyntax;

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
            new CommandHandlerRegistry())
    {
    }

    /// <summary>
    /// Creates an application over an immutable catalog, without a mutable registry behind it.
    /// </summary>
    internal CommandLineApplication(
        CommandCatalog catalog,
        ApplicationOptions? options,
        CommandHandlerRegistry handlers)
        : this(
            registry: null,
            closedCatalog: catalog ?? throw new ArgumentNullException(nameof(catalog)),
            options,
            handlers ?? throw new ArgumentNullException(nameof(handlers)))
    {
    }

    private CommandLineApplication(
        CommandRegistry? registry,
        CommandCatalog? closedCatalog,
        ApplicationOptions? options,
        CommandHandlerRegistry handlers)
    {
        _registry = registry;
        _closedCatalog = closedCatalog;
        Options = options ?? new ApplicationOptions();
        Handlers = handlers;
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

    /// <summary>
    /// Runs one command line.
    /// </summary>
    /// <param name="arguments">The arguments, without the program name.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The process exit code.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is <see langword="null"/>.</exception>
    public async ValueTask<int> RunAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var prescan = Prescan(arguments);
        var terminal = Options.Terminal ?? TerminalCapabilities.Detect();
        ConsoleOutput? output = null;

        if (!prescan.Json && !prescan.NoColor)
        {
            output = new ConsoleOutput(
                terminal, machineReadable: false, Options.StandardOutput, Options.StandardError);
            Report(output, Options.InitialDiagnostics);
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
            return await RunCoreAsync(arguments, prescan, terminal, output, token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var reportInitial = output is null;

            if (reportInitial)
            {
                // The run can be cancelled before routing has told us which command the line
                // names. The root syntax is the most specific answer available then, and it is
                // also the only one that matters for --json and --no-color: both are globals.
                if (prescan.NoColor && OwnsGlobal(NoColorOption))
                {
                    terminal = terminal with { SupportsColor = false };
                }

                output = new ConsoleOutput(
                    terminal,
                    prescan.Json && OwnsGlobal(JsonOption),
                    Options.StandardOutput,
                    Options.StandardError);
                Report(output, Options.InitialDiagnostics);
            }

            output!.WriteDiagnostic(Diagnostic.Error(
                DiagnosticCodes.Cancelled, "The run was interrupted before it finished."));

            return Complete(output, [], null, ExitCodes.Cancelled);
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

    private async ValueTask<int> RunCoreAsync(
        IReadOnlyList<string> arguments,
        StandardFlags prescan,
        TerminalCapabilities terminal,
        ConsoleOutput? output,
        CancellationToken cancellationToken)
    {
        var catalog = _closedCatalog
            ?? await _registry!.GetCatalogAsync(cancellationToken).ConfigureAwait(false);

        if (Options.FailOnCatalogErrors && (catalog.HasErrors || HasError(Options.InitialDiagnostics)))
        {
            var needsInitialReport = output is null;

            if (needsInitialReport && prescan.NoColor && OwnsGlobal(NoColorOption))
            {
                terminal = terminal with { SupportsColor = false };
            }

            var machineReadable = prescan.Json && OwnsGlobal(JsonOption);
            output ??= new ConsoleOutput(
                terminal, machineReadable, Options.StandardOutput, Options.StandardError);

            if (needsInitialReport)
            {
                Report(output, Options.InitialDiagnostics);
            }

            Report(output, catalog.Diagnostics);
            return Complete(output, [], null, ExitCodes.ConfigurationError);
        }

        var route = CommandRouter.Route(catalog, arguments, _parser);
        CommandDescriptor? descriptor = null;
        var syntax = route.IsResolved
            ? GetSyntax(descriptor = route.Command!.ToDescriptor())
            : RootSyntax(catalog);
        var flags = ResolveStandardFlags(prescan, syntax);

        if (flags.NoColor)
        {
            terminal = terminal with { SupportsColor = false };
        }

        var reportInitial = output is null;
        output ??= new ConsoleOutput(terminal, flags.Json, Options.StandardOutput, Options.StandardError);

        // What the host already knows goes out first: it happened first, and a plugin that failed
        // to load is usually the explanation for a command the catalog does not have. If text output
        // was known before catalog construction, RunAsync already emitted these to reduce latency.
        if (reportInitial)
        {
            Report(output, Options.InitialDiagnostics);
        }

        // Registration problems are reported but do not by themselves fail the run: a conflict
        // between two plugins is not a reason to refuse a command line that touches neither.
        Report(output, catalog.Diagnostics);

        if (!route.IsResolved)
        {
            var rootSyntax = syntax;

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

            if (!route.Remaining.IsEmpty)
            {
                var rootParse = ArgumentParser.Parse(rootSyntax, route.Remaining, _parser);
                Report(output, WithoutDuplicatedUnknownCommands(rootParse.Diagnostics, route.Diagnostics));

                if (flags.Help)
                {
                    EmitHelp(output, rootRequest, catalog, isRoot: true, isExplicitHelp: true);
                    return Complete(output, [], null, ExitCodes.Success);
                }

                // A line made only of valid global options names no command, but it is not a
                // usage error: there is nothing the user got wrong and, until now, there was
                // nothing to read either. An invalid option is still a usage error, and the
                // route's own errors (an unknown command, for example) must not be swallowed.
                if (route.HasErrors || rootParse.HasErrors)
                {
                    EmitUsage(output, rootRequest, Owns(rootSyntax, HelpOption));
                    return Complete(output, [], null, ExitCodes.UsageError);
                }

                EmitHelp(output, rootRequest, catalog, isRoot: true, isExplicitHelp: flags.Help);
                return Complete(output, [], null, ExitCodes.Success);
            }

            // A bare invocation is a request for help, not a mistake: full help, standard output,
            // exit 0. An unknown command is a mistake, and a mistake is answered on standard
            // error with a usage reminder — printing the whole help there instead would bury the
            // one line that says what went wrong, and printing it on standard output would mean
            // `app buld 2>/dev/null` shows help and hides the error.
            if (route.HasErrors)
            {
                EmitUsage(output, rootRequest, Owns(rootSyntax, HelpOption));
                return Complete(output, [], null, ExitCodes.UsageError);
            }

            EmitHelp(output, rootRequest, catalog, isRoot: true, isExplicitHelp: flags.Help);
            return Complete(output, [], null, ExitCodes.Success);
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

        Report(output, syntax.Diagnostics);

        // The route's warnings — deprecations, chiefly — were collected while walking the whole
        // route, intermediate commands included, and are reported on every resolved path so that
        // `app old-cmd sub` warns about `old-cmd` and not only about the command it landed on,
        // `--help` included. Only the warnings: an error the router found on a resolved path was
        // left in the remaining tokens, and the parser reports it from there with the operand's
        // real index, so reporting both would say it twice. The final command's own deprecation
        // is in here too — the router warned about it as it walked past — which is why nothing
        // else in this method says it again.
        Report(output, Warnings(route.Diagnostics));

        if (flags.Help)
        {
            EmitHelp(output, Request(), catalog, isRoot: false, isExplicitHelp: true);
            return Complete(output, route.Path, command.Id, ExitCodes.Success);
        }

        var parse = ArgumentParser.Parse(syntax, route.Remaining, _parser);

        // Checked before the parse diagnostics are reported: someone who asked for help while also
        // mistyping something needs the help, and printing both would bury it.
        if (Owns(syntax, HelpOption) && parse.WasSpecified(HelpOption.Name))
        {
            EmitHelp(output, Request(), catalog, isRoot: false, isExplicitHelp: true);
            return Complete(output, route.Path, command.Id, ExitCodes.Success);
        }

        if (Owns(syntax, VersionOption) && parse.WasSpecified(VersionOption.Name))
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

        Report(output, binding.Diagnostics);

        if (binding.HasErrors)
        {
            EmitUsage(output, Request(), Owns(syntax, HelpOption));
            return Complete(output, route.Path, command.Id, ExitCodes.UsageError);
        }

        var invoker = SelectInvoker(command);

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

        var rawArguments = new string[arguments.Count];

        for (var index = 0; index < rawArguments.Length; index++)
        {
            rawArguments[index] = arguments[index];
        }

        var context = new CommandContext
        {
            Descriptor = descriptor,
            CommandPath = route.Path,
            Values = binding.Values,
            Output = output,
            Services = Options.Services,
            RawArguments = ImmutableCollectionsMarshal.AsImmutableArray(rawArguments),
        };

        var result = await invoker.InvokeAsync(context, cancellationToken).ConfigureAwait(false);
        Report(output, result.Diagnostics);

        return Complete(output, route.Path, command.Id, result.ExitCode);
    }

    internal static ParserOptions BuildParserOptions(ApplicationOptions options)
    {
        var parser = options.Parser;

        if (options.HonorPosixlyCorrect
            && !parser.PosixlyCorrect
            && options.EnvironmentVariableReader("POSIXLY_CORRECT") is not null)
        {
            parser = parser with { PosixlyCorrect = true };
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

    private static bool HasError(ImmutableArray<Diagnostic> diagnostics)
    {
        if (diagnostics.IsDefaultOrEmpty)
        {
            return false;
        }

        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Error)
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
            if (diagnostic.Severity == DiagnosticSeverity.Warning)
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
            if (diagnostic.Code == DiagnosticCodes.UnknownCommand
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

    private static void Report(ConsoleOutput output, ImmutableArray<Diagnostic> diagnostics)
    {
        if (diagnostics.IsDefaultOrEmpty)
        {
            return;
        }

        foreach (var diagnostic in diagnostics)
        {
            output.WriteDiagnostic(diagnostic);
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

    private CommandSyntax GetSyntax(CommandDescriptor descriptor)
    {
        if (ReferenceEquals(_lastSyntaxDescriptor, descriptor) && _lastSyntax is { } cached)
        {
            return cached;
        }

        if (_syntaxCache is null)
        {
            if (_lastSyntax is null)
            {
                var first = CreateSyntax(descriptor);
                _lastSyntaxDescriptor = descriptor;
                _lastSyntax = first;
                return first;
            }

            var previous = _lastSyntax;
            var previousDescriptor = _lastSyntaxDescriptor!;
            var cache = new ConditionalWeakTable<CommandDescriptor, CommandSyntax>();
            cache.GetValue(previousDescriptor, _ => previous);
            _syntaxFactory = CreateSyntax;
            Volatile.Write(ref _syntaxCache, cache);
        }

        var existing = Volatile.Read(ref _syntaxCache)!;
        var syntax = existing.GetValue(descriptor, _syntaxFactory!);
        _lastSyntaxDescriptor = descriptor;
        _lastSyntax = syntax;
        return syntax;
    }

    private CommandSyntax CreateSyntax(CommandDescriptor descriptor)
        => CommandSyntax.Create(descriptor, _parser);

    private BindingOptions BindingDefaults()
    {
        if (_bindingDefaults is not null)
        {
            return _bindingDefaults;
        }

        if (Options.ConfigurationSources.IsEmpty
            && ReferenceEquals(Options.Converters, ValueConverterRegistry.Default)
            && Options.EnvironmentVariableReader == BindingOptions.DefaultEnvironmentVariableReader)
        {
            _bindingDefaults = ValueBinder.DefaultBindingOptions;
            return _bindingDefaults;
        }

        _bindingDefaults = new BindingOptions
        {
            Converters = Options.Converters,
            ConfigurationSources = Options.ConfigurationSources,
            EnvironmentVariableReader = Options.EnvironmentVariableReader,
        };

        return _bindingDefaults;
    }

    private CommandSyntax RootSyntax(CommandCatalog catalog)
    {
        if (ReferenceEquals(Volatile.Read(ref _rootSyntaxCatalog), catalog)
            && Volatile.Read(ref _rootSyntax) is { } cached)
        {
            return cached;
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
        Volatile.Write(ref _rootSyntax, syntax);
        Volatile.Write(ref _rootSyntaxCatalog, catalog);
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

    private void EmitHelp(
        ConsoleOutput output,
        HelpRequest request,
        CommandCatalog catalog,
        bool isRoot,
        bool isExplicitHelp)
    {
        if (output.IsMachineReadable)
        {
            output.SetData(JsonHelpRenderer.Document(request));
            return;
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
                return;
            }
        }

        output.Write(TextHelpRenderer.RenderWithOptions(
            model, Options.Help.Resolve(output.Width, output.SupportsColor)));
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
            output.WriteErrorLine(theme.Style(theme.Heading, colon ? section.Heading + ":" : section.Heading));

            foreach (var line in section.Paragraphs)
            {
                output.WriteErrorLine("  " + line);
            }
        }

        if (hasFrameworkHelp)
        {
            output.WriteErrorLine();
            output.WriteErrorLine($"Try '{model.InvocationName} --help' for more information.");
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

        output.WriteLine($"{Options.Name} {Options.Version}");
    }

    private static int Complete(
        ConsoleOutput output,
        ImmutableArray<string> path,
        CommandId? commandId,
        int exitCode)
    {
        if (output.IsMachineReadable)
        {
            output.WriteEnvelope(new OutputEnvelope
            {
                Command = path.IsDefaultOrEmpty ? null : string.Join(' ', path),
                CommandId = commandId,
                Status = OutputEnvelope.StatusFor(exitCode),
                ExitCode = exitCode,
                Data = output.Data,
                Diagnostics = output.Diagnostics,
            });
        }
        else
        {
            output.Flush();
        }

        return exitCode;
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
