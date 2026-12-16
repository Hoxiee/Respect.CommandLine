using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

internal enum McpInboundKind
{
    Request,
    Notification,
    ClientResponse,
    Error,
    Ignore,
}

/// <summary>
/// One validated JSON-RPC message with its MCP era classified, shared by stdio and HTTP.
/// </summary>
internal sealed class McpInboundMessage
{
    internal required McpInboundKind Kind { get; init; }

    internal string? Method { get; init; }

    internal JsonObject? Parameters { get; init; }

    internal JsonNode? Id { get; init; }

    internal bool Modern { get; init; }

    internal JsonObject? ErrorResponse { get; init; }

    internal JsonObject? Raw { get; init; }

    internal static McpInboundMessage FromError(JsonObject response)
        => new() { Kind = McpInboundKind.Error, ErrorResponse = response };
}

/// <summary>
/// Validates JSON-RPC envelopes and selects the MCP era without doing any transport I/O.
/// </summary>
internal static class McpMessageParser
{
    internal static McpInboundMessage Parse(string text)
    {
        try
        {
            return Classify(JsonNode.Parse(text));
        }
        catch (JsonException exception)
        {
            return McpInboundMessage.FromError(
                McpProtocolJson.Error(null, McpErrorCodes.ParseError, "Parse error: " + exception.Message));
        }
    }

    internal static McpInboundMessage Classify(JsonNode? parsed)
    {
        if (parsed is not JsonObject message)
        {
            return McpInboundMessage.FromError(
                McpProtocolJson.Error(
                    null,
                    McpErrorCodes.InvalidRequest,
                    "Invalid Request: expected a JSON object."));
        }

        var errorId = TryExtractErrorId(message);

        if (!message.TryGetPropertyValue("jsonrpc", out var versionNode)
            || !McpJson.TryGetString(versionNode, out var version)
            || !string.Equals(version, "2.0", StringComparison.Ordinal))
        {
            return McpInboundMessage.FromError(
                McpProtocolJson.Error(
                    errorId,
                    McpErrorCodes.InvalidRequest,
                    "Invalid Request: 'jsonrpc' must be '2.0'."));
        }

        if (!message.TryGetPropertyValue("method", out var methodNode))
        {
            return ClassifyClientResponse(message);
        }

        if (!McpJson.TryGetString(methodNode, out var method) || string.IsNullOrEmpty(method))
        {
            return McpInboundMessage.FromError(
                McpProtocolJson.Error(
                    errorId,
                    McpErrorCodes.InvalidRequest,
                    "Invalid Request: 'method' must be a non-empty string."));
        }

        if (!McpProtocolJson.TryGetValidId(message, out var hasId, out var id))
        {
            return McpInboundMessage.FromError(
                McpProtocolJson.Error(
                    null,
                    McpErrorCodes.InvalidRequest,
                    "Invalid Request: 'id' must be a string or a number."));
        }

        JsonObject? parameters = null;

        if (message.TryGetPropertyValue("params", out var parametersNode) && parametersNode is not null)
        {
            if (parametersNode is JsonObject objectParameters)
            {
                parameters = objectParameters;
            }
            else
            {
                if (!hasId)
                {
                    return new McpInboundMessage { Kind = McpInboundKind.Ignore };
                }

                return McpInboundMessage.FromError(
                    McpProtocolJson.Error(
                        id,
                        McpErrorCodes.InvalidParams,
                        "Invalid params: expected an object."));
            }
        }

        if (!hasId)
        {
            return new McpInboundMessage
            {
                Kind = McpInboundKind.Notification,
                Method = method,
                Parameters = parameters,
            };
        }

        var modern = !string.Equals(method, "initialize", StringComparison.Ordinal)
            && (string.Equals(method, "server/discover", StringComparison.Ordinal)
                || HasModernMeta(parameters));

        return new McpInboundMessage
        {
            Kind = McpInboundKind.Request,
            Method = method,
            Parameters = parameters,
            Id = id,
            Modern = modern,
        };
    }

    internal static bool HasModernMeta(JsonObject? parameters)
        => parameters is not null
            && parameters["_meta"] is JsonObject meta
            && meta.ContainsKey("io.modelcontextprotocol/protocolVersion");

    internal static bool DeclaresElicitation(JsonObject? parameters)
        => parameters is not null
            && parameters.TryGetPropertyValue("capabilities", out var capabilitiesNode)
            && capabilitiesNode is JsonObject capabilities
            && capabilities.TryGetPropertyValue("elicitation", out var elicitationNode)
            && elicitationNode is JsonObject;

    private static McpInboundMessage ClassifyClientResponse(JsonObject message)
    {
        if (!McpProtocolJson.TryGetValidId(message, out var hasId, out var id) || !hasId)
        {
            return McpInboundMessage.FromError(
                McpProtocolJson.Error(
                    null,
                    McpErrorCodes.InvalidRequest,
                    "Invalid Request: a response needs an 'id'."));
        }

        var hasResult = message.TryGetPropertyValue("result", out _);
        var hasError = message.TryGetPropertyValue("error", out _);

        if (!hasResult && !hasError)
        {
            return McpInboundMessage.FromError(
                McpProtocolJson.Error(
                    id,
                    McpErrorCodes.InvalidRequest,
                    "Invalid Request: expected 'method', 'result', or 'error'."));
        }

        return new McpInboundMessage
        {
            Kind = McpInboundKind.ClientResponse,
            Id = id,
            Raw = message,
        };
    }

    private static JsonNode? TryExtractErrorId(JsonObject message)
    {
        if (!message.TryGetPropertyValue("id", out var id) || id is null)
        {
            return null;
        }

        var kind = id.GetValueKind();
        return kind is JsonValueKind.String or JsonValueKind.Number ? id : null;
    }
}

internal static class McpClientNotifications
{
    internal static bool TryGetCancelledRequestId(
        string method,
        JsonObject? parameters,
        out JsonNode? requestId)
    {
        requestId = null;

        if (!string.Equals(method, "notifications/cancelled", StringComparison.Ordinal)
            || parameters is null
            || !parameters.TryGetPropertyValue("requestId", out var requestIdNode)
            || McpProtocolJson.IdKey(requestIdNode) is null)
        {
            return false;
        }

        requestId = requestIdNode;
        return true;
    }
}
