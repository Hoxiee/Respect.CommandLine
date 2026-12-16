using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// A JSON-RPC response ready for transport: either an owned node tree or a cached UTF-8 result
/// fragment that is emitted without rebuilding the result document.
/// </summary>
internal readonly struct McpResponseMessage
{
    private readonly JsonObject? _response;
    private readonly JsonNode? _id;
    private readonly McpSerializedJson? _cachedResult;

    internal McpResponseMessage(JsonObject response)
    {
        _response = response;
        _id = null;
        _cachedResult = null;
    }

    internal McpResponseMessage(JsonNode id, McpSerializedJson cachedResult)
    {
        _response = null;
        _id = id;
        _cachedResult = cachedResult;
    }

    internal bool IsCached => _cachedResult is not null;

    internal JsonObject Response => _response ?? throw new InvalidOperationException("Cached response has no node tree.");

    internal bool IsError => _response is not null && _response.ContainsKey("error");

    internal McpSerializedJson CachedResult => _cachedResult!;

    internal JsonNode Id => _id!;
}

/// <summary>
/// The handler result before it is wrapped with the JSON-RPC envelope: either a node or cached
/// UTF-8 result JSON.
/// </summary>
internal readonly struct McpDispatchResult
{
    private readonly JsonObject? _node;
    private readonly McpSerializedJson? _cachedJson;

    internal McpDispatchResult(JsonObject node)
    {
        _node = node;
        _cachedJson = null;
    }

    internal McpDispatchResult(McpSerializedJson cachedJson)
    {
        _node = null;
        _cachedJson = cachedJson;
    }

    internal JsonObject? Node => _node;

    internal McpSerializedJson? CachedJson => _cachedJson;

    public static implicit operator McpDispatchResult(JsonObject node) => new(node);

    public static implicit operator McpDispatchResult(McpSerializedJson cachedJson) => new(cachedJson);
}

/// <summary>
/// Writes JSON-RPC responses and messages to a stream with optional transport framing (newline
/// or Server-Sent Events). Cached result bytes are written in place instead of being serialized
/// or copied through an intermediate string.
/// </summary>
internal static class McpResponseWire
{
    internal static readonly byte[] Newline = "\n"u8.ToArray();
    internal static readonly byte[] SsePrefix = "event: message\ndata: "u8.ToArray();
    internal static readonly byte[] SseSuffix = "\n\n"u8.ToArray();

    private static readonly byte[] ResponsePrefix = "{\"jsonrpc\":\"2.0\",\"id\":"u8.ToArray();
    private static readonly byte[] ResultSeparator = ",\"result\":"u8.ToArray();
    private static readonly byte[] CloseBrace = "}"u8.ToArray();
    private static readonly byte[] ArrayOpen = "["u8.ToArray();
    private static readonly byte[] ArrayClose = "]"u8.ToArray();
    private static readonly byte[] Comma = ","u8.ToArray();

    internal static async ValueTask WriteNodeAsync(
        Stream stream,
        JsonNode node,
        ReadOnlyMemory<byte> prefix,
        ReadOnlyMemory<byte> suffix,
        CancellationToken cancellationToken)
    {
        using var buffer = new McpPooledBufferWriter(1024);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            node.WriteTo(writer);
            writer.Flush();
        }

        if (!prefix.IsEmpty)
        {
            await stream.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
        }

        await stream.WriteAsync(buffer.WrittenMemory, cancellationToken).ConfigureAwait(false);

        if (!suffix.IsEmpty)
        {
            await stream.WriteAsync(suffix, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async ValueTask WriteAsync(
        Stream stream,
        McpResponseMessage response,
        ReadOnlyMemory<byte> prefix,
        ReadOnlyMemory<byte> suffix,
        CancellationToken cancellationToken)
    {
        if (!response.IsCached)
        {
            await WriteNodeAsync(stream, response.Response, prefix, suffix, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        using var prefixBuffer = new McpPooledBufferWriter(64);
        WriteCachedPrefix(prefixBuffer, response.Id);

        if (!prefix.IsEmpty)
        {
            await stream.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
        }

        await stream.WriteAsync(prefixBuffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(response.CachedResult.Memory, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(CloseBrace, cancellationToken).ConfigureAwait(false);

        if (!suffix.IsEmpty)
        {
            await stream.WriteAsync(suffix, cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async ValueTask WriteBatchAsync(
        Stream stream,
        IReadOnlyList<McpResponseMessage> responses,
        ReadOnlyMemory<byte> prefix,
        ReadOnlyMemory<byte> suffix,
        CancellationToken cancellationToken)
    {
        if (!prefix.IsEmpty)
        {
            await stream.WriteAsync(prefix, cancellationToken).ConfigureAwait(false);
        }

        await stream.WriteAsync(ArrayOpen, cancellationToken).ConfigureAwait(false);

        for (var index = 0; index < responses.Count; index++)
        {
            if (index > 0)
            {
                await stream.WriteAsync(Comma, cancellationToken).ConfigureAwait(false);
            }

            await WriteAsync(stream, responses[index], default, default, cancellationToken)
                .ConfigureAwait(false);
        }

        await stream.WriteAsync(ArrayClose, cancellationToken).ConfigureAwait(false);

        if (!suffix.IsEmpty)
        {
            await stream.WriteAsync(suffix, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void WriteCachedPrefix(IBufferWriter<byte> buffer, JsonNode id)
    {
        Append(buffer, ResponsePrefix);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            id.WriteTo(writer);
            writer.Flush();
        }

        Append(buffer, ResultSeparator);
    }

    private static void Append(IBufferWriter<byte> buffer, ReadOnlySpan<byte> bytes)
    {
        bytes.CopyTo(buffer.GetSpan(bytes.Length));
        buffer.Advance(bytes.Length);
    }
}
