using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// The declarative command model exposed as MCP resources.
/// </summary>
/// <remarks>
/// The model is already serializable data, which is what makes this resource cheap and exact:
/// the same descriptors that drive parsing and help drive what an agent can read. The output
/// envelope schema is exposed beside the command tree so a client can inspect the result contract
/// without invoking a tool.
/// </remarks>
internal static class McpResources
{
    internal const string CommandsUri = "respect://commands";
    internal const string OutputSchemaUri = "respect://schema/output";
    internal const string CommandUriPrefix = "respect://commands/";
    internal const string CommandTemplateUri = "respect://commands/{id}";

    internal static JsonArray ListResources(McpProtocolContext context, string serverName)
    {
        var resources = new JsonArray();

        var commands = new JsonObject
        {
            ["uri"] = CommandsUri,
            ["name"] = "commands",
            ["description"] = "The complete MCP tool projection: command paths, stable ids, and descriptors.",
            ["mimeType"] = "application/json",
        };

        if (context.SupportsTitles)
        {
            commands["title"] = serverName + " commands";
        }

        resources.Add((JsonNode?)commands);

        var outputSchema = new JsonObject
        {
            ["uri"] = OutputSchemaUri,
            ["name"] = "output-schema",
            ["description"] = "JSON Schema of the result envelope returned in every tool's structuredContent.",
            ["mimeType"] = "application/schema+json",
        };

        if (context.SupportsTitles)
        {
            outputSchema["title"] = serverName + " tool output schema";
        }

        resources.Add((JsonNode?)outputSchema);
        return resources;
    }

    internal static JsonArray ListResourceTemplates(McpProtocolContext context)
    {
        var template = new JsonObject
        {
            ["uriTemplate"] = CommandTemplateUri,
            ["name"] = "command",
            ["description"] = "The full descriptor and inherited options of one command, by its stable id.",
            ["mimeType"] = "application/json",
        };

        if (context.SupportsTitles)
        {
            template["title"] = "Command descriptor";
        }

        return new JsonArray { (JsonNode?)template };
    }

    internal static JsonArray Read(
        CommandCatalog catalog,
        McpCatalogProjection projection,
        string uri,
        string serverName,
        McpProtocolContext context)
    {
        if (string.Equals(uri, CommandsUri, StringComparison.Ordinal))
        {
            return Contents(uri, "application/json", BuildCommandsDocument(projection, serverName).ToJsonString(CommandModelJson.Options));
        }

        if (string.Equals(uri, OutputSchemaUri, StringComparison.Ordinal))
        {
            return Contents(
                uri,
                "application/schema+json",
                McpSchema.CreateOutputSchema().ToJsonString(CommandModelJson.IndentedOptions));
        }

        if (uri.StartsWith(CommandUriPrefix, StringComparison.Ordinal))
        {
            var encoded = uri[CommandUriPrefix.Length..];
            string idText;

            try
            {
                idText = Uri.UnescapeDataString(encoded);
            }
            catch (UriFormatException)
            {
                throw NotFound(context, uri);
            }

            if (!CommandId.TryCreate(idText, out var id, out _)
                || !projection.TryGetToolByCommandId(id, out var tool)
                || tool is null)
            {
                throw NotFound(context, uri);
            }

            return Contents(
                uri,
                "application/json",
                BuildCommandDocument(catalog, tool.Command).ToJsonString(CommandModelJson.Options));
        }

        throw NotFound(context, uri);
    }

    private static JsonObject BuildCommandsDocument(McpCatalogProjection projection, string serverName)
    {
        var commands = new JsonArray();

        foreach (var tool in projection.Tools)
        {
            var entry = new JsonObject
            {
                ["id"] = tool.Command.Id.Value,
                ["path"] = McpJson.StringArray(tool.Command.Path),
                ["sourceId"] = tool.Command.SourceId,
                ["descriptor"] = SerializeDescriptor(tool.Command.ToDescriptor()),
            };

            commands.Add((JsonNode?)entry);
        }

        return new JsonObject
        {
            ["contractVersion"] = 1,
            ["server"] = serverName,
            ["commands"] = commands,
        };
    }

    private static JsonObject BuildCommandDocument(CommandCatalog catalog, CatalogCommand command)
    {
        var inherited = SanitizeOptions(catalog.GetRecursiveOptions(command));

        return new JsonObject
        {
            ["contractVersion"] = 1,
            ["id"] = command.Id.Value,
            ["path"] = McpJson.StringArray(command.Path),
            ["sourceId"] = command.SourceId,
            ["descriptor"] = SerializeDescriptor(command.ToDescriptor()),
            ["inheritedOptions"] = JsonSerializer.SerializeToNode(
                inherited,
                CommandModelJson.OptionListTypeInfo),
        };
    }

    private static JsonArray Contents(string uri, string mimeType, string text)
    {
        var contents = new JsonArray();

        contents.Add((JsonNode?)new JsonObject
        {
            ["uri"] = uri,
            ["mimeType"] = mimeType,
            ["text"] = text,
        });

        return contents;
    }

    private static JsonNode SerializeDescriptor(CommandDescriptor descriptor)
        => JsonSerializer.SerializeToNode(Sanitize(descriptor), CommandModelJson.DescriptorTypeInfo)
            ?? new JsonObject();

    private static CommandDescriptor Sanitize(CommandDescriptor descriptor)
    {
        var subcommands = ImmutableArray.CreateBuilder<CommandDescriptor>(descriptor.Subcommands.Length);

        foreach (var child in descriptor.Subcommands)
        {
            if (child is not null)
            {
                subcommands.Add(Sanitize(child));
            }
        }

        return descriptor with
        {
            Options = SanitizeOptions(descriptor.Options),
            Arguments = SanitizeArguments(descriptor.Arguments),
            Subcommands = subcommands.ToImmutable(),
        };
    }

    private static ImmutableArray<OptionDescriptor> SanitizeOptions(ImmutableArray<OptionDescriptor> options)
    {
        if (options.IsDefaultOrEmpty)
        {
            return [];
        }

        var safe = ImmutableArray.CreateBuilder<OptionDescriptor>(options.Length);

        foreach (var option in options)
        {
            if (option is null)
            {
                continue;
            }

            safe.Add(option.Secret && option.DefaultValue is { Length: > 0 }
                ? option with { DefaultValue = Redaction.Marker }
                : option);
        }

        return safe.ToImmutable();
    }

    private static ImmutableArray<ArgumentDescriptor> SanitizeArguments(ImmutableArray<ArgumentDescriptor> arguments)
    {
        if (arguments.IsDefaultOrEmpty)
        {
            return [];
        }

        var safe = ImmutableArray.CreateBuilder<ArgumentDescriptor>(arguments.Length);

        foreach (var argument in arguments)
        {
            if (argument is null)
            {
                continue;
            }

            safe.Add(argument.Secret && argument.DefaultValue is { Length: > 0 }
                ? argument with { DefaultValue = Redaction.Marker }
                : argument);
        }

        return safe.ToImmutable();
    }

    private static McpRpcException NotFound(McpProtocolContext context, string uri)
        => new(
            $"Resource not found: {uri}",
            context.ResourceNotFoundErrorCode);
}
