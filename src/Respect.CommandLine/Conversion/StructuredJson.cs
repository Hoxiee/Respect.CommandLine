using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// JSON access helpers shared by structured invocation and the MCP projection.
/// </summary>
/// <remarks>
/// Input nodes come from <see cref="JsonNode.Parse(string, JsonNodeOptions?, JsonDocumentOptions)"/> or from
/// <see cref="JsonElement"/> values. Reading an existing element keeps number token extraction exact —
/// <c>1</c> stays <c>1</c>, not a locale-formatted string — and avoids re-serializing parsed input
/// on every lookup. Other value implementations and containers fall back to a parsed clone.
/// </remarks>
internal static class StructuredJson
{
    internal static bool TryGetElement(JsonNode? node, out JsonElement element)
    {
        element = default;

        if (node is null)
        {
            return false;
        }

        if (node is JsonValue value && value.TryGetValue<JsonElement>(out var existing))
        {
            element = existing;
            return true;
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

}
