using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// Sends server-to-client JSON-RPC messages as Server-Sent Events on one POST response stream.
/// </summary>
internal sealed class McpHttpSseOutbound : IMcpOutbound, IDisposable
{
    private readonly Stream _stream;
    private readonly McpHttpSession? _session;
    private readonly Func<string> _nextServerRequestId;
    private readonly Action _abort;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _faulted;

    internal McpHttpSseOutbound(
        Stream stream,
        McpHttpSession? session,
        Func<string> nextServerRequestId,
        Action abort)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(nextServerRequestId);
        ArgumentNullException.ThrowIfNull(abort);
        _stream = stream;
        _session = session;
        _nextServerRequestId = nextServerRequestId;
        _abort = abort;
    }

    internal bool Faulted => Volatile.Read(ref _faulted) != 0;

    public void Dispose() => _gate.Dispose();

    public ValueTask<bool> WriteAsync(JsonNode message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        return WriteFramedAsync(message, default, null, cancellationToken);
    }

    internal ValueTask<bool> WriteResponseAsync(
        McpResponseMessage response,
        CancellationToken cancellationToken)
        => WriteFramedAsync(null, response, null, cancellationToken);

    internal ValueTask<bool> WriteResponsesAsync(
        IReadOnlyList<McpResponseMessage> responses,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(responses);
        return WriteFramedAsync(null, default, responses, cancellationToken);
    }

    private async ValueTask<bool> WriteFramedAsync(
        JsonNode? message,
        McpResponseMessage response,
        IReadOnlyList<McpResponseMessage>? responses,
        CancellationToken cancellationToken)
    {
        if (Faulted)
        {
            return false;
        }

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
            if (Faulted)
            {
                return false;
            }

            if (responses is not null)
            {
                await McpResponseWire.WriteBatchAsync(
                    _stream,
                    responses,
                    McpResponseWire.SsePrefix,
                    McpResponseWire.SseSuffix,
                    cancellationToken).ConfigureAwait(false);
            }
            else if (message is not null)
            {
                await McpResponseWire.WriteNodeAsync(
                    _stream,
                    message,
                    McpResponseWire.SsePrefix,
                    McpResponseWire.SseSuffix,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await McpResponseWire.WriteAsync(
                    _stream,
                    response,
                    McpResponseWire.SsePrefix,
                    McpResponseWire.SseSuffix,
                    cancellationToken).ConfigureAwait(false);
            }

            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            Interlocked.Exchange(ref _faulted, 1);
            _abort();
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<JsonObject?> RequestAsync(
        string method,
        JsonObject parameters,
        CancellationToken cancellationToken)
    {
        if (_session is null)
        {
            throw new InvalidOperationException(
                "The MCP transport cannot send server-to-client requests without a legacy session.");
        }

        var requestId = JsonValue.Create(_nextServerRequestId())!;
        var key = McpProtocolJson.IdKey(requestId)!;
        var completion = new TaskCompletionSource<JsonObject?>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        _session.RegisterClientRequest(key, completion);

        using var registration = cancellationToken.Register(() =>
        {
            _session.RemoveClientRequest(key, completion);
            completion.TrySetCanceled(cancellationToken);
        });

        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = requestId.DeepClone(),
            ["method"] = method,
            ["params"] = parameters.DeepClone(),
        };

        var written = await WriteAsync(request, cancellationToken).ConfigureAwait(false);

        try
        {
            if (!written)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The MCP client connection is not writable.");
            }

            return await completion.Task.ConfigureAwait(false);
        }
        finally
        {
            _session.RemoveClientRequest(key, completion);
        }
    }
}
