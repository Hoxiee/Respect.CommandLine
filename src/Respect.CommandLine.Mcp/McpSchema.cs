using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// The JSON Schema of the structured result every tool returns.
/// </summary>
/// <remarks>
/// Every tool advertises the same object schema: the Respect output envelope. That makes tool
/// output predictable for clients and models while keeping the command's own payload free-form
/// under <c>data</c>, exactly as it is in <c>--json</c> output. The schema deliberately matches
/// what <see cref="OutputEnvelope.ToJson"/> actually writes: every top-level key is present, while
/// optional nested members are omitted when they do not apply.
/// </remarks>
internal static class McpSchema
{
    private static readonly JsonObject OutputSchema = BuildOutputSchema();
    internal static readonly byte[] DefaultOutputSchemaJson = McpJson.SerializeUtf8(OutputSchema);

    internal static JsonObject CreateOutputSchema(JsonObject? payloadSchema = null)
    {
        var schema = (JsonObject)OutputSchema.DeepClone();

        if (payloadSchema is not null
            && schema["properties"] is JsonObject properties)
        {
            // Success envelopes carry the command payload; failure envelopes may carry null or
            // partial diagnostic data. A nullable-only union still rejects non-null partial error
            // data, so constrain data to the payload schema only when status is Success. Strict
            // MCP clients validate structuredContent on every result, including isError results.
            properties["data"] = new JsonObject();
            schema["if"] = new JsonObject
            {
                ["properties"] = new JsonObject
                {
                    ["status"] = new JsonObject { ["const"] = "Success" },
                },
                ["required"] = McpJson.StringArray(["status"]),
            };
            schema["then"] = new JsonObject
            {
                ["properties"] = new JsonObject
                {
                    ["data"] = payloadSchema.DeepClone(),
                },
            };
        }

        return schema;
    }

    internal static byte[] CreateOutputSchemaJson(JsonObject payloadSchema)
        => McpJson.SerializeUtf8(CreateOutputSchema(payloadSchema));

    internal static JsonObject? TryParsePayloadSchema(string? schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(schemaJson) is JsonObject schema ? schema : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonObject BuildOutputSchema()
    {
        var nextCommand = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["command"] = new JsonObject { ["type"] = "string" },
                ["commandId"] = new JsonObject { ["type"] = "string" },
                ["arguments"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
                ["title"] = new JsonObject { ["type"] = "string" },
                ["reason"] = new JsonObject { ["type"] = "string" },
            },
            ["required"] = McpJson.StringArray(["command"]),
        };

        var diagnostic = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["code"] = new JsonObject { ["type"] = "string" },
                ["severity"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = McpJson.StringArray(["Hidden", "Info", "Warning", "Error"]),
                },
                ["message"] = new JsonObject { ["type"] = "string" },
                ["target"] = new JsonObject { ["type"] = "string" },
                ["tokenIndex"] = new JsonObject { ["type"] = "integer" },
                ["suggestions"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                },
                ["remedy"] = new JsonObject { ["type"] = "string" },
                ["nextCommand"] = (JsonNode?)nextCommand.DeepClone(),
                ["details"] = new JsonObject(),
            },
            ["required"] = McpJson.StringArray(["code", "severity", "message"]),
        };

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["contractVersion"] = new JsonObject { ["type"] = "integer" },
                ["command"] = new JsonObject { ["type"] = McpJson.StringArray(["string", "null"]) },
                ["commandId"] = new JsonObject { ["type"] = McpJson.StringArray(["string", "null"]) },
                ["status"] = new JsonObject
                {
                    ["type"] = "string",
                    ["enum"] = McpJson.StringArray(["Success", "Failure", "UsageError", "Cancelled"]),
                },
                ["exitCode"] = new JsonObject { ["type"] = "integer" },
                ["data"] = new JsonObject(),
                ["nextCommands"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = nextCommand,
                },
                ["diagnostics"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = diagnostic,
                },
            },
            ["required"] = McpJson.StringArray(
                [
                    "contractVersion",
                    "command",
                    "commandId",
                    "status",
                    "exitCode",
                    "data",
                    "nextCommands",
                    "diagnostics",
                ]),
        };
    }
}
