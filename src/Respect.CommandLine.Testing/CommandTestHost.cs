namespace Respect.CommandLine.Testing;

/// <summary>
/// Runs a Respect application in-process and returns captured command outcomes for tests.
/// </summary>
/// <remarks>
/// The host uses the same captured execution path as embedded hosts: arguments are literal tokens
/// (no response-file expansion or shell splitting), the configured standard writers are not
/// touched, and the returned result contains the redacted envelope and human text.
/// </remarks>
public sealed class CommandTestHost
{
    private readonly Func<IReadOnlyList<string>, CommandExecutionOptions?, CancellationToken, ValueTask<CommandExecutionResult>> _execute;

    /// <summary>Creates a test host over a sealed static application.</summary>
    /// <param name="application">The application under test.</param>
    /// <exception cref="ArgumentNullException"><paramref name="application"/> is <see langword="null"/>.</exception>
    public CommandTestHost(StaticCommandLineApplication application)
    {
        ArgumentNullException.ThrowIfNull(application);
        Options = application.Options;
        _execute = (arguments, options, cancellationToken) => options is null
            ? application.ExecuteAsync(arguments, cancellationToken)
            : application.ExecuteAsync(arguments, options, cancellationToken);
    }

    /// <summary>Creates a test host over a mutable application.</summary>
    /// <param name="application">The application under test.</param>
    /// <exception cref="ArgumentNullException"><paramref name="application"/> is <see langword="null"/>.</exception>
    public CommandTestHost(CommandLineApplication application)
    {
        ArgumentNullException.ThrowIfNull(application);
        Options = application.Options;
        _execute = (arguments, options, cancellationToken) => options is null
            ? application.ExecuteAsync(arguments, cancellationToken)
            : application.ExecuteAsync(arguments, options, cancellationToken);
    }

    /// <summary>Gets the application options.</summary>
    public ApplicationOptions Options { get; }

    /// <summary>Runs a command with literal arguments.</summary>
    /// <param name="arguments">The arguments, without the program name.</param>
    /// <returns>The captured outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is <see langword="null"/>.</exception>
    public ValueTask<CommandExecutionResult> RunAsync(params string[] arguments)
        => RunAsync(arguments, CancellationToken.None);

    /// <summary>Runs a command with literal arguments and a cancellation token.</summary>
    /// <param name="arguments">The arguments, without the program name.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The captured outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is <see langword="null"/>.</exception>
    public ValueTask<CommandExecutionResult> RunAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return _execute(arguments, null, cancellationToken);
    }

    /// <summary>Runs a command with literal arguments and host services.</summary>
    /// <param name="arguments">The arguments, without the program name.</param>
    /// <param name="options">Optional host services such as a progress reporter.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The captured outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    public ValueTask<CommandExecutionResult> RunAsync(
        IReadOnlyList<string> arguments,
        CommandExecutionOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(options);
        return _execute(arguments, options, cancellationToken);
    }
}
