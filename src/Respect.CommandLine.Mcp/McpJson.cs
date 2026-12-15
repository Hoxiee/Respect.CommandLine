using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// Small JSON access helpers for parsed JSON-RPC input.
/// </summary>
/// <remarks>
/// Input nodes come from <see cref="JsonNode.Parse(string, JsonNodeOptions?, JsonDocumentOptions)"/>, which backs values with
/// <see cref="JsonElement"/>. Reading through a cloned element keeps number token extraction
/// exact — <c>1</c> stays <c>1</c>, not a locale-formatted string — and avoids making assumptions
/// about which <see cref="JsonValue"/> implementation the parser chose.
/// </remarks>
internal static class McpJson
{
    internal static bool TryGetElement(JsonNode? node, out JsonElement element)
    {
        element = default;

        if (node is null)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(node.ToJsonString());
            element = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool TryGetString(JsonNode? node, out string? value)
    {
        value = null;

        if (!TryGetElement(node, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString();
        return true;
    }

    internal static bool TryGetBool(JsonNode? node, out bool value)
    {
        value = false;

        if (!TryGetElement(node, out var element))
        {
            return false;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                value = true;
                return true;
            case JsonValueKind.False:
                value = false;
                return true;
            default:
                return false;
        }
    }

    internal static bool TryGetInt32(JsonNode? node, out int value)
    {
        value = 0;

        return TryGetElement(node, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out value);
    }

    internal static bool TryGetPropertyValue(JsonObject? obj, string name, out JsonNode? value)
    {
        if (obj is not null && obj.TryGetPropertyValue(name, out value))
        {
            return true;
        }

        value = null;
        return false;
    }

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
}
