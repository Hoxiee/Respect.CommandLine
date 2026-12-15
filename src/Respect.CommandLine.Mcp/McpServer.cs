#pragma warning disable RS0026 // Convenience overloads next to the explicit-options forms.

using System.Text.Json.Nodes;

namespace Respect.CommandLine;

internal interface IMcpHost
{
    ApplicationOptions Options { get; }

    bool SupportsCatalogChanges { get; }

    event EventHandler<CatalogChangedEventArgs>? CatalogChanged;

    ValueTask<CommandCatalog> GetCatalogAsync(CancellationToken cancellationToken);

    ValueTask<CommandExecutionResult> ExecuteAsync(
        IReadOnlyList<string> arguments,
        IProgressReporter? progress,
        CancellationToken cancellationToken);
}

internal sealed class ApplicationMcpHost : IMcpHost
{
    private readonly CommandLineApplication _application;

    internal ApplicationMcpHost(CommandLineApplication application)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
    }

    public ApplicationOptions Options => _application.Options;

    public bool SupportsCatalogChanges => true;

    public event EventHandler<CatalogChangedEventArgs>? CatalogChanged
    {
        add => _application.Registry.CatalogChanged += value;
        remove => _application.Registry.CatalogChanged -= value;
    }

    public ValueTask<CommandCatalog> GetCatalogAsync(CancellationToken cancellationToken)
        => _application.Registry.GetCatalogAsync(cancellationToken);

    public ValueTask<CommandExecutionResult> ExecuteAsync(
        IReadOnlyList<string> arguments,
        IProgressReporter? progress,
        CancellationToken cancellationToken)
        => _application.ExecuteAsync(
            arguments,
            new CommandExecutionOptions { Progress = progress },
            cancellationToken);
}

internal sealed class StaticMcpHost : IMcpHost
{
    private StaticCommandLineApplication? _application;

    internal StaticMcpHost()
    {
    }

    internal StaticMcpHost(StaticCommandLineApplication application)
    {
        _application = application ?? throw new ArgumentNullException(nameof(application));
    }

    public ApplicationOptions Options => Application.Options;

    public bool SupportsCatalogChanges => false;

    public event EventHandler<CatalogChangedEventArgs>? CatalogChanged
    {
        add { }
        remove { }
    }

    internal void Bind(StaticCommandLineApplication application)
    {
        ArgumentNullException.ThrowIfNull(application);
        _application = application;
    }

    public ValueTask<CommandCatalog> GetCatalogAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Application.Catalog);
    }

    public ValueTask<CommandExecutionResult> ExecuteAsync(
        IReadOnlyList<string> arguments,
        IProgressReporter? progress,
        CancellationToken cancellationToken)
        => Application.ExecuteAsync(
            arguments,
            new CommandExecutionOptions { Progress = progress },
            cancellationToken);

    private StaticCommandLineApplication Application
        => _application ?? throw new InvalidOperationException(
            "The MCP host is not bound to a built application yet.");
}

/// <summary>
/// An MCP server that projects one Respect command catalog as tools and resources.
/// </summary>
/// <remarks>
/// <para>
/// The server speaks newline-delimited JSON-RPC 2.0 over a pair of streams, which is the MCP
/// stdio transport. It supports the stateless 2026-07-28 protocol (per-request <c>_meta</c>,
/// <c>server/discover</c>, <c>resultType</c>) and the older initialization-handshake revisions
/// (through 2025-11-25, 2025-06-18, 2025-03-26, and 2024-11-05) on the same connection, choosing
/// the era from how the client opens.
/// </para>
/// <para>
/// Every tool call runs the ordinary command pipeline in captured mode and returns the standard
/// Respect output envelope in <c>structuredContent</c>. Parser and validator diagnostics,
/// remedies, next-command hints, structured data, and redaction therefore reach agents unchanged.
/// </para>
/// </remarks>
public sealed class McpServer
{
    private readonly IMcpHost _host;
    private readonly McpOptions _options;
    private readonly McpSecurityPolicy _security;
    private readonly McpConfirmationState _confirmationState = new();
    private readonly object _projectionGate = new();
    private CommandCatalog? _projectionCatalog;
    private McpCatalogProjection? _projection;

    internal McpServer(IMcpHost host, McpOptions options)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(options);

        if (options.MaxFrameBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxFrameBytes,
                "MaxFrameBytes must be positive.");
        }

        _host = host;
        _options = options;
        _security = new McpSecurityPolicy(options.Security ?? new McpSecurityOptions());
    }

    /// <summary>Creates a server over a mutable application and its current command registry.</summary>
    /// <param name="application">The application whose catalog is projected.</param>
    /// <param name="options">The projection options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The server.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="application"/> is <see langword="null"/>.</exception>
    public static McpServer Create(CommandLineApplication application, McpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(application);
        return new McpServer(new ApplicationMcpHost(application), options ?? new McpOptions());
    }

    /// <summary>Creates a server over a sealed static application.</summary>
    /// <param name="application">The application whose sealed catalog is projected.</param>
    /// <param name="options">The projection options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The server.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="application"/> is <see langword="null"/>.</exception>
    public static McpServer Create(StaticCommandLineApplication application, McpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(application);
        return new McpServer(new StaticMcpHost(application), options ?? new McpOptions());
    }

    /// <summary>
    /// Serves MCP messages from <paramref name="input"/> to <paramref name="output"/> until input ends
    /// or cancellation is requested.
    /// </summary>
    /// <param name="input">The UTF-8 newline-delimited JSON-RPC input stream.</param>
    /// <param name="output">The UTF-8 newline-delimited JSON-RPC output stream.</param>
    /// <param name="cancellationToken">Stops the server and cancels in-flight tool calls.</param>
    /// <returns>
    /// <see cref="ExitCodes.Success"/> after a clean end of input, or
    /// <see cref="ExitCodes.Failure"/> when the output stream cannot be written.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> or <paramref name="output"/> is <see langword="null"/>.</exception>
    public ValueTask<int> RunAsync(
        Stream input,
        Stream output,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        return new McpSession(this, input, output).RunAsync(cancellationToken);
    }

    /// <summary>
    /// Builds the machine-readable manifest of the MCP surface: server identity, capabilities,
    /// tools, resources, and resource templates.
    /// </summary>
    /// <param name="cancellationToken">Cancels catalog resolution.</param>
    /// <returns>A fresh JSON object owned by the caller.</returns>
    public async ValueTask<JsonObject> DescribeAsync(CancellationToken cancellationToken = default)
    {
        var projection = await GetProjectionAsync(cancellationToken).ConfigureAwait(false);
        var identity = Identity;
        var context = new McpProtocolContext(true, McpVersions.Modern);
        var tools = new JsonArray();

        foreach (var tool in projection.Tools)
        {
            tools.Add((JsonNode?)McpServerShapes.Tool(tool, context));
        }

        var manifest = new JsonObject
        {
            ["server"] = McpServerShapes.ServerInfo(identity, context),
            ["protocolVersions"] = McpJson.StringArray([McpVersions.Modern]),
            ["legacyProtocolVersions"] = McpJson.StringArray(McpVersions.Legacy),
            ["capabilities"] = McpServerShapes.Capabilities(_options, _host.SupportsCatalogChanges),
            ["instructions"] = identity.Instructions,
            ["tools"] = tools,
            ["resources"] = _options.ExposeResources
                ? McpResources.ListResources(context, identity.Name)
                : new JsonArray(),
            ["resourceTemplates"] = _options.ExposeResources
                ? McpResources.ListResourceTemplates(context)
                : new JsonArray(),
        };

        return manifest;
    }

    internal IMcpHost Host => _host;

    internal McpOptions Options => _options;

    internal McpSecurityPolicy Security => _security;

    internal McpConfirmationState ConfirmationState => _confirmationState;

    internal McpServerIdentity Identity
    {
        get
        {
            var application = _host.Options;
            var name = string.IsNullOrWhiteSpace(_options.ServerName) ? application.Name : _options.ServerName!;
            var title = string.IsNullOrWhiteSpace(_options.ServerTitle) ? name : _options.ServerTitle!;
            var description = string.IsNullOrWhiteSpace(application.Description)
                ? (string.IsNullOrWhiteSpace(application.Summary) ? null : application.Summary.Trim())
                : application.Description.Trim();
            var instructions = _options.Instructions ?? DefaultInstructions(name);

            return new McpServerIdentity(name, title, application.Version, description, instructions);
        }
    }

    internal async ValueTask<McpCatalogProjection> GetProjectionAsync(CancellationToken cancellationToken)
    {
        var catalog = await _host.GetCatalogAsync(cancellationToken).ConfigureAwait(false);
        var application = _host.Options;

        lock (_projectionGate)
        {
            if (_projection is not null && ReferenceEquals(_projectionCatalog, catalog))
            {
                return _projection;
            }

            var projection = McpCatalogProjection.Build(catalog, application, _options, _security);
            _projectionCatalog = catalog;
            _projection = projection;
            return projection;
        }
    }

    private string DefaultInstructions(string name)
    {
        var instructions =
            $"This MCP server exposes the commands of '{name}' as tools. Call a tool with a JSON object " +
            "matching its inputSchema. Every tool returns a Respect.CommandLine result envelope in " +
            "structuredContent with status, exitCode, data, nextCommands, and diagnostics. When a call " +
            "fails, read diagnostics for codes, remedies, and suggestions before retrying.";

        if (_options.ExposeResources)
        {
            instructions +=
                " Read respect://commands for command descriptors and respect://schema/output for the " +
                "result schema.";
        }

        return instructions;
    }
}
