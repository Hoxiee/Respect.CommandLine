using System.Collections.Immutable;

#pragma warning disable RS0026 // A binary-compatible overload next to the limit-taking one.

namespace Respect.CommandLine;

/// <summary>
/// Adds shell completion to an application.
/// </summary>
public static class CompletionApplicationExtensions
{
    /// <summary>
    /// Registers the <c>completion</c> command and its subcommands with the released surface.
    /// </summary>
    /// <param name="application">The application to add completion to.</param>
    /// <param name="providers">The providers that <see cref="CompletionHint.Provider"/> may name.</param>
    /// <param name="providerTimeout">How long a provider is given.</param>
    /// <returns>The application, for chaining.</returns>
    public static CommandLineApplication AddCompletion(
        this CommandLineApplication application,
        IEnumerable<ICompletionProvider>? providers,
        TimeSpan? providerTimeout)
        => AddCompletion(application, providers, providerTimeout, maxItems: null);

    /// <summary>
    /// Registers the <c>completion</c> command and its subcommands.
    /// </summary>
    /// <param name="application">The application to add completion to.</param>
    /// <param name="providers">
    /// The providers that <see cref="CompletionHint.Provider"/> may name, or
    /// <see langword="null"/> for none. A name that no provider answers to completes to nothing.
    /// </param>
    /// <param name="providerTimeout">
    /// How long a provider is given, or <see langword="null"/> for the default. This runs inside a
    /// keypress; generous is not a kindness here.
    /// </param>
    /// <param name="maxItems">
    /// The most candidates one answer may carry, or <see langword="null"/> for
    /// <see cref="CompletionService.DefaultMaxItems"/>. Pass <c>0</c> for no limit.
    /// </param>
    /// <returns>The application, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="application"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The application's name cannot be written into a shell script. Raised here rather than when
    /// a script is asked for, so that the problem is visible at startup.
    /// </exception>
    /// <remarks>
    /// <para>
    /// Nothing else has to be configured, and no flag turns this on: referencing the package and
    /// calling this is the whole of it. That is the point of the package being separate — an
    /// application that does not want a <c>completion</c> command does not reference it, rather
    /// than referencing it and switching it off.
    /// </para>
    /// <para>
    /// The commands are registered through the ordinary <see cref="CommandRegistry"/>, so they
    /// take part in name conflicts, shadowing, and <c>--help --json</c> exactly as a plugin's
    /// commands would.
    /// </para>
    /// </remarks>
    public static CommandLineApplication AddCompletion(
        this CommandLineApplication application,
        IEnumerable<ICompletionProvider>? providers = null,
        TimeSpan? providerTimeout = null,
        int? maxItems = null)
    {
        ArgumentNullException.ThrowIfNull(application);

        var program = application.Options.Name;

        if (!CompletionScripts.IsValidProgramName(program))
        {
            throw new InvalidOperationException(
                $"'{program}' cannot be written into a shell script, so completion scripts cannot " +
                "be generated for it. Set ApplicationOptions.Name to a name made of letters, " +
                "digits, dots, dashes, and underscores.");
        }

        var service = new CompletionService(providers)
        {
            ProviderTimeout = providerTimeout ?? CompletionService.DefaultProviderTimeout,
            MaxItems = maxItems ?? CompletionService.DefaultMaxItems,
        };

        application.CompletionMaxItems = service.MaxItems;

        application.Registry.Register(new CommandContribution
        {
            Descriptor = CompletionCommands.Describe(program),
            SourceId = CompletionCommands.SourceId,
            Priority = CommandContribution.BuiltInPriority,
        });

        foreach (var shell in CompletionScripts.ShellNames)
        {
            application.Handlers.Add(
                CompletionCommands.ScriptId(shell), new CompletionCommands.ScriptHandler(shell, program));
        }

        application.Handlers.Add(
            CompletionCommands.CompleteId,
            new CompletionCommands.CompleteHandler(
                cancellationToken => application.Registry.GetCatalogAsync(cancellationToken),
                application.EffectiveParser,
                service));

        return application;
    }

    /// <summary>
    /// Adds the <c>completion</c> command to a closed static application before it is sealed.
    /// </summary>
    /// <param name="builder">The builder to add completion to.</param>
    /// <param name="providers">The providers that <see cref="CompletionHint.Provider"/> may name.</param>
    /// <param name="providerTimeout">How long a provider is given.</param>
    /// <returns>The same builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    public static StaticCommandLineApplicationBuilder AddCompletion(
        this StaticCommandLineApplicationBuilder builder,
        IEnumerable<ICompletionProvider>? providers,
        TimeSpan? providerTimeout)
        => AddCompletion(builder, providers, providerTimeout, maxItems: null);

    /// <summary>
    /// Adds the <c>completion</c> command to a closed static application before it is sealed.
    /// </summary>
    /// <param name="builder">The builder to add completion to.</param>
    /// <param name="providers">
    /// The providers that <see cref="CompletionHint.Provider"/> may name, or
    /// <see langword="null"/> for none.
    /// </param>
    /// <param name="providerTimeout">
    /// How long a provider is given, or <see langword="null"/> for the default.
    /// </param>
    /// <param name="maxItems">
    /// The most candidates one answer may carry, or <see langword="null"/> for
    /// <see cref="CompletionService.DefaultMaxItems"/>. Pass <c>0</c> for no limit.
    /// </param>
    /// <returns>The same builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The application's name cannot be written into a shell script. Raised here rather than when
    /// a script is asked for, so that the problem is visible at startup.
    /// </exception>
    /// <remarks>
    /// <para>
    /// The commands are added before <see cref="StaticCommandLineApplicationBuilder.Build"/> seals
    /// the tree, so they are ordinary members of the closed command set. Once built, the
    /// application still has no registry or way to add commands.
    /// </para>
    /// <para>
    /// The completion handler closes over the exact <see cref="CommandCatalog"/> produced by the
    /// build that contains it; rebuilding a changed builder gives each application its own tree.
    /// </para>
    /// </remarks>
    public static StaticCommandLineApplicationBuilder AddCompletion(
        this StaticCommandLineApplicationBuilder builder,
        IEnumerable<ICompletionProvider>? providers = null,
        TimeSpan? providerTimeout = null,
        int? maxItems = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var program = builder.Options.Name;

        if (!CompletionScripts.IsValidProgramName(program))
        {
            throw new InvalidOperationException(
                $"'{program}' cannot be written into a shell script, so completion scripts cannot " +
                "be generated for it. Set ApplicationOptions.Name to a name made of letters, " +
                "digits, dots, dashes, and underscores.");
        }

        var service = new CompletionService(providers)
        {
            ProviderTimeout = providerTimeout ?? CompletionService.DefaultProviderTimeout,
            MaxItems = maxItems ?? CompletionService.DefaultMaxItems,
        };

        builder.Command(CompletionCommands.Describe(program));

        foreach (var shell in CompletionScripts.ShellNames)
        {
            builder.Handler(
                CompletionCommands.ScriptId(shell),
                new CompletionCommands.ScriptHandler(shell, program));
        }

        builder.DeferredHandler(
            CompletionCommands.CompleteId,
            catalog => new CompletionCommands.CompleteHandler(
                _ => new ValueTask<CommandCatalog>(catalog),
                CommandLineApplication.BuildParserOptions(builder.Options),
                service));

        return builder;
    }
}
