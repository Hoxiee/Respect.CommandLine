using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Respect.CommandLine;

/// <summary>
/// The request handler behind <c>MapRespectMcp</c>: Streamable HTTP POST, GET SSE streams, and
/// legacy session termination.
/// </summary>
internal sealed class McpHttpEndpoint : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly McpServer _server;
    private readonly McpHttpOptions _options;
    private readonly McpRequestDispatcher _dispatcher;
    private readonly int _bodyLimit;
    private readonly string[]? _allowedOrigins;
    private readonly string[]? _allowedHosts;
    private readonly int _maxSessions;
    private readonly TimeSpan _sessionIdleTimeout;
    private readonly int _maxEventStreams;
    private readonly Dictionary<string, McpHttpSession> _sessions = new(StringComparer.Ordinal);
    private readonly object _sessionsGate = new();
    private readonly List<Channel<JsonObject>> _streams = [];
    private readonly object _streamsGate = new();
    private int _sessionReservations;
    private int _disposed;
    private long _serverRequestCounter;

    internal McpHttpEndpoint(McpServer server, McpHttpOptions options)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(options);

        if (string.IsNullOrWhiteSpace(options.Path) || options.Path[0] != '/')
        {
            throw new ArgumentException(
                "McpHttpOptions.Path must be a non-empty absolute path that starts with '/'.",
                nameof(options));
        }

        if (options.MaxRequestBodyBytes is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxRequestBodyBytes,
                "McpHttpOptions.MaxRequestBodyBytes must be positive.");
        }

        if (options.MaxSessions <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxSessions,
                "McpHttpOptions.MaxSessions must be positive.");
        }

        if (options.SessionIdleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.SessionIdleTimeout,
                "McpHttpOptions.SessionIdleTimeout must be positive.");
        }

        if (options.MaxEventStreams <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxEventStreams,
                "McpHttpOptions.MaxEventStreams must be positive.");
        }

        _server = server;
        _options = options;
        _dispatcher = new McpRequestDispatcher(server);
        _bodyLimit = options.MaxRequestBodyBytes ?? server.Options.MaxFrameBytes;
        _allowedOrigins = SnapshotList(options.AllowedOrigins, "AllowedOrigins", trimTrailingSlash: true);
        _allowedHosts = SnapshotList(options.AllowedHosts, "AllowedHosts", trimTrailingSlash: false);
        _maxSessions = options.MaxSessions;
        _sessionIdleTimeout = options.SessionIdleTimeout;
        _maxEventStreams = options.MaxEventStreams;

        if (server.Host.SupportsCatalogChanges)
        {
            server.Host.CatalogChanged += OnCatalogChanged;
        }
    }

    internal string Path => _options.Path;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_server.Host.SupportsCatalogChanges)
        {
            _server.Host.CatalogChanged -= OnCatalogChanged;
        }

        McpHttpSession[] sessions;

        lock (_sessionsGate)
        {
            sessions = _sessions.Values.ToArray();
            _sessions.Clear();
        }

        foreach (var session in sessions)
        {
            session.Dispose();
        }

        Channel<JsonObject>[] streams;

        lock (_streamsGate)
        {
            streams = _streams.ToArray();
            _streams.Clear();
        }

        foreach (var stream in streams)
        {
            stream.Writer.TryComplete();
        }
    }

    internal async Task HandleAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        try
        {
            if (!await ValidateRequestAsync(context).ConfigureAwait(false))
            {
                return;
            }

            if (HttpMethods.IsPost(context.Request.Method))
            {
                await HandlePostAsync(context).ConfigureAwait(false);
                return;
            }

            if (HttpMethods.IsGet(context.Request.Method))
            {
                await HandleGetAsync(context).ConfigureAwait(false);
                return;
            }

            if (HttpMethods.IsDelete(context.Request.Method))
            {
                await HandleDeleteAsync(context).ConfigureAwait(false);
                return;
            }

            context.Response.Headers.Allow = "GET, POST, DELETE";
            await WriteErrorAsync(
                context,
                StatusCodes.Status405MethodNotAllowed,
                McpErrorCodes.MethodNotFound,
                "Method not allowed.").ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
            {
                context.Response.StatusCode = StatusCodes.Status202Accepted;
            }
        }
        catch (Exception) when (context.Response.HasStarted)
        {
            context.Abort();
        }
        catch (Exception)
        {
            try
            {
                if (!context.Response.HasStarted)
                {
                    await WriteErrorAsync(
                        context,
                        StatusCodes.Status500InternalServerError,
                        McpErrorCodes.InternalError,
                        "Internal server error.").ConfigureAwait(false);
                }
            }
            catch
            {
                context.Abort();
            }
        }
    }

    private async ValueTask<bool> ValidateRequestAsync(HttpContext context)
    {
        if (!ValidateHost(context))
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status403Forbidden,
                McpErrorCodes.InvalidRequest,
                "Forbidden: Host header is not allowed.").ConfigureAwait(false);
            return false;
        }

        if (!ValidateOrigin(context))
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status403Forbidden,
                McpErrorCodes.InvalidRequest,
                "Forbidden: Origin header is not allowed.").ConfigureAwait(false);
            return false;
        }

        if (_options.AuthorizeAsync is { } authorize)
        {
            var result = await authorize(context, context.RequestAborted).ConfigureAwait(false);

            if (!result.Allowed)
            {
                if (context.Response.HasStarted)
                {
                    context.Abort();
                    return false;
                }

                var statusCode = result.StatusCode is >= 400 and <= 599
                    ? result.StatusCode
                    : StatusCodes.Status401Unauthorized;

                await WriteErrorAsync(
                    context,
                    statusCode,
                    McpErrorCodes.InvalidRequest,
                    result.Error ?? "Unauthorized.").ConfigureAwait(false);
                return false;
            }
        }

        return true;
    }

    private bool ValidateHost(HttpContext context)
    {
        var requestHost = context.Request.Host;

        if (!requestHost.HasValue)
        {
            return false;
        }

        if (_allowedHosts is null)
        {
            var hostName = requestHost.Host;

            if (hostName.Length > 1 && hostName[0] == '[' && hostName[^1] == ']')
            {
                hostName = hostName[1..^1];
            }

            return string.Equals(hostName, "localhost", StringComparison.OrdinalIgnoreCase)
                || string.Equals(hostName, "127.0.0.1", StringComparison.Ordinal)
                || string.Equals(hostName, "::1", StringComparison.Ordinal);
        }

        var value = requestHost.Value;
        var host = requestHost.Host;

        foreach (var pattern in _allowedHosts)
        {
            if (string.Equals(pattern, "*", StringComparison.Ordinal)
                || string.Equals(pattern, value, StringComparison.OrdinalIgnoreCase)
                || string.Equals(pattern, host, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (pattern.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = pattern[1..];

                if (host.Length > suffix.Length
                    && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private bool ValidateOrigin(HttpContext context)
    {
        var origins = context.Request.Headers.Origin;

        if (origins.Count == 0)
        {
            return true;
        }

        if (origins.Count != 1 || string.IsNullOrWhiteSpace(origins[0]))
        {
            return false;
        }

        var origin = origins[0]!.Trim();

        if (_allowedOrigins is not null)
        {
            var trimmedOrigin = origin.TrimEnd('/');

            foreach (var allowed in _allowedOrigins)
            {
                if (string.Equals(allowed, "*", StringComparison.Ordinal)
                    || string.Equals(allowed, trimmedOrigin, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme is not ("http" or "https")
            || !string.Equals(uri.Scheme, context.Request.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Authority, context.Request.Host.Value, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return uri.AbsolutePath == "/"
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment)
            && string.IsNullOrEmpty(uri.UserInfo);
    }

    private async Task HandlePostAsync(HttpContext context)
    {
        if (!McpHttpAccept.IsJsonContentType(context.Request.ContentType))
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status415UnsupportedMediaType,
                McpErrorCodes.InvalidRequest,
                "Content-Type must be application/json.").ConfigureAwait(false);
            return;
        }

        if (!McpHttpAccept.AcceptsJsonAndEventStream(context.Request.Headers.Accept))
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status406NotAcceptable,
                McpErrorCodes.InvalidRequest,
                "Accept must include application/json and text/event-stream.").ConfigureAwait(false);
            return;
        }

        var body = await ReadBodyAsync(context, context.RequestAborted).ConfigureAwait(false);

        if (body.Status == McpBodyStatus.TooLarge)
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status413PayloadTooLarge,
                McpErrorCodes.InvalidRequest,
                $"Request body exceeds the {_bodyLimit}-byte limit.").ConfigureAwait(false);
            return;
        }

        if (body.Status == McpBodyStatus.InvalidEncoding)
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status400BadRequest,
                McpErrorCodes.ParseError,
                "Parse error: input is not valid UTF-8.").ConfigureAwait(false);
            return;
        }

        JsonNode? parsed;

        try
        {
            parsed = JsonNode.Parse(body.Text!);
        }
        catch (JsonException exception)
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status400BadRequest,
                McpErrorCodes.ParseError,
                "Parse error: " + exception.Message).ConfigureAwait(false);
            return;
        }

        McpInboundMessage[] messages;
        bool isBatch;

        if (parsed is JsonObject)
        {
            messages = [McpMessageParser.Classify(parsed)];
            isBatch = false;
        }
        else if (parsed is JsonArray array && array.Count > 0)
        {
            messages = new McpInboundMessage[array.Count];

            for (var index = 0; index < array.Count; index++)
            {
                messages[index] = McpMessageParser.Classify(array[index]);
            }

            isBatch = true;
        }
        else
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status400BadRequest,
                McpErrorCodes.InvalidRequest,
                "Invalid Request: expected a JSON object or a non-empty array.").ConfigureAwait(false);
            return;
        }

        PruneExpiredSessions();

        McpHttpSession? session = null;

        if (context.Request.Headers.TryGetValue("Mcp-Session-Id", out var sessionValues))
        {
            if (!TryReadSessionId(sessionValues, out var sessionId))
            {
                await WriteErrorAsync(
                    context,
                    StatusCodes.Status400BadRequest,
                    McpErrorCodes.InvalidRequest,
                    "Mcp-Session-Id header must contain one non-empty session id.").ConfigureAwait(false);
                return;
            }

            if (!TryGetSession(sessionId!, out session))
            {
                await WriteErrorAsync(
                    context,
                    StatusCodes.Status404NotFound,
                    McpErrorCodes.InvalidRequest,
                    "Session not found.").ConfigureAwait(false);
                return;
            }
        }

        var containsInitialize = false;

        foreach (var message in messages)
        {
            if (message.Kind == McpInboundKind.Request
                && string.Equals(message.Method, "initialize", StringComparison.Ordinal))
            {
                containsInitialize = true;
                break;
            }
        }

        if (session is null && !containsInitialize)
        {
            var requiresSession = false;

            foreach (var message in messages)
            {
                if (message.Kind == McpInboundKind.Request
                    && !message.Modern
                    && !string.Equals(message.Method, "initialize", StringComparison.Ordinal))
                {
                    requiresSession = true;
                    break;
                }
            }

            if (requiresSession)
            {
                await WriteErrorAsync(
                    context,
                    StatusCodes.Status400BadRequest,
                    McpErrorCodes.InvalidRequest,
                    "Mcp-Session-Id header is required for legacy MCP sessions.").ConfigureAwait(false);
                return;
            }
        }

        var newSession = session is null && containsInitialize
            ? new McpHttpSession(CreateSessionId())
            : null;
        var activeSession = session ?? newSession;
        var state = activeSession?.State ?? new McpSessionState();
        var registered = false;
        var reservationHeld = false;

        if (newSession is not null)
        {
            var reserved = false;

            lock (_sessionsGate)
            {
                if (Volatile.Read(ref _disposed) == 0
                    && _sessions.Count + _sessionReservations < _maxSessions)
                {
                    _sessionReservations++;
                    reserved = true;
                }
            }

            if (!reserved)
            {
                newSession.Terminate();
                await WriteErrorAsync(
                    context,
                    StatusCodes.Status503ServiceUnavailable,
                    McpErrorCodes.InvalidRequest,
                    "MCP session limit reached.").ConfigureAwait(false);
                return;
            }

            reservationHeld = true;
            context.Response.Headers["Mcp-Session-Id"] = newSession.Id;
        }

        void ReleaseReservation()
        {
            if (!reservationHeld)
            {
                return;
            }

            lock (_sessionsGate)
            {
                _sessionReservations--;
            }

            reservationHeld = false;
        }

        void OnInitializeSucceeded()
        {
            if (registered)
            {
                return;
            }

            if (newSession is not null)
            {
                var added = false;

                lock (_sessionsGate)
                {
                    if (Volatile.Read(ref _disposed) == 0)
                    {
                        _sessions[newSession.Id] = newSession;
                        added = true;
                    }

                    if (reservationHeld)
                    {
                        _sessionReservations--;
                        reservationHeld = false;
                    }
                }

                if (!added)
                {
                    newSession.Terminate();
                }

                if (!context.Response.HasStarted)
                {
                    context.Response.Headers["Mcp-Session-Id"] = newSession.Id;
                }
            }
            else if (session is not null && !context.Response.HasStarted)
            {
                context.Response.Headers["Mcp-Session-Id"] = session.Id;
            }

            registered = true;
        }

        var stream = false;
        var legacyElicitationSupported = state.LegacyElicitationSupported;

        foreach (var message in messages)
        {
            if (message.Kind == McpInboundKind.Request
                && string.Equals(message.Method, "initialize", StringComparison.Ordinal))
            {
                legacyElicitationSupported = McpMessageParser.DeclaresElicitation(message.Parameters);
            }

            if (RequiresEventStream(message, legacyElicitationSupported))
            {
                stream = true;
            }
        }

        try
        {
            using var connection = CreateConnectionToken(context, activeSession);

            if (stream)
            {
                await HandlePostStreamAsync(
                    context,
                    messages,
                    activeSession,
                    state,
                    isBatch,
                    connection,
                    OnInitializeSucceeded).ConfigureAwait(false);
                return;
            }

            var responses = await ExecuteMessagesAsync(
                context,
                messages,
                activeSession,
                state,
                outbound: null,
                OnInitializeSucceeded,
                connection.Token).ConfigureAwait(false);

            if (responses.Count == 0)
            {
                context.Response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }

            if (isBatch)
            {
                await WriteJsonResponsesAsync(context, responses, StatusCodes.Status200OK).ConfigureAwait(false);
            }
            else
            {
                await WriteJsonResponseAsync(context, responses[0], StatusCodes.Status200OK).ConfigureAwait(false);
            }
        }
        finally
        {
            ReleaseReservation();

            if (newSession is not null && !registered)
            {
                if (!context.Response.HasStarted)
                {
                    context.Response.Headers.Remove("Mcp-Session-Id");
                }

                newSession.Terminate();
            }
        }
    }

    private async Task HandlePostStreamAsync(
        HttpContext context,
        IReadOnlyList<McpInboundMessage> messages,
        McpHttpSession? activeSession,
        McpSessionState state,
        bool isBatch,
        CancellationTokenSource connection,
        Action onInitializeSucceeded)
    {
        PrepareEventStream(context);

        using var outbound = new McpHttpSseOutbound(
            context.Response.Body,
            activeSession,
            activeSession is not null ? activeSession.NextServerRequestId : NextServerRequestId,
            () => CancelQuietly(connection));

        List<McpResponseMessage> responses;

        try
        {
            responses = await ExecuteMessagesAsync(
                context,
                messages,
                activeSession,
                state,
                outbound,
                onInitializeSucceeded,
                connection.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (outbound.Faulted)
        {
            return;
        }

        if (isBatch)
        {
            if (responses.Count == 0)
            {
                return;
            }

            await outbound.WriteResponsesAsync(responses, connection.Token).ConfigureAwait(false);
        }
        else if (responses.Count > 0)
        {
            await outbound.WriteResponseAsync(responses[0], connection.Token).ConfigureAwait(false);
        }
    }

    private async ValueTask<List<McpResponseMessage>> ExecuteMessagesAsync(
        HttpContext context,
        IReadOnlyList<McpInboundMessage> messages,
        McpHttpSession? activeSession,
        McpSessionState state,
        IMcpOutbound? outbound,
        Action onInitializeSucceeded,
        CancellationToken connectionToken)
    {
        var responses = new List<McpResponseMessage>();
        var requestAborted = context.RequestAborted;

        foreach (var message in messages)
        {
            switch (message.Kind)
            {
                case McpInboundKind.Ignore:
                    break;

                case McpInboundKind.Notification:
                    HandleNotification(message, activeSession);
                    break;

                case McpInboundKind.ClientResponse:
                    activeSession?.CompleteClientRequest(message.Raw!);
                    break;

                case McpInboundKind.Error:
                    if (message.ErrorResponse is not null)
                    {
                        responses.Add(new McpResponseMessage(message.ErrorResponse));
                    }

                    break;

                case McpInboundKind.Request:
                    {
                        var isInitialize = string.Equals(message.Method, "initialize", StringComparison.Ordinal);
                        var requestHandle = activeSession is not null
                            ? activeSession.BeginRequest(message.Id!, connectionToken)
                            : new McpHttpRequestHandle(CancellationTokenSource.CreateLinkedTokenSource(connectionToken));

                        try
                        {
                            var response = await _dispatcher.HandleRequestMessageAsync(
                                message,
                                state,
                                outbound,
                                requestHandle.Token).ConfigureAwait(false);

                            if (requestHandle.TryCommitResponse())
                            {
                                responses.Add(response);

                                if (isInitialize && !response.IsError)
                                {
                                    onInitializeSucceeded();
                                }
                            }
                        }
                        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested
                            && !connectionToken.IsCancellationRequested)
                        {
                            // notifications/cancelled cancelled this request; omit its response.
                        }
                        finally
                        {
                            if (activeSession is not null)
                            {
                                activeSession.EndRequest(message.Id, requestHandle);
                            }
                            else
                            {
                                requestHandle.Dispose();
                            }
                        }

                        break;
                    }
            }
        }

        return responses;
    }

    private static void HandleNotification(McpInboundMessage message, McpHttpSession? activeSession)
    {
        if (activeSession is not null
            && McpClientNotifications.TryGetCancelledRequestId(
                message.Method!,
                message.Parameters,
                out var requestId))
        {
            activeSession.CancelRequest(requestId);
        }
    }

    private static bool RequiresEventStream(McpInboundMessage message, bool legacyElicitationSupported)
    {
        if (message.Kind != McpInboundKind.Request
            || !string.Equals(message.Method, "tools/call", StringComparison.Ordinal))
        {
            return false;
        }

        if (McpProgressReporter.TryGetProgressToken(message.Parameters, out var token) && token is not null)
        {
            return true;
        }

        return !message.Modern && legacyElicitationSupported;
    }

    private async Task HandleGetAsync(HttpContext context)
    {
        PruneExpiredSessions();

        if (!McpHttpAccept.AcceptsEventStream(context.Request.Headers.Accept))
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status406NotAcceptable,
                McpErrorCodes.InvalidRequest,
                "Accept must include text/event-stream.").ConfigureAwait(false);
            return;
        }

        McpHttpSession? session = null;

        if (context.Request.Headers.TryGetValue("Mcp-Session-Id", out var values))
        {
            if (!TryReadSessionId(values, out var sessionId))
            {
                await WriteErrorAsync(
                    context,
                    StatusCodes.Status400BadRequest,
                    McpErrorCodes.InvalidRequest,
                    "Mcp-Session-Id header must contain one non-empty session id.").ConfigureAwait(false);
                return;
            }

            if (!TryGetSession(sessionId!, out session))
            {
                await WriteErrorAsync(
                    context,
                    StatusCodes.Status404NotFound,
                    McpErrorCodes.InvalidRequest,
                    "Session not found.").ConfigureAwait(false);
                return;
            }
        }

        session?.Touch();
        using var linked = session is null
            ? CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted)
            : CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, session.TerminationToken);
        var channel = Channel.CreateUnbounded<JsonObject>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

        var added = false;
        var atCapacity = false;

        lock (_streamsGate)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                if (_streams.Count >= _maxEventStreams)
                {
                    atCapacity = true;
                }
                else
                {
                    _streams.Add(channel);
                    added = true;
                }
            }
        }

        if (!added)
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status503ServiceUnavailable,
                McpErrorCodes.InternalError,
                atCapacity ? "MCP event stream limit reached." : "The MCP endpoint is stopping.").ConfigureAwait(false);
            return;
        }

        session?.AddActiveStream();
        PrepareEventStream(context);

        try
        {
            await context.Response.Body.WriteAsync(McpSse.Comment("connected"), linked.Token).ConfigureAwait(false);
            await context.Response.Body.FlushAsync(linked.Token).ConfigureAwait(false);

            while (!linked.Token.IsCancellationRequested)
            {
                JsonObject notification;

                try
                {
                    notification = await channel.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ChannelClosedException)
                {
                    break;
                }

                if (!await McpSse.TryWriteEventAsync(
                    context.Response.Body,
                    notification,
                    linked.Token).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
        }
        finally
        {
            lock (_streamsGate)
            {
                _streams.Remove(channel);
            }

            session?.RemoveActiveStream();
            session?.Touch();
            channel.Writer.TryComplete();
        }
    }

    private async Task HandleDeleteAsync(HttpContext context)
    {
        PruneExpiredSessions();

        if (!context.Request.Headers.TryGetValue("Mcp-Session-Id", out var values)
            || !TryReadSessionId(values, out var sessionId))
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status400BadRequest,
                McpErrorCodes.InvalidRequest,
                "Mcp-Session-Id header must contain one non-empty session id.").ConfigureAwait(false);
            return;
        }

        McpHttpSession? session;

        lock (_sessionsGate)
        {
            if (!_sessions.TryGetValue(sessionId!, out session))
            {
                session = null;
            }
            else
            {
                _sessions.Remove(sessionId!);
            }
        }

        if (session is null)
        {
            await WriteErrorAsync(
                context,
                StatusCodes.Status404NotFound,
                McpErrorCodes.InvalidRequest,
                "Session not found.").ConfigureAwait(false);
            return;
        }

        session.Terminate();
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentLength = 0;
    }

    private async ValueTask<McpBodyReadResult> ReadBodyAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        if (context.Request.ContentLength is { } declaredLength && declaredLength > _bodyLimit)
        {
            return new McpBodyReadResult(McpBodyStatus.TooLarge, null);
        }

        var maxCapacity = Math.Min((long)_bodyLimit + 1, int.MaxValue);
        var initialCapacity = context.Request.ContentLength is { } contentLength && contentLength > 0
            ? contentLength
            : 16 * 1024;
        var capacity = (int)Math.Min(Math.Max(initialCapacity, 256), maxCapacity);
        var buffer = ArrayPool<byte>.Shared.Rent(capacity);
        var length = 0;

        try
        {
            while (true)
            {
                if (length == buffer.Length)
                {
                    var target = Math.Min((long)buffer.Length * 2, maxCapacity);

                    if (target <= buffer.Length)
                    {
                        return new McpBodyReadResult(McpBodyStatus.TooLarge, null);
                    }

                    var next = ArrayPool<byte>.Shared.Rent((int)target);
                    Buffer.BlockCopy(buffer, 0, next, 0, length);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = next;
                }

                var read = await context.Request.Body.ReadAsync(
                    buffer.AsMemory(length),
                    cancellationToken).ConfigureAwait(false);

                if (read == 0)
                {
                    break;
                }

                length += read;

                if (length > _bodyLimit)
                {
                    return new McpBodyReadResult(McpBodyStatus.TooLarge, null);
                }
            }

            try
            {
                var text = StrictUtf8.GetString(buffer, 0, length);
                return new McpBodyReadResult(McpBodyStatus.Ok, text);
            }
            catch (DecoderFallbackException)
            {
                return new McpBodyReadResult(McpBodyStatus.InvalidEncoding, null);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private bool TryGetSession(string sessionId, out McpHttpSession? session)
    {
        lock (_sessionsGate)
        {
            return _sessions.TryGetValue(sessionId, out session);
        }
    }

    private void PruneExpiredSessions()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        List<McpHttpSession>? expired = null;
        var now = DateTime.UtcNow;

        lock (_sessionsGate)
        {
            if (_sessions.Count == 0)
            {
                return;
            }

            foreach (var pair in _sessions.ToArray())
            {
                if (pair.Value.IsExpired(now, _sessionIdleTimeout))
                {
                    _sessions.Remove(pair.Key);
                    (expired ??= []).Add(pair.Value);
                }
            }
        }

        if (expired is not null)
        {
            foreach (var session in expired)
            {
                session.Terminate();
            }
        }
    }

    private static bool TryReadSessionId(StringValues values, out string? sessionId)
    {
        sessionId = null;

        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
        {
            return false;
        }

        sessionId = values[0]!.Trim();
        return true;
    }

    private static CancellationTokenSource CreateConnectionToken(HttpContext context, McpHttpSession? session)
        => session is null
            ? CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted)
            : CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, session.TerminationToken);

    private void OnCatalogChanged(object? sender, CatalogChangedEventArgs e)
    {
        _ = sender;
        _ = e;

        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var notification = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "notifications/tools/list_changed",
        };

        Channel<JsonObject>[] streams;

        lock (_streamsGate)
        {
            streams = _streams.ToArray();
        }

        foreach (var stream in streams)
        {
            stream.Writer.TryWrite((JsonObject)notification.DeepClone());
        }
    }

    private string NextServerRequestId()
        => "respect-http-" + Interlocked.Increment(ref _serverRequestCounter)
            .ToString(CultureInfo.InvariantCulture);

    private static string CreateSessionId()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    private static string[]? SnapshotList(
        IReadOnlyList<string>? values,
        string propertyName,
        bool trimTrailingSlash)
    {
        if (values is null)
        {
            return null;
        }

        var snapshot = new string[values.Count];

        for (var index = 0; index < values.Count; index++)
        {
            var value = values[index];

            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ArgumentException(
                    $"McpHttpOptions.{propertyName} must not contain null, empty, or whitespace entries.",
                    nameof(values));
            }

            value = value.Trim();

            if (trimTrailingSlash)
            {
                value = value.TrimEnd('/');
            }

            snapshot[index] = value;
        }

        return snapshot;
    }

    private static void PrepareEventStream(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.Headers["X-Accel-Buffering"] = "no";
    }

    private static void PrepareJsonResponse(HttpContext context, int statusCode)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
    }

    private static async Task WriteJsonAsync(HttpContext context, JsonNode node, int statusCode)
    {
        PrepareJsonResponse(context, statusCode);
        await McpResponseWire.WriteNodeAsync(
            context.Response.Body,
            node,
            default,
            default,
            context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task WriteJsonResponseAsync(
        HttpContext context,
        McpResponseMessage response,
        int statusCode)
    {
        PrepareJsonResponse(context, statusCode);
        await McpResponseWire.WriteAsync(
            context.Response.Body,
            response,
            default,
            default,
            context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task WriteJsonResponsesAsync(
        HttpContext context,
        IReadOnlyList<McpResponseMessage> responses,
        int statusCode)
    {
        PrepareJsonResponse(context, statusCode);
        await McpResponseWire.WriteBatchAsync(
            context.Response.Body,
            responses,
            default,
            default,
            context.RequestAborted).ConfigureAwait(false);
    }

    private static Task WriteErrorAsync(HttpContext context, int statusCode, int code, string message)
        => WriteJsonAsync(context, McpProtocolJson.Error(null, code, message), statusCode);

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

    private enum McpBodyStatus
    {
        Ok,
        TooLarge,
        InvalidEncoding,
    }

    private readonly record struct McpBodyReadResult(McpBodyStatus Status, string? Text);
}
