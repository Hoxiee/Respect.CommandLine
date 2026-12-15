using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Mcp.Tests;

internal static class McpTestWire
{
    internal const string ModernMetaJson =
        """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"tests","version":"1.0"}}""";

    internal static JsonObject Object(string json)
        => JsonNode.Parse(json)!.AsObject();

    internal static string Request(int id, string method, string? parametersJson = null)
    {
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
        };

        if (parametersJson is not null)
        {
            request["params"] = JsonNode.Parse(parametersJson);
        }

        return request.ToJsonString();
    }

    internal static string ModernRequest(
        int id,
        string method,
        string? parametersJson = null,
        string? clientCapabilitiesJson = null,
        string? extraMetaJson = null)
    {
        var parameters = parametersJson is null
            ? new JsonObject()
            : JsonNode.Parse(parametersJson)!.AsObject();

        var meta = clientCapabilitiesJson is null
            ? JsonNode.Parse(ModernMetaJson)!.AsObject()
            : new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = JsonNode.Parse(clientCapabilitiesJson),
                ["io.modelcontextprotocol/clientInfo"] = new JsonObject
                {
                    ["name"] = "tests",
                    ["version"] = "1.0",
                },
            };

        if (extraMetaJson is not null)
        {
            foreach (var pair in JsonNode.Parse(extraMetaJson)!.AsObject())
            {
                meta[pair.Key] = pair.Value?.DeepClone();
            }
        }

        parameters["_meta"] = meta;
        return Request(id, method, parameters.ToJsonString());
    }

    internal static string Notification(string method, string? parametersJson = null)
    {
        var notification = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };

        if (parametersJson is not null)
        {
            notification["params"] = JsonNode.Parse(parametersJson);
        }

        return notification.ToJsonString();
    }

    internal static async Task<(int ExitCode, string RawOutput, List<JsonObject> Messages)> ExchangeAsync(
        McpServer server,
        params string[] lines)
    {
        var inputBytes = Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n");
        using var input = new MemoryStream(inputBytes);
        using var output = new MemoryStream();

        var exitCode = await server.RunAsync(input, output, TestContext.Current.CancellationToken);

        var raw = Encoding.UTF8.GetString(output.ToArray());
        var messages = new List<JsonObject>();

        foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            messages.Add(JsonNode.Parse(line)!.AsObject());
        }

        return (exitCode, raw, messages);
    }

    internal static JsonObject Single(JsonObject listResponse, int index = 0)
    {
        var result = listResponse["result"]!.AsObject();
        var tools = result["tools"]?.AsArray();
        return (tools is not null ? tools[index] : result["resources"]?.AsArray()[index])!.AsObject();
    }

    internal static string ModernListToolsParams => "{}";

    internal static JsonObject ById(IReadOnlyList<JsonObject> messages, int id)
        => messages.Single(message => (int?)message["id"] == id);
}
