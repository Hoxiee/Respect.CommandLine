using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Respect.CommandLine;

/// <summary>
/// The line-delimited JSON protocol shared by the host invoker and the worker.
/// </summary>
/// <remarks>
/// One UTF-8 JSON object per line, with a newline terminator. Newlines inside strings are escaped
/// by JSON, so a frame boundary is always a real newline. The first member every frame carries is
/// <c>protocol</c>, so both sides can reject a mismatched peer before reading further.
/// </remarks>
internal static class ProcessProtocol
{
    internal const int Version = 1;

    /// <summary>One frame, including its terminating newline, may not exceed this many bytes.</summary>
    internal const int MaxFrameBytes = 1024 * 1024;

    internal static string Serialize(ProcessMessage message)
        => Encoding.UTF8.GetString(JsonSerializer.SerializeToUtf8Bytes(
            message, ProcessProtocolJsonContext.Default.ProcessMessage));

    internal static ProcessMessage Deserialize(string line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, ProcessProtocolJsonContext.Default.ProcessMessage)
                ?? throw new ProcessProtocolException("Expected a JSON object but found null.");
        }
        catch (JsonException exception)
        {
            throw new ProcessProtocolException($"Invalid JSON frame: {exception.Message}", exception);
        }
    }
}

/// <summary>
/// A protocol violation, a malformed frame, or an error reported by the peer.
/// </summary>
internal sealed class ProcessProtocolException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// One line of the process protocol.
/// </summary>
/// <remarks>
/// The fields are flat so a non-.NET worker can produce and consume the protocol without a
/// serializer shaped like these classes: an absent member is simply unused by that message type.
/// </remarks>
internal sealed class ProcessMessage
{
    public int Protocol { get; init; } = ProcessProtocol.Version;

    public string Type { get; init; } = string.Empty;

    public string? Id { get; init; }

    public string? CommandId { get; init; }

    public string[]? CommandPath { get; init; }

    public string[]? RawArguments { get; init; }

    public ProcessBoundValues? Values { get; init; }

    public ProcessOutputSettings? Output { get; init; }

    public CommandDescriptor[]? Commands { get; init; }

    public string? Text { get; init; }

    public Diagnostic? Diagnostic { get; init; }

    public JsonNode? Data { get; init; }

    public int? ExitCode { get; init; }

    public Diagnostic[]? Diagnostics { get; init; }

    public string? Message { get; init; }

    public string? Method { get; init; }

    public JsonNode? Payload { get; init; }
}

internal sealed class ProcessOutputSettings
{
    public bool IsMachineReadable { get; init; }

    public bool SupportsColor { get; init; }

    public int Width { get; init; } = 80;
}

internal sealed class ProcessBoundValues
{
    public ProcessBoundValue[] Entries { get; init; } = [];

    public string[] UnparsedTokens { get; init; } = [];
}

internal sealed class ProcessBoundValue
{
    public string Name { get; init; } = string.Empty;

    public ValueSource Source { get; init; }

    public int Occurrences { get; init; }

    public ProcessScalar[] Values { get; init; } = [];
}

internal sealed class ProcessScalar
{
    public string Kind { get; init; } = "null";

    public string? Text { get; init; }
}

/// <summary>
/// Reads newline-terminated UTF-8 frames from a stream with a hard frame-size bound.
/// </summary>
internal sealed class ProcessLineReader(Stream stream)
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly byte[] _buffer = new byte[4096];
    private int _offset;
    private int _count;

    internal async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        using var line = new MemoryStream();

        while (true)
        {
            if (_offset == _count)
            {
                _count = await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
                _offset = 0;

                if (_count == 0)
                {
                    return line.Length == 0 ? null : Decode(line);
                }
            }

            var available = _buffer.AsSpan(_offset, _count - _offset);
            var newline = available.IndexOf((byte)'\n');

            if (newline >= 0)
            {
                if (line.Length + newline > ProcessProtocol.MaxFrameBytes)
                {
                    throw new ProcessProtocolException(
                        $"Protocol frame exceeds the {ProcessProtocol.MaxFrameBytes}-byte limit.");
                }

                line.Write(available[..newline]);
                _offset += newline + 1;
                return Decode(line);
            }

            if (line.Length + available.Length > ProcessProtocol.MaxFrameBytes)
            {
                throw new ProcessProtocolException(
                    $"Protocol frame exceeds the {ProcessProtocol.MaxFrameBytes}-byte limit.");
            }

            line.Write(available);
            _offset = _count;
        }
    }

    private static string Decode(MemoryStream line)
    {
        var bytes = line.GetBuffer().AsSpan(0, checked((int)line.Length));

        if (bytes.Length > 0 && bytes[^1] == (byte)'\r')
        {
            bytes = bytes[..^1];
        }

        try
        {
            return Utf8.GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new ProcessProtocolException("Protocol frame is not valid UTF-8.", exception);
        }
    }
}

/// <summary>
/// Writes one protocol frame at a time and flushes it, so a host reading events sees them as they
/// happen rather than at process exit.
/// </summary>
internal sealed class ProcessFrameWriter(Stream stream)
{
    private readonly object _gate = new();

    internal void Write(ProcessMessage message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            message, ProcessProtocolJsonContext.Default.ProcessMessage);

        lock (_gate)
        {
            stream.Write(bytes);
            stream.WriteByte((byte)'\n');
            stream.Flush();
        }
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ProcessMessage))]
internal sealed partial class ProcessProtocolJsonContext : JsonSerializerContext;
