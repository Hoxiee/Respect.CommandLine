using System.Text.Json.Nodes;

namespace Respect.CommandLine;

internal sealed record McpLaunch(string Command, IReadOnlyList<string> PrefixArguments);

internal static class McpClientConfig
{
    internal static McpLaunch ResolveLaunch(string? commandOverride, string fallbackCommand)
    {
        if (!string.IsNullOrWhiteSpace(commandOverride))
        {
            return new McpLaunch(commandOverride!, []);
        }

        var processPath = Environment.ProcessPath;

        if (string.IsNullOrWhiteSpace(processPath))
        {
            return new McpLaunch(fallbackCommand, []);
        }

        if (string.Equals(
                Path.GetFileNameWithoutExtension(processPath),
                "dotnet",
                StringComparison.OrdinalIgnoreCase))
        {
            var entry = Environment.GetCommandLineArgs().FirstOrDefault();
            return new McpLaunch(
                processPath!,
                string.IsNullOrWhiteSpace(entry) ? [] : [entry]);
        }

        return new McpLaunch(processPath!, []);
    }

    internal static JsonObject Build(
        string command,
        IEnumerable<string> arguments,
        string client,
        string serverName)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(serverName);

        var normalized = client.ToLowerInvariant();
        var vscode = normalized == "vscode";
        var args = new JsonArray();

        foreach (var argument in arguments)
        {
            args.Add((JsonNode?)JsonValue.Create(argument));
        }

        var entry = vscode
            ? new JsonObject
            {
                ["type"] = "stdio",
                ["command"] = command,
                ["args"] = args,
            }
            : new JsonObject
            {
                ["command"] = command,
                ["args"] = args,
            };

        return new JsonObject
        {
            [vscode ? "servers" : "mcpServers"] = new JsonObject
            {
                [serverName] = entry,
            },
        };
    }
}

internal sealed class McpConfigHandler(IMcpHost host) : ICommandHandler
{
    public ValueTask<CommandResult> ExecuteAsync(
        CommandContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var client = context.Values.GetValueOrDefault<string>("client") ?? "claude";
        var serverName = context.Values.GetValueOrDefault<string>("name");

        if (string.IsNullOrWhiteSpace(serverName))
        {
            serverName = host.Options.Name;
        }

        var launch = McpClientConfig.ResolveLaunch(
            context.Values.GetValueOrDefault<string>("command"),
            host.Options.Name);
        var arguments = new List<string>(launch.PrefixArguments.Count + 2);
        arguments.AddRange(launch.PrefixArguments);
        arguments.Add("mcp");
        arguments.Add("serve");

        var config = McpClientConfig.Build(launch.Command, arguments, client, serverName!);

        if (context.Output.IsMachineReadable)
        {
            context.Output.SetData(config);
        }
        else
        {
            context.Output.WriteLine(config.ToJsonString(CommandModelJson.IndentedOptions));
        }

        return ValueTask.FromResult(CommandResult.Success);
    }
}
