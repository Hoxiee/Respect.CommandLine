using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// Small JSON access helpers for parsed JSON-RPC input.
/// </summary>
/// <remarks>
/// The value-reading helpers live in the core structured-invocation path so both entry points read
/// nodes identically; the remaining helpers are MCP wire concerns.
/// </remarks>
internal static class McpJson
{
    internal static bool TryGetElement(JsonNode? node, out JsonElement element)
        => StructuredJson.TryGetElement(node, out element);

    internal static bool TryGetString(JsonNode? node, out string? value)
        => StructuredJson.TryGetString(node, out value);

    internal static bool TryGetBool(JsonNode? node, out bool value)
        => StructuredJson.TryGetBool(node, out value);

    internal static bool TryGetInt32(JsonNode? node, out int value)
        => StructuredJson.TryGetInt32(node, out value);

    internal static JsonArray StringArray(IEnumerable<string> values)
    {
        var array = new JsonArray();

        foreach (var value in values)
        {
            array.Add((JsonNode?)JsonValue.Create(value));
        }

        return array;
    }

    internal static JsonObject TextBlock(string text) => new()
    {
        ["type"] = "text",
        ["text"] = text,
    };

    internal static byte[] SerializeUtf8(JsonNode node)
    {
        using var buffer = new McpPooledBufferWriter(1024);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            node.WriteTo(writer);
            writer.Flush();
        }

        return buffer.ToArray();
    }
}
