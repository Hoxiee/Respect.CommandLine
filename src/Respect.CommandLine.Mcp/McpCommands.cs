using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// The built-in <c>mcp</c> command group: <c>mcp serve</c> and <c>mcp describe</c>.
/// </summary>
public static class McpCommands
{
    /// <summary>The source identifier the commands are registered under.</summary>
    public const string SourceId = "respect.mcp";

    /// <summary>Gets the identifier of the <c>mcp</c> group.</summary>
    public static CommandId GroupId { get; } = new("respect.mcp");

    /// <summary>Gets the identifier of the <c>mcp serve</c> command.</summary>
    public static CommandId ServeId { get; } = new("respect.mcp.serve");

    /// <summary>Gets the identifier of the <c>mcp describe</c> command.</summary>
    public static CommandId DescribeId { get; } = new("respect.mcp.describe");

    /// <summary>Builds the <c>mcp</c> descriptor tree.</summary>
    /// <returns>The descriptor, with <c>serve</c> and <c>describe</c> subcommands.</returns>
    public static CommandDescriptor Describe()
    {
        var serve = new CommandDescriptor
        {
            Id = ServeId,
            Name = "serve",
            Summary = "Run this program as an MCP server over standard input and output.",
            Description =
                "Reads newline-delimited JSON-RPC 2.0 MCP messages from standard input and writes " +
                "responses to standard output. Every visible leaf command in the catalog is exposed " +
                "as a tool, and the command model is exposed as resources. Supported protocol " +
                "revisions are 2026-07-28 (stateless) and the initialization-handshake revisions " +
                "through 2025-11-25. Security can be tightened per process with --read-only, " +
                "--allow, --deny, --confirm, and --audit.",
            Options = [.. McpCommandSecurity.CreateOptions()],
        };

        var describe = new CommandDescriptor
        {
            Id = DescribeId,
            Name = "describe",
            Aliases = ["manifest"],
            Summary = "Print the MCP tool and resource manifest as JSON.",
            Description =
                "Builds the MCP projection of the current command catalog without starting a " +
                "server: server identity, protocol versions, capabilities, tools with their JSON " +
                "Schemas and annotations, resources, and resource templates. This is the document " +
                "to feed into documentation, tests, or a client-config generator.",
        };

        return new CommandDescriptor
        {
            Id = GroupId,
            Name = "mcp",
            Summary = "Expose this program to AI agents with the Model Context Protocol.",
            Description =
                "Serves the same command declarations that drive parsing, help, completion, and " +
                "--json output as MCP tools and resources, with structured result envelopes and " +
                "diagnostics preserved end to end.",
            Subcommands = [serve, describe],
        };
    }
}

internal sealed class McpServeHandler(IMcpHost host, McpOptions options) : ICommandHandler
{
    public async ValueTask<CommandResult> ExecuteAsync(
        CommandContext context,
        CancellationToken cancellationToken)
    {
        if (context.Output is ConsoleOutput consoleOutput)
        {
            consoleOutput.SuppressEnvelope();
        }

        var resolution = McpCommandSecurity.Apply(options, context.Values);

        try
        {
            var server = new McpServer(host, resolution.Options);
            var exitCode = await server.RunAsync(
                Console.OpenStandardInput(),
                Console.OpenStandardOutput(),
                cancellationToken).ConfigureAwait(false);

            return CommandResult.FromExitCode(exitCode);
        }
        finally
        {
            resolution.OwnedResource?.Dispose();
        }
    }
}

internal sealed class McpDescribeHandler(IMcpHost host, McpOptions options) : ICommandHandler
{
    public async ValueTask<CommandResult> ExecuteAsync(
        CommandContext context,
        CancellationToken cancellationToken)
    {
        var server = new McpServer(host, options);
        var manifest = await server.DescribeAsync(cancellationToken).ConfigureAwait(false);

        if (context.Output.IsMachineReadable)
        {
            context.Output.SetData(manifest);
        }
        else
        {
            context.Output.WriteLine(manifest.ToJsonString(CommandModelJson.IndentedOptions));
        }

        return CommandResult.Success;
    }
}
