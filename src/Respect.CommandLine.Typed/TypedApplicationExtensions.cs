namespace Respect.CommandLine.Typed;

/// <summary>
/// Adds typed commands to a <see cref="StaticCommandLineApplicationBuilder"/>.
/// </summary>
public static class TypedApplicationExtensions
{
    /// <summary>
    /// Adds the generated descriptor, converters, and handler for a typed command.
    /// </summary>
    /// <typeparam name="TArgs">The generated typed command arguments type.</typeparam>
    /// <param name="builder">The builder to add the command to.</param>
    /// <param name="handler">The handler invoked after the generated binder succeeds.</param>
    /// <returns>The same builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public static StaticCommandLineApplicationBuilder AddTypedCommand<TArgs>(
        this StaticCommandLineApplicationBuilder builder,
        ITypedCommandHandler<TArgs> handler)
        where TArgs : class, ITypedCommand<TArgs>
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(handler);

        var converters = TArgs.Converters;

        if (!converters.IsEmpty)
        {
            builder.Configure(options => options with { Converters = options.Converters.With(converters) });
        }

        return builder.Command(TArgs.Descriptor, new TypedCommandHandler<TArgs>(handler));
    }

    /// <summary>
    /// Adds a generated descriptor, its converters, and an already-adapted handler.
    /// </summary>
    /// <param name="builder">The builder to add the command to.</param>
    /// <param name="descriptor">The generated command descriptor.</param>
    /// <param name="converters">The generated converters to register.</param>
    /// <param name="handler">The adapted handler.</param>
    /// <returns>The same builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="builder"/>, <paramref name="descriptor"/>, or <paramref name="handler"/> is <see langword="null"/>.
    /// </exception>
    public static StaticCommandLineApplicationBuilder AddTypedCommand(
        this StaticCommandLineApplicationBuilder builder,
        CommandDescriptor descriptor,
        System.Collections.Immutable.ImmutableArray<IValueConverter> converters,
        ICommandHandler handler)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(handler);

        if (!converters.IsDefaultOrEmpty)
        {
            builder.Configure(options => options with { Converters = options.Converters.With(converters) });
        }

        return builder.Command(descriptor, handler);
    }
}

/// <summary>
/// Runs one generated typed command against a minimal one-command application.
/// </summary>
/// <remarks>
/// The generated application entry point routes by command name first and calls this helper with
/// only the selected command. Help, version, JSON, unknown routes, and other full-catalog paths
/// fall back to the complete generated application instead.
/// </remarks>
public static class TypedCommandRunner
{
    /// <summary>
    /// Builds a minimal closed application containing only one typed command.
    /// </summary>
    /// <typeparam name="TArgs">The generated typed command arguments type.</typeparam>
    /// <param name="options">The application options shared by the generated host.</param>
    /// <param name="handler">The selected command's handler.</param>
    /// <returns>A closed one-command application.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public static StaticCommandLineApplication Create<TArgs>(
        ApplicationOptions options,
        ITypedCommandHandler<TArgs> handler)
        where TArgs : class, ITypedCommand<TArgs>
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(handler);

        var builder = StaticCommandLineApplication.Create(options);
        var converters = TArgs.Converters;

        if (!converters.IsEmpty)
        {
            builder.Configure(current => current with { Converters = current.Converters.With(converters) });
        }

        builder.Command(TArgs.Descriptor, new TypedCommandHandler<TArgs>(handler));
        return builder.Build();
    }

    /// <summary>
    /// Runs one typed command through the standard application pipeline, registering only that
    /// command's descriptor, converters, and handler.
    /// </summary>
    /// <typeparam name="TArgs">The generated typed command arguments type.</typeparam>
    /// <param name="arguments">The arguments, including the command name.</param>
    /// <param name="options">The application options shared by the generated host.</param>
    /// <param name="handler">The selected command's handler.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The process exit code.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/>, <paramref name="options"/>, or <paramref name="handler"/> is <see langword="null"/>.</exception>
    public static ValueTask<int> RunAsync<TArgs>(
        IReadOnlyList<string> arguments,
        ApplicationOptions options,
        ITypedCommandHandler<TArgs> handler,
        CancellationToken cancellationToken = default)
        where TArgs : class, ITypedCommand<TArgs>
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return Create(options, handler).RunAsync(arguments, cancellationToken);
    }
}
