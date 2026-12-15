using System.Collections.Immutable;
using System.Reflection;

namespace Respect.CommandLine;

/// <summary>
/// Everything a <see cref="CommandLineApplication"/> needs that is not the command set.
/// </summary>
/// <remarks>
/// Every impure edge the application has is a member here — the environment reader, the terminal,
/// the two writers, the clock-free rest. A test constructs this record and the run becomes
/// deterministic; nothing else in the pipeline reaches for a global.
/// </remarks>
public sealed record ApplicationOptions
{
    private readonly ImmutableArray<Diagnostic> _initialDiagnostics = [];

    private string? _name;
    private string? _version;

    /// <summary>Gets the program name used in help, version output, and the synopsis.</summary>
    /// <remarks>Defaults to the entry assembly's simple name, or <c>cli</c> when there is none.</remarks>
    public string Name
    {
        get => _name ?? DefaultName();
        init => _name = value;
    }

    /// <summary>Gets the version reported by <c>--version</c>.</summary>
    /// <remarks>
    /// Defaults to the entry assembly's informational version with any build metadata after
    /// <c>+</c> removed, so that a semver core and prerelease survive but a commit hash does not
    /// end up in a user-facing line.
    /// </remarks>
    public string Version
    {
        get => _version ?? DefaultVersion();
        init => _version = value;
    }

    /// <summary>Gets a one-line summary of the program, shown in root help.</summary>
    public string? Summary { get; init; }

    /// <summary>Gets the program's longer description, shown in root help.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the parser options; global options declared here are merged with the injected ones.</summary>
    public ParserOptions Parser { get; init; } = ParserOptions.Default;

    /// <summary>
    /// Gets the response-file expansion policy. Expanded by default for <c>@file</c> arguments
    /// with bounded size, depth, cycle and token limits.
    /// </summary>
    public ResponseFileOptions ResponseFiles { get; init; } = ResponseFileOptions.Default;

    /// <summary>Gets the converters used to bind values.</summary>
    public ValueConverterRegistry Converters { get; init; } = ValueConverterRegistry.Default;

    /// <summary>
    /// Gets secrets known before a run starts. Each run clones this redactor so runtime-discovered
    /// secrets never leak into another concurrent invocation.
    /// </summary>
    public SecretRedactor? Redaction { get; init; }

    /// <summary>Gets the configuration sources consulted after the environment.</summary>
    public ImmutableArray<IConfigurationSource> ConfigurationSources { get; init; } = [];

    /// <summary>Gets the environment reader used for option fallbacks.</summary>
    public Func<string, string?> EnvironmentVariableReader { get; init; } =
        BindingOptions.DefaultEnvironmentVariableReader;

    /// <summary>Gets the terminal capabilities, or <see langword="null"/> to detect them.</summary>
    public TerminalCapabilities? Terminal { get; init; }

    /// <summary>
    /// Gets how printed help is presented — which sections a reader sees, and whether and how it
    /// is coloured.
    /// </summary>
    /// <remarks>
    /// Defaults to <see cref="HelpOptions.Default"/>: every section, in the documented order,
    /// coloured wherever the terminal can show it. Governs the human text only; <c>--help --json</c>
    /// always carries every section.
    /// </remarks>
    public HelpOptions Help { get; init; } = HelpOptions.Default;

    /// <summary>Gets the writer standard output goes to, or <see langword="null"/> for the console.</summary>
    public TextWriter? StandardOutput { get; init; }

    /// <summary>Gets the writer standard error goes to, or <see langword="null"/> for the console.</summary>
    public TextWriter? StandardError { get; init; }

    /// <summary>Gets the invoker chain; the first invoker that accepts a command runs it.</summary>
    /// <remarks>
    /// Empty means one in-process invoker over the application's own handler registry, which is
    /// what a single-process host wants. A host that also serves out-of-process commands lists its
    /// invokers here, most specific first.
    /// </remarks>
    public ImmutableArray<ICommandInvoker> Invokers { get; init; } = [];

    /// <summary>Gets an additional handler resolver, consulted after the application's own registry.</summary>
    public ICommandHandlerResolver? Handlers { get; init; }

    /// <summary>Gets the service provider handed to each command.</summary>
    public IServiceProvider? Services { get; init; }

    /// <summary>
    /// Gets the standard options injected as globals.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Defaults to <see cref="StandardOptions.All"/>. A host that owns one of the spellings itself
    /// can select the rest — for example <c>Help | Version</c> — and leave <c>--json</c> to its own
    /// option or to the parser's unknown-option diagnostic.
    /// </para>
    /// <para>
    /// A host that declares its own global option under one of those names keeps it: the
    /// injection fills gaps rather than overriding, because a host that has thought about
    /// <c>--json</c> has thought about it more than this framework has. At the command level,
    /// <c>help</c> and <c>version</c> remain reserved; <c>json</c> and <c>no-color</c> may be
    /// declared locally and then shadow the global spelling.
    /// </para>
    /// </remarks>
    public StandardOptions StandardOptions { get; init; } = StandardOptions.All;

    /// <summary>
    /// Gets a value indicating whether the selected <see cref="StandardOptions"/> are injected.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see langword="true"/> by default, and it uses <see cref="StandardOptions"/> as written.
    /// <see langword="false"/> is the legacy off switch and forces
    /// <see cref="StandardOptions.None"/> regardless of <see cref="StandardOptions"/>.
    /// </para>
    /// <para>
    /// An option that is not injected is not known to the parser: <c>--help</c>, <c>--version</c>,
    /// <c>--json</c>, or <c>--no-color</c> then draw the ordinary unknown-option diagnostic, with
    /// its suggestions, instead of framework output.
    /// </para>
    /// </remarks>
    public bool InjectStandardOptions { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether the <c>POSIXLY_CORRECT</c> environment variable turns on
    /// <see cref="ParserOptions.PosixlyCorrect"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The parser performs no I/O, so somebody has to read the variable, and the application is
    /// the only layer that knows the process it belongs to. Presence alone is enough — an empty
    /// <c>POSIXLY_CORRECT=</c> still counts, matching glibc, which tests only for the variable
    /// rather than its value. That it differs from <c>NO_COLOR</c>, where the specification asks
    /// for a non-empty value, is a difference between the two conventions and not an oversight.
    /// </para>
    /// <para>
    /// It only ever turns the setting on: a host that set <see cref="ParserOptions.PosixlyCorrect"/>
    /// itself is not overruled by an absent variable.
    /// </para>
    /// </remarks>
    public bool HonorPosixlyCorrect { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether <c>Ctrl+C</c> is translated into cancellation for the
    /// duration of a run.
    /// </summary>
    /// <remarks>
    /// On by default, because exit 130 on interrupt is a convention users rely on and a host that
    /// forgets to wire it gets a process that ignores the interrupt. The subscription lasts only
    /// as long as the run.
    /// </remarks>
    public bool HandleConsoleCancellation { get; init; } = true;

    /// <summary>Gets a value indicating whether a handler's exception propagates instead of becoming a diagnostic.</summary>
    public bool RethrowHandlerExceptions { get; init; }

    /// <summary>
    /// Gets a value indicating whether a catalog that reports errors ends the run instead of
    /// only being reported.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Off by default, and deliberately: a name conflict between two plugins is not a reason to
    /// refuse a command line that touches neither, and a host whose third-party plugin is broken
    /// should still run its own commands. A host that composes its command set entirely from code
    /// it controls wants the opposite — a registration error there is a bug, and shipping a build
    /// that quietly drops a command is worse than one that will not start — so it turns this on
    /// and gets <see cref="ExitCodes.ConfigurationError"/> instead.
    /// </para>
    /// <para>
    /// An error in <see cref="InitialDiagnostics"/> counts as well: a host that calls its own
    /// setup failure an error and asks for errors to be fatal means both.
    /// </para>
    /// <para>
    /// Nothing is routed when this fires — not even <c>--help</c> or <c>--version</c>, which is
    /// the point, since a catalog the host rejected is not one to print help from. Under
    /// <c>--json</c> the envelope is still well formed and carries the diagnostics.
    /// </para>
    /// </remarks>
    public bool FailOnCatalogErrors { get; init; }

    /// <summary>
    /// Gets diagnostics the host produced before the run began, reported as though the run had
    /// produced them.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A host does work of its own before it hands over — discovering plugins, reading a
    /// configuration file — and that work has its own ways of failing. Without somewhere to put
    /// them, the host prints them itself, which means they miss the terminal rules, the colour
    /// decision, and the <c>--json</c> envelope: a script that asked for machine-readable output
    /// gets a line of prose in front of it.
    /// </para>
    /// <para>
    /// They are rendered before the catalog's own diagnostics, by the same path, and appear first
    /// in the envelope's <c>diagnostics</c> array. If one of them is an error and
    /// <see cref="FailOnCatalogErrors"/> is set, the run ends with
    /// <see cref="ExitCodes.ConfigurationError"/> just as a catalog error would.
    /// </para>
    /// </remarks>
    public ImmutableArray<Diagnostic> InitialDiagnostics
    {
        get => _initialDiagnostics;
        init => _initialDiagnostics = value.IsDefault ? [] : value;
    }

    /// <summary>Gets the identifier used for the synthetic root command that carries root help.</summary>
    public CommandId RootCommandId { get; init; } = new("root");

    private static string DefaultName()
        => Assembly.GetEntryAssembly()?.GetName().Name ?? "cli";

    private static string DefaultVersion()
    {
        var informational = Assembly.GetEntryAssembly()
            ?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (string.IsNullOrEmpty(informational))
        {
            return Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "0.0.0";
        }

        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? informational : informational[..plus];
    }
}
