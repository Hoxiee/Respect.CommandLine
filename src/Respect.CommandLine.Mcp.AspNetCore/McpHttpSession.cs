using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// One legacy Streamable HTTP session: negotiated protocol state, cancellation of in-flight
/// requests, and pending server-to-client requests resolved by POSTed client responses.
/// </summary>
internal sealed class McpHttpSession : IDisposable
{
    private readonly Dictionary<string, McpHttpRequestHandle> _activeRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject?>> _pendingClientRequests = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly CancellationTokenSource _termination = new();
    private long _lastActivityTicks = DateTime.UtcNow.Ticks;
    private int _activeStreams;
    private int _terminated;

    internal McpHttpSession(string id)
    {
        Id = id;
    }

    internal string Id { get; }

    internal McpSessionState State { get; } = new();

    internal CancellationToken TerminationToken => _termination.Token;

    internal void Touch() => Volatile.Write(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

    internal void AddActiveStream() => Interlocked.Increment(ref _activeStreams);

    internal void RemoveActiveStream() => Interlocked.Decrement(ref _activeStreams);

    internal bool IsExpired(DateTime utcNow, TimeSpan idleTimeout)
    {
        if (Volatile.Read(ref _activeStreams) > 0)
        {
            return false;
        }

        lock (_gate)
        {
            if (_activeRequests.Count > 0)
            {
                return false;
            }
        }

        return utcNow.Ticks - Volatile.Read(ref _lastActivityTicks) >= idleTimeout.Ticks;
    }

    internal McpHttpRequestHandle BeginRequest(JsonNode id, CancellationToken connectionToken)
    {
        Touch();
        var key = McpProtocolJson.IdKey(id);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(connectionToken, _termination.Token);
        var handle = new McpHttpRequestHandle(linked);

        if (key is null)
        {
            return handle;
        }

        McpHttpRequestHandle? replaced = null;

        lock (_gate)
        {
            _activeRequests.TryGetValue(key, out replaced);
            _activeRequests[key] = handle;
        }

        replaced?.Cancel();
        return handle;
    }

    internal void EndRequest(JsonNode? id, McpHttpRequestHandle requestHandle)
    {
        var key = McpProtocolJson.IdKey(id);

        if (key is not null)
        {
            lock (_gate)
            {
                if (_activeRequests.TryGetValue(key, out var current)
                    && ReferenceEquals(current, requestHandle))
                {
                    _activeRequests.Remove(key);
                }
            }
        }

        requestHandle.Dispose();
        Touch();
    }

    internal bool CancelRequest(JsonNode? requestId)
    {
        var key = McpProtocolJson.IdKey(requestId);

        if (key is null)
        {
            return false;
        }

        McpHttpRequestHandle? handle;

        lock (_gate)
        {
            if (!_activeRequests.TryGetValue(key, out handle))
            {
                return false;
            }
        }

        handle.Cancel();
        return true;
    }

    internal void RegisterClientRequest(string key, TaskCompletionSource<JsonObject?> completion)
        => _pendingClientRequests[key] = completion;

    internal void RemoveClientRequest(string key, TaskCompletionSource<JsonObject?> completion)
    {
        if (_pendingClientRequests.TryGetValue(key, out var current)
            && ReferenceEquals(current, completion))
        {
            _pendingClientRequests.TryRemove(key, out _);
        }
    }

    internal void CompleteClientRequest(JsonObject message)
    {
        if (!McpProtocolJson.TryGetValidId(message, out var hasId, out var id) || !hasId)
        {
            return;
        }

        var key = McpProtocolJson.IdKey(id);

        if (key is null || !_pendingClientRequests.TryRemove(key, out var pending))
        {
            return;
        }

        McpProtocolJson.CompleteClientResponse(message, pending);
    }

    internal void Terminate()
    {
        if (Interlocked.Exchange(ref _terminated, 1) != 0)
        {
            return;
        }

        CancelQuietly(_termination);

        McpHttpRequestHandle[] active;

        lock (_gate)
        {
            active = _activeRequests.Values.ToArray();
        }

        foreach (var handle in active)
        {
            handle.Cancel();
        }

        foreach (var pair in _pendingClientRequests)
        {
            if (_pendingClientRequests.TryRemove(pair.Key, out var completion))
            {
                completion.TrySetCanceled();
            }
        }
    }

    public void Dispose()
    {
        Terminate();
        _termination.Dispose();
    }

    internal string NextServerRequestId()
    {
        return "respect-http-" + Interlocked.Increment(ref _serverRequestCounter)
            .ToString(CultureInfo.InvariantCulture);
    }

    private static void CancelQuietly(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private long _serverRequestCounter;
}

/// <summary>
/// One in-flight HTTP JSON-RPC request: cancellation from <c>notifications/cancelled</c> races
/// with response commitment so a cancelled request emits no response.
/// </summary>
internal sealed class McpHttpRequestHandle : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _tokenSource;
    private bool _cancelled;
    private bool _committed;

    internal McpHttpRequestHandle(CancellationTokenSource tokenSource)
    {
        _tokenSource = tokenSource;
    }

    internal CancellationToken Token => _tokenSource.Token;

    internal void Cancel()
    {
        lock (_gate)
        {
            if (_cancelled || _committed)
            {
                return;
            }

            _cancelled = true;
        }

        try
        {
            _tokenSource.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal bool TryCommitResponse()
    {
        lock (_gate)
        {
            if (_cancelled)
            {
                return false;
            }

            _committed = true;
            return true;
        }
    }

    public void Dispose() => _tokenSource.Dispose();
}
