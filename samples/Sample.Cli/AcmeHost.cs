using System.Collections.Immutable;
using System.Globalization;
using Respect.CommandLine;

namespace Sample.Cli;

/// <summary>
/// The host: built-in commands as data, handlers beside them, completion by reference.
/// </summary>
/// <remarks>
/// Building the application is separated from running it so that the integration tests drive
/// exactly the host a user runs, rather than a rehearsal of it written in a test.
/// </remarks>
public static class AcmeHost
{
    /// <summary>The identifier of the built-in <c>build</c> command, which a plugin mounts into.</summary>
    public static CommandId BuildId { get; } = new("acme.build");

    /// <summary>
    /// Creates the application with its built-in commands registered.
    /// </summary>
    /// <param name="standardOutput">Where human and machine output goes, or <see langword="null"/> for the console.</param>
    /// <param name="standardError">Where diagnostics go, or <see langword="null"/> for the console.</param>
    /// <param name="loadPlugins">
    /// Given the registry and a handler registry, loads plugins into them and returns whatever
    /// loading had to say. Called before the application exists, because that is the only moment
    /// at which those diagnostics can be handed to it.
    /// </param>
    /// <returns>The application; its <see cref="CommandLineApplication.Registry"/> accepts plugins.</returns>
    public static CommandLineApplication Create(
        TextWriter? standardOutput = null,
        TextWriter? standardError = null,
        Func<CommandRegistry, CommandHandlerRegistry, IReadOnlyList<Diagnostic>>? loadPlugins = null)
    {
        var build = CommandBuilder.Create(BuildId.Value, "build")
            .Summary("Compile the project.")
            .Option("jobs", o => o.Short('j').Takes(ValueTypeRef.Int32).ValueName("N").Summary("Parallel jobs."))
            .Option("verbose", o => o.Short('v').Repeatable().Summary("Increase verbosity."))
            .Option("output", o => o.Short('o').Takes(ValueTypeRef.Path).ValueName("DIR").CompletesDirectories()
                .Summary("Output directory."))
            .Option("target", o => o.Takes(ValueTypeRef.String).AllowedValues("wasm", "native", "bundle")
                .Summary("Build target."))
            // Negatable, so `--no-cache' exists too. Deliberately not `--color': the host
            // already injects a global --no-color, and shadowing a global option is RCL2006.
            .Option("cache", o => o.Negatable().Summary("Use the build cache."))
            .Argument("project", a => a.Required().OfType(ValueTypeRef.Path).CompletesFiles("*.csproj")
                .Summary("Project to build."))
            .Example("acme build -j 8 --target wasm src/App.csproj")
            .Build();

        var repo = CommandBuilder.Create("acme.repo", "repo")
            .Summary("Manage repositories.")
            .Subcommand("acme.repo.new", "new", b => b
                .Summary("Create a repository.")
                .Option("bare", o => o.Summary("Create a bare repository."))
                .Argument("name", a => a.Required().Summary("Repository name.")))
            .Subcommand("acme.repo.sync", "sync", b => b
                .Summary("Sync with the remote.")
                .Option("push", o => o.Summary("Push rather than pull."))
                // The one thing a descriptor cannot state: which branches exist. The name is a
                // key into the table below, never a command line — see CompletionKind.Custom.
                .Option("branch", o => o.Short('b').Takes(ValueTypeRef.String).ValueName("NAME")
                    .Completion(new CompletionHint { Kind = CompletionKind.Custom, Provider = "branches" })
                    .Summary("Branch to sync."))
                .Argument("remote", a => a.Optional().Summary("Remote to sync with.")))
            .Build();

        var registry = new CommandRegistry();

        // Built-in priority, so a plugin that loads first cannot quietly take the name.
        _ = registry.Register(
        [
            new CommandContribution
            {
                Descriptor = build, SourceId = "acme", Priority = CommandContribution.BuiltInPriority,
            },
            new CommandContribution
            {
                Descriptor = repo, SourceId = "acme", Priority = CommandContribution.BuiltInPriority,
            },
        ]);

        // Plugins load here, before the application, so that a plugin this host refused is
        // reported by the application rather than by the host: same writer, same colour decision,
        // and inside the --json envelope instead of as a stray line in front of it.
        var pluginHandlers = new CommandHandlerRegistry();
        var loading = loadPlugins?.Invoke(registry, pluginHandlers) ?? [];

        var application = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "0.1.0-preview.1",
            Summary = "A sample host for Respect.CommandLine.",
            StandardOutput = standardOutput,
            StandardError = standardError,
            Terminal = standardOutput is null ? null : TerminalCapabilities.Plain,
            Handlers = pluginHandlers,
            InitialDiagnostics = [.. loading],

            // Everyday help is lighter than the full reference: the sections a reader rarely needs
            // mid-task are hidden here, and colour is on wherever the terminal supports it. The full
            // set is still there in `--help --json`.
            Help = HelpOptions.Compact,
        });

        application.Handlers
            .Add(BuildId, new EchoHandler())
            .Add(new CommandId("acme.repo.new"), new EchoHandler())
            .Add(new CommandId("acme.repo.sync"), new EchoHandler());

        application.AddCompletion([new BranchProvider()]);

        return application;
    }
}

/// <summary>Reports what it was given, so a command line can be seen to have arrived intact.</summary>
/// <remarks>
/// Written into both lanes deliberately. The prose lane is for the person watching; the data lane
/// is the same facts shaped for <c>jq</c>. A handler that only writes prose leaves <c>--json</c>
/// returning <c>"data": null</c>, which is a working envelope carrying nothing.
/// </remarks>
internal sealed class EchoHandler : ICommandHandler
{
    public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Output.WriteLine(string.Join(' ', context.CommandPath));

        foreach (var name in context.Values.Names)
        {
            var values = context.Values.GetRawValues(name);
            var rendered = values.Count == 0 ? "(set)" : string.Join(", ", values.Select(Render));
            var repeated = context.Values.GetOccurrenceCount(name) is var n && n > 1 ? $" x{n}" : string.Empty;
            context.Output.WriteLine($"  {name} = {rendered}{repeated}  [{context.Values.GetSource(name)}]");
        }

        // The data lane is only filled when something is reading it: the envelope is written in
        // machine-readable mode alone, so describing every bound value for a human who is looking
        // at the lines above is work with no reader. IOutput answers the question so a handler
        // does not have to guess.
        if (context.Output.IsMachineReadable)
        {
            context.Output.AddData("command", string.Join(' ', context.CommandPath));

            // One call, because every handler that wants this wants the same shape and was getting
            // it subtly wrong: it used to be thirty lines here, and the version it replaces
            // stringified a DateTimeOffset in the ambient culture. Opt-in rather than automatic —
            // the engine never puts the inputs in `data` on a handler's behalf, or every consumer's
            // schema would depend on what the user happened to type.
            context.Output.AddData("values", context.DescribeValues());
        }

        return ValueTask.FromResult(CommandResult.Success);
    }

    /// <summary>Renders a bound value for a person: lower-case booleans, invariant numbers.</summary>
    /// <remarks>
    /// Not <c>ToString()</c>: that yields <c>True</c>, which no command line writes, and formats
    /// numbers in the ambient culture, so the same build would print <c>1,5</c> on one machine and
    /// <c>1.5</c> on another.
    /// </remarks>
    private static string Render(object? value) => value switch
    {
        null => "(null)",
        bool flag => flag ? "true" : "false",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "(null)",
    };
}

/// <summary>Stands in for something only the host can know, such as a repository's branches.</summary>
/// <remarks>
/// Also the example of why <see cref="CompletionContext.Values"/> exists: which branches are worth
/// offering depends on which remote the line already names, and only the rest of the line can say.
/// </remarks>
internal sealed class BranchProvider : ICompletionProvider
{
    /// <summary>Which branch lives on which remote — the thing no descriptor can state.</summary>
    private static readonly (string Remote, string Branch, string Summary)[] Branches =
    [
        ("origin", "main", "The default branch."),
        ("origin", "develop", "Integration branch."),
        ("origin", "release/0.1", "Stabilizing 0.1."),
        ("upstream", "main", "The default branch."),
        ("upstream", "next", "Where the next release lands."),
    ];

    public string Name => "branches";

    public ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
        CompletionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        // `acme repo sync upstream -b <Tab>' must not offer a branch that only exists on origin.
        // The operand is read by name out of what the parser already found, so this answer cannot
        // disagree with what the command itself will see. Absent, and every remote is fair game.
        var remote = context.GetArgument("remote")?.Value;
        var items = ImmutableArray.CreateBuilder<CompletionItem>();
        var offered = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (candidate, branch, summary) in Branches)
        {
            var wrongRemote = remote is not null
                && !string.Equals(remote, candidate, StringComparison.Ordinal);

            if (wrongRemote || !branch.StartsWith(context.Word, StringComparison.Ordinal))
            {
                continue;
            }

            // `main' exists on both remotes; a menu listing it twice looks like a bug.
            if (offered.Add(branch))
            {
                items.Add(CompletionItem.For(branch, summary));
            }
        }

        return ValueTask.FromResult(items.ToImmutable());
    }
}
