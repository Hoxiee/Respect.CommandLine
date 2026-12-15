#pragma warning disable RS0026 // Convenience overloads next to the explicit-options forms.

namespace Respect.CommandLine;

/// <summary>
/// Adds an MCP server surface to an application.
/// </summary>
public static class McpApplicationExtensions
{
    /// <summary>
    /// Registers <c>mcp serve</c> and <c>mcp describe</c> on a closed static application before it
    /// is sealed.
    /// </summary>
    /// <param name="builder">The builder to add the commands to.</param>
    /// <param name="options">The projection options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The same builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// The handlers are bound to the application built by <see cref="StaticCommandLineApplicationBuilder.Build"/>,
    /// so tool calls execute through the same sealed pipeline as ordinary commands.
    /// </remarks>
    public static StaticCommandLineApplicationBuilder AddMcp(
        this StaticCommandLineApplicationBuilder builder,
        McpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var resolved = options ?? new McpOptions();
        var host = new StaticMcpHost();

        builder.Command(McpCommands.Describe());
        builder.Handler(McpCommands.ServeId, new McpServeHandler(host, resolved));
        builder.Handler(McpCommands.DescribeId, new McpDescribeHandler(host, resolved));
        builder.Handler(McpCommands.ConfigId, new McpConfigHandler(host));
        builder.OnBuilt(host.Bind);

        return builder;
    }

    /// <summary>
    /// Registers the <c>mcp</c> command group on a mutable application.
    /// </summary>
    /// <param name="application">The application to add the commands to.</param>
    /// <param name="options">The projection options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The same application, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="application"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// The commands are ordinary contributions under <see cref="McpCommands.SourceId"/>, and
    /// tool calls read the registry snapshot fresh for each request, so runtime registration and
    /// removal are reflected by the next <c>tools/list</c> or <c>tools/call</c>.
    /// </remarks>
    public static CommandLineApplication AddMcp(
        this CommandLineApplication application,
        McpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(application);

        var resolved = options ?? new McpOptions();
        var host = new ApplicationMcpHost(application);

        application.Registry.Register(new CommandContribution
        {
            Descriptor = McpCommands.Describe(),
            SourceId = McpCommands.SourceId,
            Priority = CommandContribution.BuiltInPriority,
        });

        application.Handlers.Add(McpCommands.ServeId, new McpServeHandler(host, resolved));
        application.Handlers.Add(McpCommands.DescribeId, new McpDescribeHandler(host, resolved));
        application.Handlers.Add(McpCommands.ConfigId, new McpConfigHandler(host));

        return application;
    }
}
