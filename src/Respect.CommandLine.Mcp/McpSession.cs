using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// One stdio connection: request parsing, era selection, dispatch, cancellation, and framing.
/// </summary>
internal sealed class McpSession
{
    private readonly McpServer _server;
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly McpOptions _options;
    private readonly McpSecurityPolicy _security;
    private readonly IMcpHost _host;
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
    private bool _legacyElicitationSupported;
    private string _legacyVersion = McpVersions.LatestLegacy;

    internal McpSession(McpServer server, Stream input, Stream output)
    {
        _server = server;
        _input = input;
        _output = output;
        _options = server.Options;
        _security = server.Security;
        _host = server.Host;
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
        JsonNode? parsed;

        try
        {
            parsed = JsonNode.Parse(line);
        }
        catch (JsonException exception)
        {
            await writer.TryWriteAsync(
                McpProtocolJson.Error(null, McpErrorCodes.ParseError, "Parse error: " + exception.Message),
                loopCts.Token).ConfigureAwait(false);
            return;
        }

        if (parsed is not JsonObject message)
        {
            await writer.TryWriteAsync(
                McpProtocolJson.Error(null, McpErrorCodes.InvalidRequest, "Invalid Request: expected a JSON object."),
                loopCts.Token).ConfigureAwait(false);
            return;
        }

        var errorId = TryExtractErrorId(message);

        if (!message.TryGetPropertyValue("jsonrpc", out var versionNode)
            || !McpJson.TryGetString(versionNode, out var version)
            || !string.Equals(version, "2.0", StringComparison.Ordinal))
        {
            await writer.TryWriteAsync(
                McpProtocolJson.Error(errorId, McpErrorCodes.InvalidRequest, "Invalid Request: 'jsonrpc' must be '2.0'."),
                loopCts.Token).ConfigureAwait(false);
            return;
        }

        if (!message.TryGetPropertyValue("method", out var methodNode))
        {
            await ProcessClientResponseAsync(message, writer, loopCts.Token).ConfigureAwait(false);
            return;
        }

        if (!McpJson.TryGetString(methodNode, out var method) || string.IsNullOrEmpty(method))
        {
            await writer.TryWriteAsync(
                McpProtocolJson.Error(errorId, McpErrorCodes.InvalidRequest, "Invalid Request: 'method' must be a non-empty string."),
                loopCts.Token).ConfigureAwait(false);
            return;
        }

        if (!McpProtocolJson.TryGetValidId(message, out var hasId, out var id))
        {
            await writer.TryWriteAsync(
                McpProtocolJson.Error(null, McpErrorCodes.InvalidRequest, "Invalid Request: 'id' must be a string or a number."),
                loopCts.Token).ConfigureAwait(false);
            return;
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
                    return;
                }

                await writer.TryWriteAsync(
                    McpProtocolJson.Error(id, McpErrorCodes.InvalidParams, "Invalid params: expected an object."),
                    loopCts.Token).ConfigureAwait(false);
                return;
            }
        }

        if (!hasId)
        {
            HandleNotification(method, parameters);
            return;
        }

        if (string.Equals(method, "initialize", StringComparison.Ordinal))
        {
            await HandleInlineRequestAsync(id!, method, parameters, modern: false, writer, loopCts.Token).ConfigureAwait(false);
            return;
        }

        var modern = string.Equals(method, "server/discover", StringComparison.Ordinal)
            || HasModernMeta(parameters);

        if (string.Equals(method, "tools/call", StringComparison.Ordinal))
        {
            StartToolCall(id!, method, parameters, modern, writer, loopCts);
            return;
        }

        await HandleInlineRequestAsync(id!, method, parameters, modern, writer, loopCts.Token).ConfigureAwait(false);
    }

    private async ValueTask ProcessClientResponseAsync(
        JsonObject message,
        McpFrameWriter writer,
        CancellationToken cancellationToken)
    {
        if (!McpProtocolJson.TryGetValidId(message, out var hasId, out var id) || !hasId)
        {
            await writer.TryWriteAsync(
                McpProtocolJson.Error(null, McpErrorCodes.InvalidRequest, "Invalid Request: a response needs an 'id'."),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var hasResult = message.TryGetPropertyValue("result", out var resultNode);
        var hasError = message.TryGetPropertyValue("error", out var errorNode);

        if (!hasResult && !hasError)
        {
            await writer.TryWriteAsync(
                McpProtocolJson.Error(id, McpErrorCodes.InvalidRequest, "Invalid Request: expected 'method', 'result', or 'error'."),
                cancellationToken).ConfigureAwait(false);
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

        if (hasError)
        {
            pending.TrySetException(ReadClientError(errorNode));
            return;
        }

        if (resultNode is JsonObject result)
        {
            pending.TrySetResult(result);
        }
        else if (resultNode is null)
        {
            pending.TrySetResult(new JsonObject());
        }
        else
        {
            pending.TrySetException(new McpRpcException(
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

    private async ValueTask HandleInlineRequestAsync(
        JsonNode id,
        string method,
        JsonObject? parameters,
        bool modern,
        McpFrameWriter writer,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await HandleRequestAsync(method, parameters, modern, cancellationToken).ConfigureAwait(false);
            await writer.TryWriteAsync(McpProtocolJson.Success(id, result), cancellationToken).ConfigureAwait(false);
        }
        catch (McpRpcException exception)
        {
            await writer.TryWriteAsync(
                McpProtocolJson.Error(id, exception.Code, exception.Message, exception.RpcData),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            await writer.TryWriteAsync(
                McpProtocolJson.Error(id, McpErrorCodes.InternalError, "Internal error: " + exception.Message),
                cancellationToken).ConfigureAwait(false);
        }
    }

    private void StartToolCall(
        JsonNode id,
        string method,
        JsonObject? parameters,
        bool modern,
        McpFrameWriter writer,
        CancellationTokenSource loopCts)
    {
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
                var result = await HandleRequestAsync(method, parameters, modern, tokenSource.Token).ConfigureAwait(false);
                bool skip;

                lock (_pendingGate)
                {
                    skip = entry.Cancelled || loopCts.IsCancellationRequested;
                    RemoveIfCurrent(key, entry);
                }

                if (!skip)
                {
                    await writer.TryWriteAsync(
                        McpProtocolJson.Success(id, result),
                        loopCts.Token).ConfigureAwait(false);
                }
            }
            catch (McpRpcException exception)
            {
                bool skip;

                lock (_pendingGate)
                {
                    skip = entry.Cancelled || loopCts.IsCancellationRequested;
                    RemoveIfCurrent(key, entry);
                }

                if (!skip)
                {
                    await writer.TryWriteAsync(
                        McpProtocolJson.Error(id, exception.Code, exception.Message, exception.RpcData),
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
            catch (Exception exception)
            {
                bool skip;

                lock (_pendingGate)
                {
                    skip = entry.Cancelled || loopCts.IsCancellationRequested;
                    RemoveIfCurrent(key, entry);
                }

                if (!skip)
                {
                    await writer.TryWriteAsync(
                        McpProtocolJson.Error(id, McpErrorCodes.InternalError, "Internal error: " + exception.Message),
                        loopCts.Token).ConfigureAwait(false);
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
        if (!string.Equals(method, "notifications/cancelled", StringComparison.Ordinal) || parameters is null)
        {
            return;
        }

        if (!parameters.TryGetPropertyValue("requestId", out var requestIdNode))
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

    private async ValueTask<JsonObject> HandleRequestAsync(
        string method,
        JsonObject? parameters,
        bool modern,
        CancellationToken cancellationToken)
    {
        if (string.Equals(method, "initialize", StringComparison.Ordinal))
        {
            return HandleInitialize(parameters);
        }

        if (string.Equals(method, "server/discover", StringComparison.Ordinal))
        {
            ValidateModernMeta(parameters);
            return HandleDiscover();
        }

        McpProtocolContext context;

        if (modern)
        {
            ValidateModernMeta(parameters);
            context = new McpProtocolContext(true, McpVersions.Modern);
        }
        else
        {
            context = new McpProtocolContext(false, _legacyVersion);
        }

        switch (method)
        {
            case "ping":
                if (modern)
                {
                    throw new McpRpcException("Method not found: ping", McpErrorCodes.MethodNotFound);
                }

                return new JsonObject();

            case "tools/list":
                {
                    RejectCursor(parameters);
                    var projection = await _server.GetProjectionAsync(cancellationToken).ConfigureAwait(false);
                    return HandleToolsList(projection, context);
                }

            case "tools/call":
                {
                    var projection = await _server.GetProjectionAsync(cancellationToken).ConfigureAwait(false);
                    return await HandleToolsCall(projection, context, parameters, cancellationToken).ConfigureAwait(false);
                }

            case "resources/list":
                {
                    EnsureResources();
                    RejectCursor(parameters);
                    var resources = McpResources.ListResources(context, _server.Identity.Name);
                    var result = new JsonObject { ["resources"] = resources };
                    return FinishOptionalCaching(result, context);
                }

            case "resources/templates/list":
                {
                    EnsureResources();
                    RejectCursor(parameters);
                    var templates = McpResources.ListResourceTemplates(context);
                    var result = new JsonObject { ["resourceTemplates"] = templates };
                    return FinishOptionalCaching(result, context);
                }

            case "resources/read":
                {
                    EnsureResources();
                    var projection = await _server.GetProjectionAsync(cancellationToken).ConfigureAwait(false);
                    return await HandleResourcesReadAsync(projection, context, parameters, cancellationToken).ConfigureAwait(false);
                }

            default:
                throw new McpRpcException($"Method not found: {method}", McpErrorCodes.MethodNotFound);
        }
    }

    private JsonObject HandleInitialize(JsonObject? parameters)
    {
        if (parameters is null
            || !parameters.TryGetPropertyValue("protocolVersion", out var versionNode)
            || !McpJson.TryGetString(versionNode, out var requested)
            || string.IsNullOrEmpty(requested))
        {
            throw new McpRpcException(
                "Invalid params: 'protocolVersion' must be a string.",
                McpErrorCodes.InvalidParams);
        }

        var negotiated = McpVersions.Legacy.Contains(requested)
            ? requested
            : McpVersions.LatestLegacy;

        _legacyVersion = negotiated;
        _legacyElicitationSupported = parameters.TryGetPropertyValue("capabilities", out var capabilitiesNode)
            && capabilitiesNode is JsonObject capabilities
            && capabilities.TryGetPropertyValue("elicitation", out var elicitationNode)
            && elicitationNode is JsonObject;

        var context = new McpProtocolContext(false, negotiated);
        var identity = _server.Identity;

        return new JsonObject
        {
            ["protocolVersion"] = negotiated,
            ["capabilities"] = McpServerShapes.Capabilities(_options, _host.SupportsCatalogChanges),
            ["serverInfo"] = McpServerShapes.ServerInfo(identity, context),
            ["instructions"] = identity.Instructions,
        };
    }

    private JsonObject HandleDiscover()
    {
        var identity = _server.Identity;
        var context = new McpProtocolContext(true, McpVersions.Modern);
        var result = new JsonObject
        {
            ["supportedVersions"] = McpJson.StringArray([McpVersions.Modern]),
            ["capabilities"] = McpServerShapes.Capabilities(_options, _host.SupportsCatalogChanges),
            ["instructions"] = identity.Instructions,
        };

        McpServerShapes.AddCaching(result);
        return McpServerShapes.FinishResult(result, context, identity);
    }

    private JsonObject HandleToolsList(McpCatalogProjection projection, McpProtocolContext context)
    {
        var tools = new JsonArray();

        foreach (var tool in projection.Tools)
        {
            tools.Add((JsonNode?)McpServerShapes.Tool(tool, context));
        }

        var result = new JsonObject { ["tools"] = tools };
        return FinishOptionalCaching(result, context);
    }

    private async ValueTask<JsonObject> HandleToolsCall(
        McpCatalogProjection projection,
        McpProtocolContext context,
        JsonObject? parameters,
        CancellationToken cancellationToken)
    {
        if (parameters is null
            || !parameters.TryGetPropertyValue("name", out var nameNode)
            || !McpJson.TryGetString(nameNode, out var name)
            || string.IsNullOrEmpty(name))
        {
            throw new McpRpcException(
                "Invalid params for tools/call: 'name' must be a non-empty string.",
                McpErrorCodes.InvalidParams);
        }

        var arguments = new JsonObject();

        if (parameters.TryGetPropertyValue("arguments", out var argumentsNode) && argumentsNode is not null)
        {
            if (argumentsNode is not JsonObject objectArguments)
            {
                throw new McpRpcException(
                    "Invalid params for tools/call: 'arguments' must be an object.",
                    McpErrorCodes.InvalidParams);
            }

            arguments = objectArguments;
        }

        if (!projection.ToolsByName.TryGetValue(name!, out var tool))
        {
            if (projection.DeniedToolsByName.TryGetValue(name!, out var denied))
            {
                var deniedArguments = McpToolInvocation.RedactArguments(denied.Tool, arguments);
                return await DenyToolAsync(
                    denied.Tool,
                    deniedArguments,
                    denied.Reason,
                    McpDiagnosticCodes.PolicyDenied,
                    context,
                    cancellationToken).ConfigureAwait(false);
            }

            await AuditAsync(
                new McpAuditEvent
                {
                    Kind = McpAuditEventKind.ToolCallDenied,
                    ToolName = name,
                    Reason = "Unknown tool.",
                    DiagnosticCode = McpErrorCodes.InvalidParams.ToString(CultureInfo.InvariantCulture),
                },
                cancellationToken).ConfigureAwait(false);

            throw new McpRpcException($"Unknown tool: {name}", McpErrorCodes.InvalidParams);
        }

        var plan = McpToolInvocation.Plan(tool, arguments, projection.MaxSuggestions);
        var redactedArguments = McpToolInvocation.RedactArguments(tool, arguments);

        if (!plan.IsSuccess)
        {
            var first = plan.Diagnostics.IsDefaultOrEmpty ? null : plan.Diagnostics[0];
            var audited = await AuditAsync(
                new McpAuditEvent
                {
                    Kind = McpAuditEventKind.ToolCallFailed,
                    ToolName = tool.Name,
                    CommandId = tool.Command.Id.Value,
                    Arguments = redactedArguments,
                    Reason = "Invalid tool arguments.",
                    DiagnosticCode = first?.Code,
                    ExitCode = ExitCodes.UsageError,
                    Success = false,
                },
                cancellationToken).ConfigureAwait(false);

            var failure = McpToolInvocation.Failure(tool, plan.Diagnostics);

            if (!audited)
            {
                failure = AppendAuditFailureWarning(failure);
            }

            return FinishCallResult(failure, context);
        }

        var access = _security.Evaluate(tool);

        if (!access.Allowed)
        {
            return await DenyToolAsync(
                tool,
                redactedArguments,
                access.Reason ?? "Denied by security policy.",
                McpDiagnosticCodes.PolicyDenied,
                context,
                cancellationToken).ConfigureAwait(false);
        }

        if (_security.RequiresConfirmation(tool))
        {
            if (context.Modern)
            {
                var modern = await ConfirmModernAsync(
                    tool,
                    plan.Arguments!,
                    redactedArguments,
                    parameters,
                    cancellationToken).ConfigureAwait(false);

                if (modern.InputRequired is not null)
                {
                    return modern.InputRequired;
                }

                if (modern.Failure is not null)
                {
                    return FinishCallResult(modern.Failure, context);
                }
            }
            else
            {
                var failure = await ConfirmLegacyAsync(
                    tool,
                    redactedArguments,
                    cancellationToken).ConfigureAwait(false);

                if (failure is not null)
                {
                    return FinishCallResult(failure, context);
                }
            }
        }

        McpProgressReporter? progress = null;

        if (McpProgressReporter.TryGetProgressToken(parameters, out var progressToken)
            && _writer is { } writer
            && progressToken is not null)
        {
            progress = new McpProgressReporter(writer, progressToken, cancellationToken);
        }

        var started = Stopwatch.GetTimestamp();
        CommandExecutionResult execution;

        try
        {
            execution = await _host.ExecuteAsync(plan.Arguments!, progress, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (progress is not null)
            {
                await progress.CompleteAsync().ConfigureAwait(false);
            }
        }

        var duration = Stopwatch.GetElapsedTime(started);
        var completed = await AuditAsync(
            new McpAuditEvent
            {
                Kind = McpAuditEventKind.ToolCallCompleted,
                ToolName = tool.Name,
                CommandId = tool.Command.Id.Value,
                Arguments = redactedArguments,
                ExitCode = execution.ExitCode,
                DurationMs = (long)duration.TotalMilliseconds,
                Success = execution.ExitCode == ExitCodes.Success,
                DiagnosticCode = FirstErrorCode(execution.Envelope),
            },
            cancellationToken).ConfigureAwait(false);

        if (!completed)
        {
            execution = AppendAuditFailureWarning(execution);
        }

        return FinishCallResult(execution, context);
    }

    private async ValueTask<JsonObject> HandleResourcesReadAsync(
        McpCatalogProjection projection,
        McpProtocolContext context,
        JsonObject? parameters,
        CancellationToken cancellationToken)
    {
        if (parameters is null
            || !parameters.TryGetPropertyValue("uri", out var uriNode)
            || !McpJson.TryGetString(uriNode, out var uri)
            || string.IsNullOrEmpty(uri))
        {
            throw new McpRpcException(
                "Invalid params: 'uri' must be a non-empty string.",
                McpErrorCodes.InvalidParams);
        }

        var started = Stopwatch.GetTimestamp();
        JsonObject result;

        try
        {
            var identity = _server.Identity;
            var contents = McpResources.Read(projection.Catalog, projection, uri!, identity.Name, context);
            result = new JsonObject { ["contents"] = contents };
        }
        catch (McpRpcException exception)
        {
            await AuditAsync(
                new McpAuditEvent
                {
                    Kind = McpAuditEventKind.ResourceRead,
                    ResourceUri = uri,
                    Success = false,
                    Reason = exception.Message,
                    DiagnosticCode = exception.Code.ToString(CultureInfo.InvariantCulture),
                    DurationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                },
                cancellationToken).ConfigureAwait(false);

            throw;
        }

        var audited = await AuditAsync(
            new McpAuditEvent
            {
                Kind = McpAuditEventKind.ResourceRead,
                ResourceUri = uri,
                Success = true,
                DurationMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            },
            cancellationToken).ConfigureAwait(false);

        if (!audited)
        {
            throw new McpRpcException(
                "The audit sink could not record the resource read.",
                McpErrorCodes.InternalError);
        }

        return FinishOptionalCaching(result, context);
    }

    private JsonObject FinishCallResult(CommandExecutionResult execution, McpProtocolContext context)
    {
        var result = McpToolResults.BuildCallToolResult(execution, context);
        return McpServerShapes.FinishResult(result, context, _server.Identity);
    }

    private async ValueTask<JsonObject> DenyToolAsync(
        McpTool tool,
        JsonObject redactedArguments,
        string reason,
        string diagnosticCode,
        McpProtocolContext context,
        CancellationToken cancellationToken)
    {
        await AuditAsync(
            new McpAuditEvent
            {
                Kind = McpAuditEventKind.ToolCallDenied,
                ToolName = tool.Name,
                CommandId = tool.Command.Id.Value,
                Arguments = redactedArguments,
                Reason = reason,
                DiagnosticCode = diagnosticCode,
            },
            cancellationToken).ConfigureAwait(false);

        var diagnostic = McpDiagnostic.Error(diagnosticCode, reason, tool.Name);
        var result = McpToolInvocation.PolicyFailure(tool, diagnostic);
        return FinishCallResult(result, context);
    }

    private async ValueTask<CommandExecutionResult?> ConfirmLegacyAsync(
        McpTool tool,
        JsonObject redactedArguments,
        CancellationToken cancellationToken)
    {
        if (!await AuditAsync(ConfirmationRequestedEvent(tool, redactedArguments), cancellationToken).ConfigureAwait(false))
        {
            return AuditFailureResult(tool);
        }

        if (_security.ConfirmationHandler is { } handler)
        {
            var request = BuildConfirmationRequest(tool, redactedArguments);
            return await ConfirmWithHandlerAsync(tool, redactedArguments, request, handler, cancellationToken)
                .ConfigureAwait(false);
        }

        if (!_legacyElicitationSupported)
        {
            return await RefuseConfirmationAsync(
                tool,
                redactedArguments,
                "This destructive tool requires confirmation, but the client did not declare the elicitation " +
                "capability and no host confirmation handler is configured.",
                McpDiagnosticCodes.ConfirmationRequired,
                "Confirmation unavailable.",
                cancellationToken).ConfigureAwait(false);
        }

        JsonObject? elicitationResult;

        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(_security.ConfirmationTimeout);

            try
            {
                elicitationResult = await RequestClientAsync(
                    "elicitation/create",
                    BuildElicitationParameters(tool, redactedArguments),
                    timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return await RefuseConfirmationAsync(
                    tool,
                    redactedArguments,
                    "The confirmation request timed out.",
                    McpDiagnosticCodes.ConfirmationExpired,
                    "Confirmation timed out.",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (McpRpcException exception)
            {
                return await RefuseConfirmationAsync(
                    tool,
                    redactedArguments,
                    "The client could not complete confirmation: " + exception.Message,
                    McpDiagnosticCodes.ConfirmationRequired,
                    "Client confirmation request failed: " + exception.Message,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                return await RefuseConfirmationAsync(
                    tool,
                    redactedArguments,
                    "The confirmation request could not be sent: " + exception.Message,
                    McpDiagnosticCodes.ConfirmationRequired,
                    "Client connection could not carry the confirmation.",
                    cancellationToken).ConfigureAwait(false);
            }
        }

        if (!IsConfirmedElicitation(elicitationResult))
        {
            var reason = DescribeElicitationResult(elicitationResult);
            return await RefuseConfirmationAsync(
                tool,
                redactedArguments,
                "The destructive tool call was not confirmed: " + reason,
                McpDiagnosticCodes.ConfirmationDenied,
                reason,
                cancellationToken).ConfigureAwait(false);
        }

        if (!await AuditAsync(ConfirmationApprovedEvent(tool, redactedArguments), cancellationToken).ConfigureAwait(false))
        {
            return AuditFailureResult(tool);
        }

        return null;
    }

    private async ValueTask<ModernConfirmationResult> ConfirmModernAsync(
        McpTool tool,
        IReadOnlyList<string> commandTokens,
        JsonObject redactedArguments,
        JsonObject parameters,
        CancellationToken cancellationToken)
    {
        if (TryGetConfirmationRetry(parameters, out var retryInvalid, out var requestState, out var inputResponses))
        {
            if (retryInvalid || string.IsNullOrEmpty(requestState))
            {
                return ModernConfirmationResult.Failed(await RefuseConfirmationAsync(
                    tool,
                    redactedArguments,
                    "The confirmation state is invalid.",
                    McpDiagnosticCodes.ConfirmationDenied,
                    "Invalid confirmation state.",
                    cancellationToken).ConfigureAwait(false));
            }

            var validation = _server.ConfirmationState.Validate(requestState!, tool.Name, commandTokens);

            if (validation.Status != McpConfirmationTokenStatus.Valid)
            {
                var (code, message) = validation.Status switch
                {
                    McpConfirmationTokenStatus.Expired => (
                        McpDiagnosticCodes.ConfirmationExpired,
                        "The confirmation request expired."),
                    McpConfirmationTokenStatus.Used => (
                        McpDiagnosticCodes.ConfirmationDenied,
                        "The confirmation state has already been used."),
                    _ => (
                        McpDiagnosticCodes.ConfirmationDenied,
                        validation.Reason ?? "The confirmation state is invalid."),
                };

                return ModernConfirmationResult.Failed(await RefuseConfirmationAsync(
                    tool,
                    redactedArguments,
                    message,
                    code,
                    validation.Reason ?? message,
                    cancellationToken).ConfigureAwait(false));
            }

            var confirmationKey = validation.Key ?? "confirm";

            if (!IsConfirmedModern(inputResponses, confirmationKey))
            {
                var reason = DescribeModernResult(inputResponses, confirmationKey);

                return ModernConfirmationResult.Failed(await RefuseConfirmationAsync(
                    tool,
                    redactedArguments,
                    "The destructive tool call was not confirmed: " + reason,
                    McpDiagnosticCodes.ConfirmationDenied,
                    reason,
                    cancellationToken).ConfigureAwait(false));
            }

            if (!await AuditAsync(ConfirmationApprovedEvent(tool, redactedArguments), cancellationToken).ConfigureAwait(false))
            {
                return ModernConfirmationResult.Failed(AuditFailureResult(tool));
            }

            return default;
        }

        if (!await AuditAsync(ConfirmationRequestedEvent(tool, redactedArguments), cancellationToken).ConfigureAwait(false))
        {
            return ModernConfirmationResult.Failed(AuditFailureResult(tool));
        }

        if (_security.ConfirmationHandler is { } handler)
        {
            var request = BuildConfirmationRequest(tool, redactedArguments);
            var failure = await ConfirmWithHandlerAsync(tool, redactedArguments, request, handler, cancellationToken)
                .ConfigureAwait(false);
            return new ModernConfirmationResult(failure, null);
        }

        if (!ClientSupportsElicitation(modern: true, parameters))
        {
            return ModernConfirmationResult.Failed(await RefuseConfirmationAsync(
                tool,
                redactedArguments,
                "This destructive tool requires confirmation, but the client did not declare the elicitation " +
                "capability and no host confirmation handler is configured.",
                McpDiagnosticCodes.ConfirmationRequired,
                "Confirmation unavailable.",
                cancellationToken).ConfigureAwait(false));
        }

        var state = _server.ConfirmationState.Issue(
            tool.Name,
            commandTokens,
            _security.ConfirmationTimeout);
        var requestStateValue = new JsonObject
        {
            ["resultType"] = "input_required",
            ["inputRequests"] = new JsonObject
            {
                ["confirm"] = new JsonObject
                {
                    ["method"] = "elicitation/create",
                    ["params"] = BuildElicitationParameters(tool, redactedArguments),
                },
            },
            ["requestState"] = JsonValue.Create(state),
            ["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/serverInfo"] =
                    McpServerShapes.ServerInfo(_server.Identity, new McpProtocolContext(true, McpVersions.Modern)),
            },
        };

        return new ModernConfirmationResult(null, requestStateValue);
    }

    private async ValueTask<CommandExecutionResult?> ConfirmWithHandlerAsync(
        McpTool tool,
        JsonObject redactedArguments,
        McpConfirmationRequest request,
        McpConfirmationHandler handler,
        CancellationToken cancellationToken)
    {
        McpConfirmationDecision decision;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_security.ConfirmationTimeout);
            decision = await handler(request, timeout.Token)
                .AsTask()
                .WaitAsync(timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return await RefuseConfirmationAsync(
                tool,
                redactedArguments,
                "The confirmation request timed out.",
                McpDiagnosticCodes.ConfirmationExpired,
                "Host confirmation handler timed out.",
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            return await RefuseConfirmationAsync(
                tool,
                redactedArguments,
                "The confirmation handler failed: " + exception.Message,
                McpDiagnosticCodes.ConfirmationRequired,
                "Host confirmation handler failed.",
                cancellationToken).ConfigureAwait(false);
        }

        if (decision != McpConfirmationDecision.Allow)
        {
            return await RefuseConfirmationAsync(
                tool,
                redactedArguments,
                "The destructive tool call was denied by the confirmation handler.",
                McpDiagnosticCodes.ConfirmationDenied,
                "Host confirmation handler denied the call.",
                cancellationToken).ConfigureAwait(false);
        }

        if (!await AuditAsync(ConfirmationApprovedEvent(tool, redactedArguments), cancellationToken).ConfigureAwait(false))
        {
            return AuditFailureResult(tool);
        }

        return null;
    }

    private async ValueTask<CommandExecutionResult> RefuseConfirmationAsync(
        McpTool tool,
        JsonObject redactedArguments,
        string message,
        string diagnosticCode,
        string auditReason,
        CancellationToken cancellationToken)
    {
        await AuditAsync(
            new McpAuditEvent
            {
                Kind = McpAuditEventKind.ConfirmationDenied,
                ToolName = tool.Name,
                CommandId = tool.Command.Id.Value,
                Arguments = redactedArguments,
                Reason = auditReason,
                DiagnosticCode = diagnosticCode,
            },
            cancellationToken).ConfigureAwait(false);

        return McpToolInvocation.PolicyFailure(
            tool,
            McpDiagnostic.Error(diagnosticCode, message, tool.Name));
    }

    private async ValueTask<bool> AuditAsync(McpAuditEvent entry, CancellationToken cancellationToken)
    {
        if (_security.AuditSink is not { } sink)
        {
            return true;
        }

        try
        {
            await sink.WriteAsync(entry, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static McpAuditEvent ConfirmationRequestedEvent(McpTool tool, JsonObject redactedArguments) => new()
    {
        Kind = McpAuditEventKind.ConfirmationRequested,
        ToolName = tool.Name,
        CommandId = tool.Command.Id.Value,
        Arguments = redactedArguments,
        Reason = "Destructive tool requires confirmation.",
    };

    private static McpAuditEvent ConfirmationApprovedEvent(McpTool tool, JsonObject redactedArguments) => new()
    {
        Kind = McpAuditEventKind.ConfirmationApproved,
        ToolName = tool.Name,
        CommandId = tool.Command.Id.Value,
        Arguments = redactedArguments,
        Reason = "Confirmation approved.",
    };

    private static McpConfirmationRequest BuildConfirmationRequest(McpTool tool, JsonObject redactedArguments) => new()
    {
        ToolName = tool.Name,
        CommandId = tool.Command.Id,
        Title = tool.Title,
        Description = tool.Description,
        Arguments = (JsonObject)redactedArguments.DeepClone(),
        Effects = tool.Effects,
        Destructive = tool.Destructive,
    };

    private static JsonObject BuildElicitationParameters(McpTool tool, JsonObject redactedArguments) => new()
    {
        ["mode"] = "form",
        ["message"] = BuildConfirmationMessage(tool, redactedArguments),
        ["requestedSchema"] = BuildConfirmationSchema(),
    };

    private static string BuildConfirmationMessage(McpTool tool, JsonObject redactedArguments)
    {
        var args = redactedArguments.ToJsonString(CommandModelJson.Options);
        return $"Approve running destructive tool '{tool.Name}' ({tool.Title})? " +
            $"Effects: {tool.Effects}. Arguments: {args}";
    }

    private static JsonObject BuildConfirmationSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["confirm"] = new JsonObject
            {
                ["type"] = "boolean",
                ["title"] = "Confirm execution",
                ["description"] = "Set to true only if you approve running this destructive tool call.",
            },
        },
        ["required"] = McpJson.StringArray(["confirm"]),
        ["additionalProperties"] = false,
    };

    private static bool IsConfirmedElicitation(JsonObject? result)
    {
        if (result is null
            || !McpJson.TryGetString(result["action"], out var action)
            || !string.Equals(action, "accept", StringComparison.Ordinal)
            || result["content"] is not JsonObject content)
        {
            return false;
        }

        return McpJson.TryGetBool(content["confirm"], out var confirm) && confirm;
    }

    private static string DescribeElicitationResult(JsonObject? result)
    {
        if (result is null)
        {
            return "the client returned no result.";
        }

        if (!McpJson.TryGetString(result["action"], out var action) || string.IsNullOrEmpty(action))
        {
            return "the client returned no action.";
        }

        if (!string.Equals(action, "accept", StringComparison.Ordinal))
        {
            return $"the client returned action '{action}'.";
        }

        if (result["content"] is not JsonObject content)
        {
            return "the client did not return confirmation content.";
        }

        if (!McpJson.TryGetBool(content["confirm"], out var confirm) || !confirm)
        {
            return "the confirmation checkbox was not accepted.";
        }

        return "the confirmation was not accepted.";
    }

    private static bool IsConfirmedModern(JsonObject? inputResponses, string key)
    {
        if (inputResponses is null
            || !inputResponses.TryGetPropertyValue(key, out var node)
            || node is not JsonObject result)
        {
            return false;
        }

        return IsConfirmedElicitation(result);
    }

    private static string DescribeModernResult(JsonObject? inputResponses, string key)
    {
        if (inputResponses is null)
        {
            return "the confirmation response is missing.";
        }

        if (!inputResponses.TryGetPropertyValue(key, out var node))
        {
            return "the confirmation response did not include the expected entry.";
        }

        return node is JsonObject result
            ? DescribeElicitationResult(result)
            : "the confirmation response was not an object.";
    }

    private static bool TryGetConfirmationRetry(
        JsonObject parameters,
        out bool invalid,
        out string? requestState,
        out JsonObject? inputResponses)
    {
        invalid = false;
        requestState = null;
        inputResponses = null;

        var hasState = parameters.TryGetPropertyValue("requestState", out var stateNode) && stateNode is not null;
        var hasResponses = parameters.TryGetPropertyValue("inputResponses", out var responsesNode) && responsesNode is not null;

        if (!hasState && !hasResponses)
        {
            return false;
        }

        if (!hasState
            || !McpJson.TryGetString(stateNode, out requestState)
            || string.IsNullOrEmpty(requestState))
        {
            invalid = true;
            return true;
        }

        if (!hasResponses)
        {
            return true;
        }

        if (responsesNode is not JsonObject responses)
        {
            invalid = true;
            return true;
        }

        inputResponses = responses;
        return true;
    }

    private bool ClientSupportsElicitation(bool modern, JsonObject parameters)
    {
        if (!modern)
        {
            return _legacyElicitationSupported;
        }

        if (parameters["_meta"] is not JsonObject meta
            || meta["io.modelcontextprotocol/clientCapabilities"] is not JsonObject capabilities)
        {
            return false;
        }

        return capabilities.TryGetPropertyValue("elicitation", out var elicitation)
            && elicitation is JsonObject;
    }

    private static CommandExecutionResult AuditFailureResult(McpTool tool)
    {
        var diagnostic = McpDiagnostic.Error(
            McpDiagnosticCodes.AuditFailed,
            "The audit sink failed to record a required event; the tool call was not executed.",
            tool.Name);

        return McpToolInvocation.PolicyFailure(tool, diagnostic);
    }

    private static CommandExecutionResult AppendAuditFailureWarning(CommandExecutionResult result)
    {
        var warning = Diagnostic.Warning(
            McpDiagnosticCodes.AuditFailed,
            "The audit sink could not record the tool call result.");

        return result with
        {
            Envelope = result.Envelope with
            {
                Diagnostics = result.Envelope.Diagnostics.Add(warning),
            },
        };
    }

    private static string? FirstErrorCode(OutputEnvelope envelope)
    {
        foreach (var diagnostic in envelope.Diagnostics)
        {
            if (diagnostic is not null && diagnostic.Severity == DiagnosticSeverity.Error)
            {
                return diagnostic.Code;
            }
        }

        return null;
    }

    private JsonObject FinishOptionalCaching(JsonObject result, McpProtocolContext context)
    {
        if (context.Modern)
        {
            McpServerShapes.AddCaching(result);
        }

        return McpServerShapes.FinishResult(result, context, _server.Identity);
    }

    private void EnsureResources()
    {
        if (!_options.ExposeResources)
        {
            throw new McpRpcException(
                "Resources not supported",
                McpErrorCodes.MethodNotFound,
                new JsonObject { ["reason"] = "Server does not support the resources capability" });
        }
    }

    private static void RejectCursor(JsonObject? parameters)
    {
        if (parameters is not null
            && parameters.TryGetPropertyValue("cursor", out var cursor)
            && cursor is not null)
        {
            throw new McpRpcException("Invalid cursor", McpErrorCodes.InvalidParams);
        }
    }

    private static void ValidateModernMeta(JsonObject? parameters)
    {
        if (parameters is null || parameters["_meta"] is not JsonObject meta)
        {
            throw new McpRpcException(
                "Invalid params: '_meta' is required.",
                McpErrorCodes.InvalidParams);
        }

        if (!meta.TryGetPropertyValue("io.modelcontextprotocol/protocolVersion", out var versionNode)
            || !McpJson.TryGetString(versionNode, out var requested)
            || string.IsNullOrEmpty(requested))
        {
            throw new McpRpcException(
                "Invalid params: '_meta.io.modelcontextprotocol/protocolVersion' must be a string.",
                McpErrorCodes.InvalidParams);
        }

        if (!string.Equals(requested, McpVersions.Modern, StringComparison.Ordinal))
        {
            throw new McpRpcException(
                "Unsupported protocol version",
                McpErrorCodes.UnsupportedProtocolVersion,
                new JsonObject
                {
                    ["supported"] = McpJson.StringArray([McpVersions.Modern]),
                    ["requested"] = requested,
                });
        }

        if (!meta.TryGetPropertyValue("io.modelcontextprotocol/clientCapabilities", out var capabilitiesNode)
            || capabilitiesNode is not JsonObject)
        {
            throw new McpRpcException(
                "Invalid params: '_meta.io.modelcontextprotocol/clientCapabilities' is required.",
                McpErrorCodes.InvalidParams);
        }
    }

    private static bool HasModernMeta(JsonObject? parameters)
        => parameters is not null
            && parameters["_meta"] is JsonObject meta
            && meta.ContainsKey("io.modelcontextprotocol/protocolVersion");

    private static JsonNode? TryExtractErrorId(JsonObject message)
    {
        if (!message.TryGetPropertyValue("id", out var id) || id is null)
        {
            return null;
        }

        var kind = id.GetValueKind();
        return kind is JsonValueKind.String or JsonValueKind.Number ? id : null;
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

    private readonly record struct ModernConfirmationResult(
        CommandExecutionResult? Failure,
        JsonObject? InputRequired)
    {
        internal static ModernConfirmationResult Failed(CommandExecutionResult failure)
            => new(failure, null);
    }

    private sealed class PendingRequest(CancellationTokenSource tokenSource)
    {
        internal CancellationTokenSource TokenSource { get; } = tokenSource;

        internal bool Cancelled { get; set; }
    }
}
