using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// HTTP media-type negotiation for Streamable HTTP POST and GET requests.
/// </summary>
internal static class McpHttpAccept
{
    private const string JsonMediaType = "application/json";
    private const string EventStreamMediaType = "text/event-stream";

    internal static bool AcceptsJsonAndEventStream(string? header)
        => Accepts(header, JsonMediaType) && Accepts(header, EventStreamMediaType);

    internal static bool AcceptsEventStream(string? header)
        => Accepts(header, EventStreamMediaType);

    internal static bool IsJsonContentType(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        var semicolon = header.IndexOf(';');
        var mediaType = (semicolon >= 0 ? header[..semicolon] : header).Trim();
        return string.Equals(mediaType, JsonMediaType, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Accepts(string? header, string mediaType)
    {
        if (string.IsNullOrWhiteSpace(header))
        {
            return false;
        }

        var slash = mediaType.IndexOf('/');
        var type = mediaType[..slash];
        var subtype = mediaType[(slash + 1)..];

        foreach (var rawRange in header.Split(','))
        {
            var range = rawRange.Trim();

            if (range.Length == 0)
            {
                continue;
            }

            var parameters = range.Split(';');
            var candidate = parameters[0].Trim();
            var quality = 1.0;

            for (var index = 1; index < parameters.Length; index++)
            {
                var parameter = parameters[index].Trim();

                if (!parameter.StartsWith("q=", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!double.TryParse(
                    parameter[2..].Trim(),
                    NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture,
                    out quality))
                {
                    quality = 0;
                }
            }

            if (quality <= 0)
            {
                continue;
            }

            if (string.Equals(candidate, mediaType, StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate, type + "/*", StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate, "*/*", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(candidate, "*", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Writes and formats Server-Sent Events carrying one JSON-RPC message per event.
/// </summary>
internal static class McpSse
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    internal static byte[] Comment(string text) => Utf8.GetBytes(": " + text + "\n\n");

    internal static async ValueTask<bool> TryWriteEventAsync(
        Stream stream,
        JsonNode message,
        CancellationToken cancellationToken)
    {
        try
        {
            await McpResponseWire.WriteNodeAsync(
                stream,
                message,
                McpResponseWire.SsePrefix,
                McpResponseWire.SseSuffix,
                cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }
}
