using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// Translates handler progress updates into MCP <c>notifications/progress</c> frames.
/// </summary>
internal sealed class McpProgressReporter : IProgressReporter
{
    private readonly IMcpOutbound _outbound;
    private readonly JsonNode _progressToken;
    private readonly CancellationToken _cancellationToken;
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;
    private bool _completed;

    internal McpProgressReporter(
        IMcpOutbound outbound,
        JsonNode progressToken,
        CancellationToken cancellationToken)
    {
        _outbound = outbound;
        _progressToken = progressToken.DeepClone();
        _cancellationToken = cancellationToken;
    }

    public void Report(double progress, double? total = null, string? message = null)
    {
        if (!double.IsFinite(progress))
        {
            return;
        }

        if (total is { } totalValue && !double.IsFinite(totalValue))
        {
            total = null;
        }

        var parameters = new JsonObject
        {
            ["progressToken"] = _progressToken.DeepClone(),
            ["progress"] = JsonValue.Create(progress),
        };

        if (total is { } knownTotal)
        {
            parameters["total"] = JsonValue.Create(knownTotal);
        }

        if (message is not null)
        {
            parameters["message"] = JsonValue.Create(message);
        }

        var notification = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "notifications/progress",
            ["params"] = parameters,
        };

        lock (_gate)
        {
            if (_completed)
            {
                return;
            }

            var previous = _tail;
            _tail = WriteAfterAsync(previous, notification);
        }
    }

    internal async ValueTask CompleteAsync()
    {
        Task tail;

        lock (_gate)
        {
            _completed = true;
            tail = _tail;
        }

        try
        {
            await tail.ConfigureAwait(false);
        }
        catch
        {
            // A failed progress write is not a failure of the command itself.
        }
    }

    private async Task WriteAfterAsync(Task previous, JsonObject notification)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // Keep the chain alive even if an earlier notification task failed.
        }

        await _outbound.WriteAsync(notification, _cancellationToken).ConfigureAwait(false);
    }

    internal static bool TryGetProgressToken(JsonObject? parameters, out JsonNode? token)
    {
        token = null;

        if (parameters?["_meta"] is not JsonObject meta
            || !meta.TryGetPropertyValue("progressToken", out var tokenNode)
            || tokenNode is null)
        {
            return false;
        }

        var kind = tokenNode.GetValueKind();

        if (kind is not (System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Number))
        {
            return false;
        }

        token = tokenNode.DeepClone();
        return true;
    }
}
