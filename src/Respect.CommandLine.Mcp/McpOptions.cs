namespace Respect.CommandLine;

/// <summary>
/// Configures how an application's command catalog is projected into an MCP server.
/// </summary>
/// <remarks>
/// The defaults expose every visible leaf command as a tool, every command descriptor and the
/// output envelope schema as resources, and no built-in plumbing commands. The options are a
/// small set of deliberate exceptions for hosts that need to rename the server, hide commands,
/// or expose extra commands.
/// </remarks>
public sealed record McpOptions
{
    /// <summary>
    /// Gets the MCP server name advertised in <c>serverInfo</c>, or <see langword="null"/> to use
    /// <see cref="ApplicationOptions.Name"/>.
    /// </summary>
    public string? ServerName { get; init; }

    /// <summary>
    /// Gets the human-readable MCP server title, or <see langword="null"/> to reuse the server name.
    /// </summary>
    public string? ServerTitle { get; init; }

    /// <summary>
    /// Gets the instructions sent to clients during initialization, or <see langword="null"/> for
    /// generated guidance describing the result envelope, diagnostics, and resources.
    /// </summary>
    public string? Instructions { get; init; }

    /// <summary>Gets a value indicating whether hidden commands and hidden options are exposed.</summary>
    public bool IncludeHidden { get; init; }

    /// <summary>
    /// Gets a value indicating whether resources are exposed. When <see langword="false"/>,
    /// <c>resources/*</c> methods are not advertised and answer with a method-not-found error.
    /// </summary>
    public bool ExposeResources { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether commands contributed by optional Respect packages, such as
    /// shell completion, are exposed alongside the host's commands. The MCP commands themselves
    /// are always excluded so an agent cannot recursively start another server.
    /// </summary>
    public bool IncludeBuiltInCommands { get; init; }

    /// <summary>
    /// Gets an optional additional filter applied after the structural rules. It receives every
    /// command that would otherwise be exposed, including hidden commands when
    /// <see cref="IncludeHidden"/> is set.
    /// </summary>
    public Func<CatalogCommand, bool>? ToolFilter { get; init; }

    /// <summary>Gets the security policy, confirmation, and audit configuration.</summary>
    public McpSecurityOptions Security { get; init; } = new();

    /// <summary>
    /// Gets the largest accepted newline-delimited JSON-RPC request frame in bytes.
    /// </summary>
    /// <remarks>
    /// Input is bounded so a client cannot make the server allocate without limit. Output is not
    /// bounded here because command results are ordinary application data controlled by the host.
    /// </remarks>
    public int MaxFrameBytes { get; init; } = 4 * 1024 * 1024;
}
