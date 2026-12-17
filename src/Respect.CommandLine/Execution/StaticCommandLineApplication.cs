using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// A command-line application whose command tree is sealed when it is built.
/// </summary>
/// <remarks>
/// <para>
/// This is the closed counterpart to <see cref="CommandLineApplication"/>. It is created from
/// descriptors through <see cref="Create(string, string?, string?)"/> and
/// <see cref="StaticCommandLineApplicationBuilder"/>; the builder validates the whole tree once,
/// compiles it into an immutable <see cref="CommandCatalog"/>, and copies the handlers into the
/// application before returning it.
/// </para>
/// <para>
/// The resulting object has no registry, no provider source, no invoker chain to append to, and no
/// command or handler registration methods. Adding a command after <c>Build()</c> is not a
/// discouraged convention: there is no framework API on this type through which it can be done.
/// A plugin that is merely loaded into the process has nothing to call. Hostile in-process code
/// can still reflect over private fields, so process isolation remains the security boundary;
/// this type is an API guarantee for ordinary code, not a sandbox.
/// </para>
/// </remarks>
public sealed class StaticCommandLineApplication
{
    private readonly CommandLineApplication _application;

    internal StaticCommandLineApplication(
        CommandCatalog catalog,
        ApplicationOptions options,
        CommandHandlerRegistry handlers,
        CommandValidatorRegistry validators)
    {
        Catalog = catalog;
        _application = new CommandLineApplication(catalog, options, handlers, validators);
    }

    /// <summary>
    /// Starts building a closed application with the given program name.
    /// </summary>
    /// <param name="name">The program name used in help, version output, and the synopsis.</param>
    /// <param name="version">The version reported by <c>--version</c>, or <see langword="null"/> for the default.</param>
    /// <param name="summary">An optional one-line description shown in root help.</param>
    /// <returns>A builder whose command set is sealed by <see cref="StaticCommandLineApplicationBuilder.Build"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    public static StaticCommandLineApplicationBuilder Create(
        string name,
        string? version = null,
        string? summary = null)
    {
        ArgumentNullException.ThrowIfNull(name);

        var options = new ApplicationOptions { Name = name };

        if (version is not null)
        {
            options = options with { Version = version };
        }

        if (summary is not null)
        {
            options = options with { Summary = summary };
        }

        return new StaticCommandLineApplicationBuilder(options);
    }

    /// <summary>
    /// Starts building a closed application from an existing options record.
    /// </summary>
    /// <param name="options">The options for the application.</param>
    /// <returns>A builder whose command set is sealed by <see cref="StaticCommandLineApplicationBuilder.Build"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public static StaticCommandLineApplicationBuilder Create(ApplicationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new StaticCommandLineApplicationBuilder(options);
    }

    /// <summary>Gets the immutable options this application was built with.</summary>
    public ApplicationOptions Options => _application.Options;

    /// <summary>Gets the effective parser options the sealed application runs with.</summary>
    internal ParserOptions EffectiveParser => _application.EffectiveParser;

    /// <summary>
    /// Gets the immutable, already validated command tree.
    /// </summary>
    /// <remarks>
    /// The catalog is built once by the builder and never refreshed. There is no registry behind
    /// it and nothing to invalidate; every run uses this same tree.
    /// </remarks>
    public CommandCatalog Catalog { get; }

    /// <summary>Runs one command line against the sealed command tree.</summary>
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
        => _application.RunAsync(arguments, cancellationToken);

    /// <summary>Runs one command line and returns its structured outcome instead of writing it out.</summary>
    /// <param name="arguments">
    /// The arguments, without the program name. They are treated as literal tokens: response files
    /// are not expanded and no shell-style splitting is performed.
    /// </param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The exit code, the redacted output envelope, and the human text produced.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is <see langword="null"/>.</exception>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "ApiDesign",
        "RS0027:API with optional parameter(s) should have the most parameters amongst its public overloads",
        Justification = "The options overload takes a distinct host-services type and is additive.")]
    public ValueTask<CommandExecutionResult> ExecuteAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
        => _application.ExecuteAsync(arguments, cancellationToken);

    /// <summary>Runs one command line with optional host services and returns its structured outcome.</summary>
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
        => _application.ExecuteAsync(arguments, options, cancellationToken);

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
        => _application.ExecuteAsync(commandId, arguments, options, cancellationToken);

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
        => _application.ExecuteAsync(commandId, arguments, options, cancellationToken);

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
        => _application.ExecuteAsync(commandId, arguments, options, cancellationToken);
#pragma warning restore RS0026

    /// <summary>Splits one command-line string and runs it against the sealed command tree.</summary>
    /// <param name="commandLine">The line to split and run, without the program name.</param>
    /// <returns>The process exit code.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="commandLine"/> is <see langword="null"/>.</exception>
    public ValueTask<int> RunAsync(string commandLine) => _application.RunAsync(commandLine);

    /// <summary>Splits one command-line string and runs it against the sealed command tree.</summary>
    /// <param name="commandLine">The line to split and run, without the program name.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The process exit code.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="commandLine"/> is <see langword="null"/>.</exception>
    public ValueTask<int> RunAsync(
        string commandLine,
        CancellationToken cancellationToken)
        => _application.RunAsync(commandLine, cancellationToken);
}
