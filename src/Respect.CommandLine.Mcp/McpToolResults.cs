using System.Text;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

internal static class McpToolResults
{
    internal static JsonObject BuildCallToolResult(
        CommandExecutionResult result,
        McpProtocolContext context)
    {
        var content = new JsonArray();
        var text = result.Text.TrimEnd('\r', '\n');

        if (!string.IsNullOrWhiteSpace(text))
        {
            content.Add((JsonNode?)McpJson.TextBlock(text));
        }

        var diagnostics = new StringBuilder();

        foreach (var diagnostic in result.Envelope.Diagnostics)
        {
            if (diagnostic is not null && diagnostic.Severity != DiagnosticSeverity.Hidden)
            {
                diagnostics.Append(ConsoleOutput.Format(diagnostic));
            }
        }

        if (diagnostics.Length > 0)
        {
            content.Add((JsonNode?)McpJson.TextBlock(diagnostics.ToString().TrimEnd('\r', '\n')));
        }

        var envelopeJson = result.Envelope.ToJson();
        content.Add((JsonNode?)McpJson.TextBlock(envelopeJson.ToJsonString()));

        var callResult = new JsonObject
        {
            ["content"] = content,
            ["isError"] = result.ExitCode != ExitCodes.Success,
        };

        if (context.SupportsStructuredContent)
        {
            callResult["structuredContent"] = envelopeJson;
        }

        return callResult;
    }
}
