using System.Collections.Immutable;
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
    private readonly IMcpHost _host;
    private readonly Dictionary<string, PendingRequest> _pending = new(StringComparer.Ordinal);
    private readonly object _pendingGate = new();
    private readonly List<Task> _tasks = [];
    private string _legacyVersion = McpVersions.LatestLegacy;

    internal McpSession(McpServer server, Stream input, Stream output)
    {
        _server = server;
        _input = input;
        _output = output;
        _options = server.Options;
        _host = server.Host;
    }

    internal async ValueTask<int> RunAsync(CancellationToken cancellationToken)
    {
        var reader = new McpLineReader(_input, _options.MaxFrameBytes);
        using var writer = new McpFrameWriter(_output);
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var exitCode = ExitCodes.Success;
        var gracefulEndOfInput = false;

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

            try
            {
                await Task.WhenAll(_tasks).ConfigureAwait(false);
            }
            catch
            {
                // Every task handles its own failures; this is only awaiting their completion so
                // no handler writes after the loop has returned.
            }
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

        if (!message.TryGetPropertyValue("method", out var methodNode)
            || !McpJson.TryGetString(methodNode, out var method)
            || string.IsNullOrEmpty(method))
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
                    return HandleResourcesRead(projection, context, parameters);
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

        var context = new McpProtocolContext(false, negotiated);
        var identity = _server.Identity;

        return new JsonObject
        {
            ["protocolVersion"] = negotiated,
            ["capabilities"] = McpServerShapes.Capabilities(_options),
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
            ["capabilities"] = McpServerShapes.Capabilities(_options),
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

        if (!projection.ToolsByName.TryGetValue(name!, out var tool))
        {
            throw new McpRpcException($"Unknown tool: {name}", McpErrorCodes.InvalidParams);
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

        var plan = McpToolInvocation.Plan(tool, arguments, projection.MaxSuggestions);
        var execution = plan.IsSuccess
            ? await _host.ExecuteAsync(plan.Arguments!, cancellationToken).ConfigureAwait(false)
            : McpToolInvocation.Failure(tool, plan.Diagnostics);

        var result = McpToolResults.BuildCallToolResult(execution, context);
        return McpServerShapes.FinishResult(result, context, _server.Identity);
    }

    private JsonObject HandleResourcesRead(
        McpCatalogProjection projection,
        McpProtocolContext context,
        JsonObject? parameters)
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

        var identity = _server.Identity;
        var contents = McpResources.Read(projection.Catalog, projection, uri!, identity.Name, context);
        var result = new JsonObject { ["contents"] = contents };
        return FinishOptionalCaching(result, context);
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

    private sealed class PendingRequest(CancellationTokenSource tokenSource)
    {
        internal CancellationTokenSource TokenSource { get; } = tokenSource;

        internal bool Cancelled { get; set; }
    }
}
