using System.Globalization;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// One stdio connection: newline framing plus delegation of JSON-RPC handling to the shared
/// transport-neutral dispatcher.
/// </summary>
internal sealed class McpSession : IMcpOutbound
{
    private readonly IMcpHost _host;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly McpOptions _options;
    private readonly McpSessionState _state = new();
    private readonly McpRequestDispatcher _dispatcher;
    private readonly Dictionary<string, PendingRequest> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<JsonObject?>> _pendingClientRequests = new(StringComparer.Ordinal);
    private readonly object _pendingGate = new();
    private readonly object _clientRequestsGate = new();
    private readonly object _notificationGate = new();
    private readonly List<Task> _tasks = [];
    private readonly List<Task> _notificationTasks = [];
    private McpFrameWriter? _writer;
    private CancellationTokenSource? _sessionCancellation;
    private bool _closing;
    private long _serverRequestCounter;

    internal McpSession(McpServer server, Stream input, Stream output)
    {
        _host = server.Host;
        _input = input;
        _output = output;
        _options = server.Options;
        _dispatcher = new McpRequestDispatcher(server);
    }

    internal async ValueTask<int> RunAsync(CancellationToken cancellationToken)
    {
        var reader = new McpLineReader(_input, _options.MaxFrameBytes);
        using var writer = new McpFrameWriter(_output);
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var exitCode = ExitCodes.Success;
        var gracefulEndOfInput = false;
        _writer = writer;
        _sessionCancellation = loopCts;
        _closing = false;
        _host.CatalogChanged += OnCatalogChanged;

        try
        {
            while (!loopCts.IsCancellationRequested)
            {
                McpLineReadResult line;

                try
                {
                    line = await reader.ReadLineAsync(loopCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (IOException)
                {
                    exitCode = ExitCodes.Failure;
                    break;
                }

                switch (line.Kind)
                {
                    case McpLineKind.EndOfStream:
                        // Closing input is the client's graceful shutdown signal. In-flight
                        // requests that were already received are allowed to finish and write
                        // their responses; a caller that truly wants them cancelled cancels the
                        // token passed to RunAsync or sends notifications/cancelled.
                        gracefulEndOfInput = true;
                        goto Done;

                    case McpLineKind.Empty:
                        continue;

                    case McpLineKind.TooLarge:
                        await writer.TryWriteAsync(
                            McpProtocolJson.Error(
                                null,
                                McpErrorCodes.ParseError,
                                $"Message exceeds the {_options.MaxFrameBytes}-byte frame limit."),
                            loopCts.Token).ConfigureAwait(false);
                        break;

                    case McpLineKind.InvalidEncoding:
                        await writer.TryWriteAsync(
                            McpProtocolJson.Error(null, McpErrorCodes.ParseError, "Parse error: input is not valid UTF-8."),
                            loopCts.Token).ConfigureAwait(false);
                        break;

                    case McpLineKind.Line:
                        await ProcessLineAsync(line.Text!, writer, loopCts).ConfigureAwait(false);
                        break;
                }

                if (writer.Faulted)
                {
                    exitCode = ExitCodes.Failure;
                    break;
                }
            }
        }
        finally
        {
            _host.CatalogChanged -= OnCatalogChanged;

            lock (_notificationGate)
            {
                _closing = true;
            }

            if (!gracefulEndOfInput)
            {
                loopCts.Cancel();
            }

            PendingRequest[] snapshot;

            lock (_pendingGate)
            {
                snapshot = _pending.Values.ToArray();

                if (!gracefulEndOfInput)
                {
                    _pending.Clear();

                    foreach (var entry in snapshot)
                    {
                        entry.Cancelled = true;
                    }
                }
            }

            if (!gracefulEndOfInput)
            {
                foreach (var entry in snapshot)
                {
                    CancelQuietly(entry.TokenSource);
                }
            }

            // Input has ended or the session is stopping, so no client response can arrive for a
            // server-initiated request (legacy elicitation). Cancel those waiters before awaiting
            // the in-flight tool tasks.
            CancelPendingClientRequests();

            try
            {
                await Task.WhenAll(_tasks).ConfigureAwait(false);
            }
            catch
            {
                // Every task handles its own failures; this is only awaiting their completion so
                // no handler writes after the loop has returned.
            }

            Task[] notifications;

            lock (_notificationGate)
            {
                notifications = _notificationTasks.ToArray();
                _notificationTasks.Clear();
            }

            try
            {
                await Task.WhenAll(notifications).ConfigureAwait(false);
            }
            catch
            {
                // Notification writes are best effort; the protocol stream may already be closed.
            }

            _writer = null;
            _sessionCancellation = null;
        }

    Done:
        if (cancellationToken.IsCancellationRequested)
        {
            return ExitCodes.Cancelled;
        }

        return writer.Faulted ? ExitCodes.Failure : exitCode;
    }

    private async ValueTask ProcessLineAsync(
        string line,
        McpFrameWriter writer,
        CancellationTokenSource loopCts)
    {
        var message = McpMessageParser.Parse(line);

        switch (message.Kind)
        {
            case McpInboundKind.Error:
                if (message.ErrorResponse is { } error)
                {
                    await writer.TryWriteAsync(error, loopCts.Token).ConfigureAwait(false);
                }

                break;

            case McpInboundKind.Ignore:
                break;

            case McpInboundKind.ClientResponse:
                ProcessClientResponse(message.Raw!);
                break;

            case McpInboundKind.Notification:
                HandleNotification(message.Method!, message.Parameters);
                break;

            case McpInboundKind.Request:
                if (string.Equals(message.Method, "tools/call", StringComparison.Ordinal))
                {
                    StartToolCall(message, writer, loopCts);
                }
                else
                {
                    await HandleInlineRequestAsync(message, writer, loopCts.Token).ConfigureAwait(false);
                }

                break;
        }
    }

    private void ProcessClientResponse(JsonObject message)
    {
        if (!McpProtocolJson.TryGetValidId(message, out var hasId, out var id) || !hasId)
        {
            return;
        }

        var key = McpProtocolJson.IdKey(id);
        TaskCompletionSource<JsonObject?>? pending = null;

        if (key is not null)
        {
            lock (_clientRequestsGate)
            {
                if (_pendingClientRequests.Remove(key, out var found))
                {
                    pending = found;
                }
            }
        }

        if (pending is null)
        {
            return;
        }

        McpProtocolJson.CompleteClientResponse(message, pending);
    }

    private async ValueTask HandleInlineRequestAsync(
        McpInboundMessage message,
        McpFrameWriter writer,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _dispatcher.HandleRequestMessageAsync(
                message,
                _state,
                this,
                cancellationToken).ConfigureAwait(false);
            await writer.TryWriteAsync(response, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void StartToolCall(
        McpInboundMessage message,
        McpFrameWriter writer,
        CancellationTokenSource loopCts)
    {
        var id = message.Id!;
        var key = McpProtocolJson.IdKey(id)!;
        var tokenSource = CancellationTokenSource.CreateLinkedTokenSource(loopCts.Token);
        var entry = new PendingRequest(tokenSource);
        PendingRequest? replaced;

        lock (_pendingGate)
        {
            _pending.TryGetValue(key, out replaced);

            if (replaced is not null)
            {
                replaced.Cancelled = true;
            }

            _pending[key] = entry;
        }

        if (replaced is not null)
        {
            CancelQuietly(replaced.TokenSource);
        }

        var task = Task.Run(async () =>
        {
            try
            {
                var response = await _dispatcher.HandleRequestMessageAsync(
                    message,
                    _state,
                    this,
                    tokenSource.Token).ConfigureAwait(false);
                bool skip;

                lock (_pendingGate)
                {
                    skip = entry.Cancelled || loopCts.IsCancellationRequested;
                    RemoveIfCurrent(key, entry);
                }

                if (!skip)
                {
                    await writer.TryWriteAsync(
                        response,
                        loopCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                lock (_pendingGate)
                {
                    entry.Cancelled = true;
                    RemoveIfCurrent(key, entry);
                }
            }
            finally
            {
                tokenSource.Dispose();
            }
        });

        _tasks.RemoveAll(static task => task.IsCompleted);
        _tasks.Add(task);
    }

    private void OnCatalogChanged(object? sender, CatalogChangedEventArgs e)
    {
        _ = sender;
        _ = e;

        var writer = _writer;
        var tokenSource = _sessionCancellation;

        if (writer is null || tokenSource is null || tokenSource.IsCancellationRequested)
        {
            return;
        }

        var notification = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "notifications/tools/list_changed",
        };

        var token = tokenSource.Token;

        lock (_notificationGate)
        {
            if (_closing)
            {
                return;
            }

            _notificationTasks.RemoveAll(static item => item.IsCompleted);
            _notificationTasks.Add(Task.Run(async () => await writer.TryWriteAsync(notification, token).ConfigureAwait(false)));
        }
    }

    private async ValueTask<JsonObject?> RequestClientAsync(
        string method,
        JsonObject parameters,
        CancellationToken cancellationToken)
    {
        var writer = _writer ?? throw new InvalidOperationException("The MCP session is not running.");

        if (writer.Faulted)
        {
            throw new InvalidOperationException("The MCP client connection is not writable.");
        }

        var idText = "respect-" + Interlocked.Increment(ref _serverRequestCounter).ToString(CultureInfo.InvariantCulture);
        var requestId = JsonValue.Create(idText)!;
        var key = McpProtocolJson.IdKey(requestId)!;
        var completion = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_clientRequestsGate)
        {
            _pendingClientRequests[key] = completion;
        }

        using var registration = cancellationToken.Register(() =>
        {
            lock (_clientRequestsGate)
            {
                _pendingClientRequests.Remove(key);
            }

            completion.TrySetCanceled(cancellationToken);
        });

        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = requestId.DeepClone(),
            ["method"] = method,
            ["params"] = parameters.DeepClone(),
        };

        var written = await writer.TryWriteAsync(request, cancellationToken).ConfigureAwait(false);

        if (!written)
        {
            lock (_clientRequestsGate)
            {
                _pendingClientRequests.Remove(key);
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The MCP client connection is not writable.");
        }

        return await completion.Task.ConfigureAwait(false);
    }

    private void CancelPendingClientRequests()
    {
        TaskCompletionSource<JsonObject?>[] pending;

        lock (_clientRequestsGate)
        {
            pending = _pendingClientRequests.Values.ToArray();
            _pendingClientRequests.Clear();
        }

        foreach (var completion in pending)
        {
            completion.TrySetCanceled();
        }
    }

    private void RemoveIfCurrent(string key, PendingRequest entry)
    {
        if (_pending.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
        {
            _pending.Remove(key);
        }
    }

    private void HandleNotification(string method, JsonObject? parameters)
    {
        if (!McpClientNotifications.TryGetCancelledRequestId(method, parameters, out var requestIdNode))
        {
            return;
        }

        var key = McpProtocolJson.IdKey(requestIdNode);

        if (key is null)
        {
            return;
        }

        CancellationTokenSource? tokenSource = null;

        lock (_pendingGate)
        {
            if (_pending.TryGetValue(key, out var entry))
            {
                entry.Cancelled = true;
                tokenSource = entry.TokenSource;
            }
        }

        if (tokenSource is not null)
        {
            CancelQuietly(tokenSource);
        }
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

    ValueTask<bool> IMcpOutbound.WriteAsync(JsonNode message, CancellationToken cancellationToken)
    {
        var writer = _writer;
        return writer is null
            ? ValueTask.FromResult(false)
            : writer.TryWriteAsync(message, cancellationToken);
    }

    async ValueTask<JsonObject?> IMcpOutbound.RequestAsync(
        string method,
        JsonObject parameters,
        CancellationToken cancellationToken)
        => await RequestClientAsync(method, parameters, cancellationToken).ConfigureAwait(false);

    private sealed class PendingRequest(CancellationTokenSource tokenSource)
    {
        internal CancellationTokenSource TokenSource { get; } = tokenSource;

        internal bool Cancelled { get; set; }
    }
}
