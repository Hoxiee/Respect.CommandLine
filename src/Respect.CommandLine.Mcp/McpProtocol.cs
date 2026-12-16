using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// Protocol versions and the feature gates that differ between them.
/// </summary>
internal static class McpVersions
{
    internal const string Modern = "2026-07-28";
    internal const string LatestLegacy = "2025-11-25";

    /// <summary>Legacy revisions, newest first.</summary>
    internal static readonly ImmutableArray<string> Legacy =
        ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
}

/// <summary>
/// The negotiated era and version of one request.
/// </summary>
internal readonly record struct McpProtocolContext(bool Modern, string Version)
{
    internal bool SupportsStructuredContent => Modern || Compare(Version, "2025-06-18") >= 0;

    internal bool SupportsTitles => Modern || Compare(Version, "2025-06-18") >= 0;

    internal bool SupportsOutputSchema => Modern || Compare(Version, "2025-06-18") >= 0;

    internal bool SupportsCaching => Modern;

    internal int ResourceNotFoundErrorCode => Modern ? -32602 : -32002;

    private static int Compare(string version, string threshold)
        => string.CompareOrdinal(version, threshold);
}

/// <summary>
/// Mutable protocol state owned by one transport session: the negotiated legacy revision and
/// whether the legacy client declared elicitation support.
/// </summary>
internal sealed class McpSessionState
{
    internal string LegacyVersion { get; set; } = McpVersions.LatestLegacy;

    internal bool LegacyElicitationSupported { get; set; }
}

/// <summary>
/// The transport seam a request dispatcher uses for server-to-client messages.
/// </summary>
/// <remarks>
/// Stdio writes one newline-delimited frame per message; HTTP writes SSE events and completes
/// server-initiated requests from responses POSTed back to the session.
/// </remarks>
internal interface IMcpOutbound
{
    ValueTask<bool> WriteAsync(JsonNode message, CancellationToken cancellationToken);

    ValueTask<JsonObject?> RequestAsync(
        string method,
        JsonObject parameters,
        CancellationToken cancellationToken);
}

/// <summary>
/// Standard JSON-RPC and MCP error codes used by the server.
/// </summary>
internal static class McpErrorCodes
{
    internal const int ParseError = -32700;
    internal const int InvalidRequest = -32600;
    internal const int MethodNotFound = -32601;
    internal const int InvalidParams = -32602;
    internal const int InternalError = -32603;
    internal const int UnsupportedProtocolVersion = -32022;
}

internal sealed class McpRpcException(string message, int code, JsonNode? data = null) : Exception(message)
{
    internal int Code { get; } = code;

    internal JsonNode? RpcData { get; } = data;
}

internal enum McpLineKind
{
    Line,
    EndOfStream,
    Empty,
    TooLarge,
    InvalidEncoding,
}

internal readonly record struct McpLineReadResult(McpLineKind Kind, string? Text);

/// <summary>
/// Reads newline-delimited UTF-8 frames with a hard upper bound per frame.
/// </summary>
internal sealed class McpLineReader(Stream stream, int maxFrameBytes)
{
    private static readonly UTF8Encoding Utf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly byte[] _buffer = new byte[4096];
    private int _offset;
    private int _count;

    internal async ValueTask<McpLineReadResult> ReadLineAsync(CancellationToken cancellationToken)
    {
        using var line = new MemoryStream();
        var tooLong = false;

        while (true)
        {
            if (_offset == _count)
            {
                _count = await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
                _offset = 0;

                if (_count == 0)
                {
                    if (tooLong)
                    {
                        return new McpLineReadResult(McpLineKind.TooLarge, null);
                    }

                    if (line.Length == 0)
                    {
                        return new McpLineReadResult(McpLineKind.EndOfStream, null);
                    }

                    return Decode(line);
                }
            }

            var available = _buffer.AsSpan(_offset, _count - _offset);
            var newline = available.IndexOf((byte)'\n');

            if (newline >= 0)
            {
                if (!tooLong && line.Length + newline > maxFrameBytes)
                {
                    tooLong = true;
                }

                if (!tooLong)
                {
                    line.Write(available[..newline]);
                }

                _offset += newline + 1;

                if (tooLong)
                {
                    return new McpLineReadResult(McpLineKind.TooLarge, null);
                }

                return Decode(line);
            }

            if (!tooLong && line.Length + available.Length > maxFrameBytes)
            {
                tooLong = true;
                line.SetLength(0);
            }

            if (!tooLong)
            {
                line.Write(available);
            }

            _offset += available.Length;
        }
    }

    private static McpLineReadResult Decode(MemoryStream line)
    {
        var bytes = line.GetBuffer().AsSpan(0, checked((int)line.Length));

        if (bytes.Length > 0 && bytes[^1] == (byte)'\r')
        {
            bytes = bytes[..^1];
        }

        if (bytes.Length == 0)
        {
            return new McpLineReadResult(McpLineKind.Empty, null);
        }

        try
        {
            return new McpLineReadResult(McpLineKind.Line, Utf8.GetString(bytes));
        }
        catch (DecoderFallbackException)
        {
            return new McpLineReadResult(McpLineKind.InvalidEncoding, null);
        }
    }
}

/// <summary>
/// Serializes newline-delimited JSON-RPC frames with one writer gate per stream.
/// </summary>
internal sealed class McpFrameWriter(Stream stream) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _faulted;

    internal bool Faulted => Volatile.Read(ref _faulted) != 0;

    public void Dispose() => _gate.Dispose();

    internal async ValueTask<bool> TryWriteAsync(JsonNode message, CancellationToken cancellationToken = default)
    {
        if (Faulted)
        {
            return false;
        }

        var text = message.ToJsonString();

        // One frame is one line. JSON escapes raw CR/LF inside strings already; this check is a
        // guard against a future node type or custom encoder accidentally reintroducing one.
        if (text.AsSpan().IndexOfAny('\n', '\r') >= 0)
        {
            text = text.Replace("\r", "\\r", StringComparison.Ordinal)
                .Replace("\n", "\\n", StringComparison.Ordinal);
        }

        var bytes = Encoding.UTF8.GetBytes(text + "\n");

        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }

        try
        {
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            Interlocked.Exchange(ref _faulted, 1);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }
}

internal static class McpProtocolJson
{
    internal static JsonObject Success(JsonNode id, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id.DeepClone(),
        ["result"] = result,
    };

    internal static JsonObject Error(JsonNode? id, int code, string message, JsonNode? data = null)
    {
        var error = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        };

        if (data is not null)
        {
            error["data"] = data;
        }

        var response = new JsonObject
        {
            ["jsonrpc"] = "2.0",
        };

        if (id is not null)
        {
            response["id"] = id.DeepClone();
        }

        response["error"] = error;
        return response;
    }

    internal static string? IdKey(JsonNode? id)
    {
        if (id is null)
        {
            return null;
        }

        var kind = id.GetValueKind();

        return kind is JsonValueKind.String or JsonValueKind.Number
            ? kind + ":" + id.ToJsonString()
            : null;
    }

    internal static bool TryGetValidId(JsonObject message, out bool hasId, out JsonNode? id)
    {
        hasId = message.TryGetPropertyValue("id", out id);

        if (!hasId)
        {
            return true;
        }

        if (id is null)
        {
            return false;
        }

        var kind = id.GetValueKind();
        return kind is JsonValueKind.String or JsonValueKind.Number;
    }

    internal static void CompleteClientResponse(
        JsonObject message,
        TaskCompletionSource<JsonObject?> completion)
    {
        if (message.TryGetPropertyValue("error", out var errorNode))
        {
            completion.TrySetException(ReadClientError(errorNode));
            return;
        }

        if (!message.TryGetPropertyValue("result", out var resultNode))
        {
            return;
        }

        if (resultNode is JsonObject result)
        {
            completion.TrySetResult(result);
        }
        else if (resultNode is null)
        {
            completion.TrySetResult(new JsonObject());
        }
        else
        {
            completion.TrySetException(new McpRpcException(
                "The client returned a non-object result.",
                McpErrorCodes.InternalError));
        }
    }

    private static McpRpcException ReadClientError(JsonNode? errorNode)
    {
        if (errorNode is JsonObject error)
        {
            var code = McpJson.TryGetInt32(error["code"], out var parsedCode)
                ? parsedCode
                : McpErrorCodes.InternalError;
            var message = McpJson.TryGetString(error["message"], out var parsedMessage)
                && !string.IsNullOrEmpty(parsedMessage)
                ? parsedMessage!
                : "The client returned an error.";
            return new McpRpcException(message, code, error["data"]?.DeepClone());
        }

        return new McpRpcException("The client returned an invalid error object.", McpErrorCodes.InternalError);
    }
}
