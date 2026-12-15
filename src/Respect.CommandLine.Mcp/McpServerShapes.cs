using System.Text.Json.Nodes;

namespace Respect.CommandLine;

internal sealed record McpServerIdentity(
    string Name,
    string Title,
    string Version,
    string? Description,
    string Instructions);

internal static class McpServerShapes
{
    internal static JsonObject Capabilities(McpOptions options, bool toolsListChanged)
    {
        var tools = new JsonObject();

        if (toolsListChanged)
        {
            tools["listChanged"] = true;
        }

        var capabilities = new JsonObject
        {
            ["tools"] = tools,
        };

        if (options.ExposeResources)
        {
            capabilities["resources"] = new JsonObject();
        }

        return capabilities;
    }

    internal static JsonObject ServerInfo(McpServerIdentity identity, McpProtocolContext context)
    {
        var info = new JsonObject
        {
            ["name"] = identity.Name,
            ["version"] = identity.Version,
        };

        if (context.SupportsTitles && !string.IsNullOrWhiteSpace(identity.Title))
        {
            info["title"] = identity.Title;
        }

        if (context.Modern && !string.IsNullOrWhiteSpace(identity.Description))
        {
            info["description"] = identity.Description;
        }

        return info;
    }

    internal static JsonObject Tool(McpTool tool, McpProtocolContext context)
    {
        var json = new JsonObject
        {
            ["name"] = tool.Name,
        };

        if (context.SupportsTitles && !string.IsNullOrWhiteSpace(tool.Title))
        {
            json["title"] = tool.Title;
        }

        json["description"] = tool.Description;
        json["inputSchema"] = tool.InputSchema.DeepClone();

        if (context.SupportsOutputSchema)
        {
            json["outputSchema"] = McpSchema.CreateOutputSchema(tool.OutputSchema);
        }

        if (context.Modern || string.CompareOrdinal(context.Version, "2025-03-26") >= 0)
        {
            json["annotations"] = tool.BuildAnnotations();
        }

        return json;
    }

    internal static JsonObject FinishResult(
        JsonObject result,
        McpProtocolContext context,
        McpServerIdentity identity)
    {
        if (context.Modern)
        {
            result["resultType"] = "complete";
            result["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/serverInfo"] = ServerInfo(identity, context),
            };
        }

        return result;
    }

    internal static JsonObject AddCaching(JsonObject result)
    {
        result["ttlMs"] = 0;
        result["cacheScope"] = "public";
        return result;
    }
}
