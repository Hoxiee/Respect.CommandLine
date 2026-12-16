using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Respect.CommandLine;
using Xunit;

namespace Respect.CommandLine.Mcp.AspNetCore.Tests;

public sealed class McpHttpTests
{
    private static StaticCommandLineApplication CreateApplication(List<string>? calls = null)
    {
        calls ??= [];

        return StaticCommandLineApplication.Create("acme", "1.0.0", "Acme HTTP test tools.")
            .Command(
                "acme.echo",
                command => command
                    .Summary("Echo a value.")
                    .ReadOnly()
                    .Argument("value", argument => argument.Required().Summary("Value to echo.")),
                context =>
                {
                    calls.Add("echo");
                    var value = context.Values.GetValue<string>("value");
                    context.Output.WriteLine(value);
                    context.Output.AddData("value", value);
                    return 0;
                })
            .Command(
                "acme.work",
                command => command
                    .Summary("Work with progress.")
                    .ReadOnly(),
                context =>
                {
                    context.Progress?.Report(1, 2, "half");
                    context.Progress?.Report(2, 2, "done");
                    context.Output.AddData("done", true);
                    return 0;
                })
            .Command(
                "acme.write",
                command => command
                    .Summary("Write a file.")
                    .Effects(CommandEffect.FileWrite)
                    .Option("path", option => option.Takes(ValueTypeRef.String).Required()),
                context =>
                {
                    calls.Add("write:" + context.Values.GetValue<string>("path"));
                    context.Output.AddData("written", true);
                    return 0;
                })
            .Build();
    }

    [Fact]
    public async Task LegacySessionInitializesListsAndCallsWithStructuredContent()
    {
        var calls = new List<string>();
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication(calls));
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var initializeResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Initialize()),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, initializeResponse.StatusCode);
        Assert.Equal("application/json", initializeResponse.Content.Headers.ContentType?.MediaType);

        var initialize = await McpHttpTestHost.ReadJsonAsync(initializeResponse, cancellationToken);
        Assert.Equal("2025-06-18", (string?)initialize["result"]!["protocolVersion"]);
        Assert.Equal("acme", (string?)initialize["result"]!["serverInfo"]!["name"]);
        var sessionId = McpHttpTestHost.GetSessionId(initializeResponse);
        Assert.False(string.IsNullOrWhiteSpace(sessionId));

        using var notificationResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Notification("notifications/initialized"), sessionId),
            cancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, notificationResponse.StatusCode);
        Assert.Equal(0, (await notificationResponse.Content.ReadAsStringAsync(cancellationToken)).Length);

        using var listResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Request(2, "tools/list"), sessionId),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var list = await McpHttpTestHost.ReadJsonAsync(listResponse, cancellationToken);
        Assert.Contains(
            list["result"]!["tools"]!.AsArray(),
            node => (string?)node!["name"] == "acme.echo");

        using var callResponse = await client.SendAsync(
            McpHttpTestHost.Post(
                McpHttpWire.Request(
                    3,
                    "tools/call",
                    """{"name":"acme.echo","arguments":{"value":"hello"}}"""),
                sessionId),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, callResponse.StatusCode);
        var call = await McpHttpTestHost.ReadJsonAsync(callResponse, cancellationToken);
        var result = call["result"]!.AsObject();
        Assert.False((bool?)result["isError"]);
        Assert.Equal("hello", (string?)result["structuredContent"]!["data"]!["value"]);
        Assert.Equal(["echo"], calls);
    }

    [Fact]
    public async Task LegacyRequestsRequireAKnownSessionAndDeleteTerminatesIt()
    {
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication());
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var initializeResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Initialize()),
            cancellationToken);
        var sessionId = McpHttpTestHost.GetSessionId(initializeResponse);
        Assert.NotNull(sessionId);

        using var missingHeaderResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Request(2, "tools/list")),
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, missingHeaderResponse.StatusCode);

        using var unknownSessionResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Request(2, "tools/list"), "missing-session"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknownSessionResponse.StatusCode);

        using var deleteWithoutHeader = await client.SendAsync(
            McpHttpTestHost.Delete(null),
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, deleteWithoutHeader.StatusCode);

        using var deleteResponse = await client.SendAsync(
            McpHttpTestHost.Delete(sessionId),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);

        using var afterDeleteResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Request(3, "tools/list"), sessionId),
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, afterDeleteResponse.StatusCode);

        using var deleteAgainResponse = await client.SendAsync(
            McpHttpTestHost.Delete(sessionId),
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, deleteAgainResponse.StatusCode);
    }

    [Fact]
    public async Task ModernStatelessRequestsAndBatchSkipSessions()
    {
        var calls = new List<string>();
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication(calls));
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var listResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(1, "tools/list")),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        Assert.Equal("application/json", listResponse.Content.Headers.ContentType?.MediaType);
        Assert.Null(McpHttpTestHost.GetSessionId(listResponse));

        var list = await McpHttpTestHost.ReadJsonAsync(listResponse, cancellationToken);
        Assert.Equal("complete", (string?)list["result"]!["resultType"]);
        Assert.Contains(
            list["result"]!["tools"]!.AsArray(),
            node => (string?)node!["name"] == "acme.echo");

        using var callResponse = await client.SendAsync(
            McpHttpTestHost.Post(
                McpHttpWire.ModernRequest(
                    2,
                    "tools/call",
                    """{"name":"acme.echo","arguments":{"value":"modern"}}""")),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, callResponse.StatusCode);
        Assert.Null(McpHttpTestHost.GetSessionId(callResponse));

        var call = await McpHttpTestHost.ReadJsonAsync(callResponse, cancellationToken);
        Assert.Equal("modern", (string?)call["result"]!["structuredContent"]!["data"]!["value"]);

        using var discoverResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(3, "server/discover")),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, discoverResponse.StatusCode);
        var discover = await McpHttpTestHost.ReadJsonAsync(discoverResponse, cancellationToken);
        Assert.Contains(
            discover["result"]!["supportedVersions"]!.AsArray(),
            node => (string?)node == "2026-07-28");

        var batchJson = McpHttpWire.Batch(
            McpHttpWire.ModernRequest(4, "tools/list"),
            McpHttpWire.ModernRequest(5, "tools/list"));
        using var batchResponse = await client.SendAsync(
            McpHttpTestHost.Post(batchJson),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, batchResponse.StatusCode);
        Assert.Null(McpHttpTestHost.GetSessionId(batchResponse));

        var batch = JsonNode.Parse(
            await batchResponse.Content.ReadAsStringAsync(cancellationToken))!.AsArray();
        var batchItems = batch.AsArray();
        Assert.Equal([4, 5], batchItems.Select(item => (int?)item!["id"]));
        Assert.All(batchItems, item => Assert.NotNull(item!["result"]!["tools"]));
        Assert.Equal(["echo"], calls);
    }

    [Fact]
    public async Task ProgressNotificationsStreamAsSseBeforeTheToolResponse()
    {
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication());
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var response = await client.SendAsync(
            McpHttpTestHost.Post(
                McpHttpWire.ModernRequest(
                    11,
                    "tools/call",
                    """{"name":"acme.work","arguments":{}}""",
                    """{"progressToken":"p-http"}""")),
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        var events = McpHttpTestHost.ParseSse(text);
        var notifications = events
            .Where(message => (string?)message["method"] == "notifications/progress")
            .ToList();
        Assert.Equal(2, notifications.Count);
        Assert.All(
            notifications,
            notification => Assert.Equal("p-http", (string?)notification["params"]!["progressToken"]));
        Assert.Equal(1.0, (double?)notifications[0]["params"]!["progress"]);
        Assert.Equal("half", (string?)notifications[0]["params"]!["message"]);
        Assert.Equal(2.0, (double?)notifications[1]["params"]!["progress"]);
        Assert.Equal("done", (string?)notifications[1]["params"]!["message"]);

        var finalIndex = events.FindIndex(message => (int?)message["id"] == 11);
        Assert.True(finalIndex > events.IndexOf(notifications[1]));
        Assert.True((bool?)events[finalIndex]["result"]!["structuredContent"]!["data"]!["done"]);
    }

    [Fact]
    public async Task DestructiveConfirmationStreamsElicitationOverLegacySessionSse()
    {
        var calls = new List<string>();
        var options = new McpHttpOptions
        {
            Mcp = new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    Confirmation = McpConfirmationPolicy.Destructive,
                },
            },
        };
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication(calls), options);
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var initializeResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Initialize(capabilitiesJson: """{"elicitation":{}}""")),
            cancellationToken);
        var sessionId = McpHttpTestHost.GetSessionId(initializeResponse);
        Assert.NotNull(sessionId);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        using var response = await client.SendAsync(
            McpHttpTestHost.Post(
                McpHttpWire.Request(
                    21,
                    "tools/call",
                    """{"name":"acme.write","arguments":{"path":"x.txt"}}"""),
                sessionId),
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var elicitation = await McpHttpTestHost.ReadSseEventAsync(reader, timeout.Token);
        Assert.NotNull(elicitation);
        Assert.Equal("2.0", (string?)elicitation!["jsonrpc"]);
        Assert.Equal("elicitation/create", (string?)elicitation["method"]);
        Assert.Equal("form", (string?)elicitation["params"]!["mode"]);
        var serverRequestId = elicitation["id"]!.DeepClone();

        var confirmationResponse = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = serverRequestId.DeepClone(),
            ["result"] = new JsonObject
            {
                ["action"] = "accept",
                ["content"] = new JsonObject { ["confirm"] = true },
            },
        };

        using var accepted = await client.SendAsync(
            McpHttpTestHost.Post(confirmationResponse.ToJsonString(), sessionId),
            timeout.Token);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        var finalResponse = await McpHttpTestHost.ReadSseEventAsync(reader, timeout.Token);
        Assert.NotNull(finalResponse);
        Assert.Equal(21, (int?)finalResponse!["id"]);
        var result = finalResponse["result"]!.AsObject();
        Assert.False((bool?)result["isError"]);
        Assert.True((bool?)result["structuredContent"]!["data"]!["written"]);
        Assert.Equal(["write:x.txt"], calls);
    }

    [Fact]
    public async Task OriginAndHostValidationRejectDnsRebinding()
    {
        await using var defaultHost = await McpHttpTestHost.StartAsync(CreateApplication());
        using var client = defaultHost.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var rejectedOrigin = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(1, "tools/list"), origin: "https://evil.example"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, rejectedOrigin.StatusCode);

        using var rejectedDefaultHost = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(6, "tools/list"), host: "evil.example"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, rejectedDefaultHost.StatusCode);

        using var loopbackHost = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(7, "tools/list"), host: "localhost:5080"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, loopbackHost.StatusCode);

        using var ipv6LoopbackHost = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(8, "tools/list"), host: "[::1]:5080"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, ipv6LoopbackHost.StatusCode);

        using var sameOrigin = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(2, "tools/list"), origin: defaultHost.Origin),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, sameOrigin.StatusCode);

        var strictOptions = new McpHttpOptions
        {
            AllowedOrigins = ["https://app.example"],
            AllowedHosts = ["allowed.example"],
        };
        await using var strictHost = await McpHttpTestHost.StartAsync(CreateApplication(), strictOptions);
        using var strictClient = strictHost.CreateClient();

        using var rejectedHost = await strictClient.SendAsync(
            McpHttpTestHost.Post(
                McpHttpWire.ModernRequest(3, "tools/list"),
                origin: "https://app.example",
                host: "evil.example"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, rejectedHost.StatusCode);

        using var rejectedStrictOrigin = await strictClient.SendAsync(
            McpHttpTestHost.Post(
                McpHttpWire.ModernRequest(4, "tools/list"),
                origin: "https://evil.example",
                host: "allowed.example"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, rejectedStrictOrigin.StatusCode);

        using var allowed = await strictClient.SendAsync(
            McpHttpTestHost.Post(
                McpHttpWire.ModernRequest(5, "tools/list"),
                origin: "https://app.example",
                host: "allowed.example"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        var wildcardOptions = new McpHttpOptions { AllowedHosts = ["*"] };
        await using var wildcardHost = await McpHttpTestHost.StartAsync(CreateApplication(), wildcardOptions);
        using var wildcardClient = wildcardHost.CreateClient();

        using var wildcardAllowed = await wildcardClient.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(9, "tools/list"), host: "hosted.example"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, wildcardAllowed.StatusCode);
    }

    [Fact]
    public async Task AuthorizationHookCanAllowOrDenyWithCustomStatus()
    {
        var options = new McpHttpOptions
        {
            AuthorizeAsync = (context, _) =>
            {
                var key = context.Request.Headers["X-Api-Key"].ToString();
                return ValueTask.FromResult(key switch
                {
                    "secret" => McpHttpAuthorizationResult.Allow,
                    "blocked" => McpHttpAuthorizationResult.Deny(403, "Blocked by policy."),
                    _ => McpHttpAuthorizationResult.Deny(401, "API key required."),
                });
            },
        };
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication(), options);
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        var missing = McpHttpTestHost.Post(McpHttpWire.ModernRequest(1, "tools/list"));
        using var missingResponse = await client.SendAsync(missing, cancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, missingResponse.StatusCode);
        var missingJson = await McpHttpTestHost.ReadJsonAsync(missingResponse, cancellationToken);
        Assert.Equal("API key required.", (string?)missingJson["error"]!["message"]);

        var blocked = McpHttpTestHost.Post(McpHttpWire.ModernRequest(2, "tools/list"));
        blocked.Headers.TryAddWithoutValidation("X-Api-Key", "blocked");
        using var blockedResponse = await client.SendAsync(blocked, cancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, blockedResponse.StatusCode);

        var allowed = McpHttpTestHost.Post(McpHttpWire.ModernRequest(3, "tools/list"));
        allowed.Headers.TryAddWithoutValidation("X-Api-Key", "secret");
        using var allowedResponse = await client.SendAsync(allowed, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, allowedResponse.StatusCode);
        var allowedJson = await McpHttpTestHost.ReadJsonAsync(allowedResponse, cancellationToken);
        Assert.NotNull(allowedJson["result"]!["tools"]);
    }

    [Fact]
    public async Task AcceptContentTypeMalformedJsonAndBodyLimitAreRejected()
    {
        var options = new McpHttpOptions { MaxRequestBodyBytes = 128 };
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication(), options);
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var missingEventStream = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(1, "tools/list"), accept: "application/json"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotAcceptable, missingEventStream.StatusCode);

        using var noAccept = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(2, "tools/list"), accept: null),
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotAcceptable, noAccept.StatusCode);

        using var wrongContentType = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(3, "tools/list"), contentType: "text/plain"),
            cancellationToken);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, wrongContentType.StatusCode);

        using var malformed = await client.SendAsync(
            McpHttpTestHost.Post("{", accept: McpHttpTestHost.AcceptBoth),
            cancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);

        var oversized = McpHttpWire.ModernRequest(4, "tools/list") + new string(' ', 256);
        using var tooLarge = await client.SendAsync(
            McpHttpTestHost.Post(oversized),
            cancellationToken);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
    }

    [Fact]
    public async Task GetStreamDeliversCatalogChangesAndValidatesSessionHeader()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.initial", "initial").Summary("Initial.").ToContribution("acme"));
        var application = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
        });
        application.Handlers.Add(new CommandId("acme.initial"), context => 0);

        await using var host = await McpHttpTestHost.StartAsync(application);
        using var client = host.CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        using var unknownSession = await client.SendAsync(
            McpHttpTestHost.Get(sessionId: "missing"),
            timeout.Token);
        Assert.Equal(HttpStatusCode.NotFound, unknownSession.StatusCode);

        using var badAccept = await client.SendAsync(
            McpHttpTestHost.Get(accept: "application/json"),
            timeout.Token);
        Assert.Equal(HttpStatusCode.NotAcceptable, badAccept.StatusCode);

        using var response = await client.SendAsync(
            McpHttpTestHost.Get(),
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        Assert.Equal(": connected", await reader.ReadLineAsync(timeout.Token));

        registry.Register(CommandBuilder.Create("acme.dynamic", "dynamic").Summary("Dynamic.").ToContribution("acme"));
        application.Handlers.Add(new CommandId("acme.dynamic"), context => 0);

        var changed = await McpHttpTestHost.ReadSseEventAsync(reader, timeout.Token);
        Assert.NotNull(changed);
        Assert.Equal("notifications/tools/list_changed", (string?)changed!["method"]);

        using var listResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(1, "tools/list")),
            timeout.Token);
        var list = await McpHttpTestHost.ReadJsonAsync(listResponse, timeout.Token);
        Assert.Contains(
            list["result"]!["tools"]!.AsArray(),
            node => (string?)node!["name"] == "acme.dynamic");
    }

    [Fact]
    public async Task ClientDisconnectCancelsRunningToolWithoutBreakingServer()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.wait",
                command => command.Summary("Wait forever."),
                async (context, token) =>
                {
                    started.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, token);
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled.TrySetResult();
                        throw;
                    }

                    return 0;
                })
            .Build();

        await using var host = await McpHttpTestHost.StartAsync(application);
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var initializeResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Initialize()),
            cancellationToken);
        var sessionId = McpHttpTestHost.GetSessionId(initializeResponse);
        Assert.NotNull(sessionId);

        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var request = McpHttpTestHost.Post(
            McpHttpWire.Request(31, "tools/call", """{"name":"acme.wait","arguments":{}}"""),
            sessionId);
        var sendTask = client.SendAsync(request, requestTimeout.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        requestTimeout.Cancel();

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        try
        {
            await sendTask;
        }
        catch (OperationCanceledException)
        {
        }
        catch (HttpRequestException)
        {
        }

        using var listResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(32, "tools/list")),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
    }

    [Fact]
    public async Task CancellationNotificationSuppressesResponseAndOtherRequestsContinue()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.wait",
                command => command.Summary("Wait forever.").ReadOnly(),
                async (context, token) =>
                {
                    started.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                    return 0;
                })
            .Command(
                "acme.echo",
                command => command.Summary("Echo.").ReadOnly(),
                context =>
                {
                    context.Output.AddData("ok", true);
                    return 0;
                })
            .Build();

        await using var host = await McpHttpTestHost.StartAsync(application);
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var initializeResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Initialize()),
            cancellationToken);
        var sessionId = McpHttpTestHost.GetSessionId(initializeResponse);
        Assert.NotNull(sessionId);

        using var callRequest = McpHttpTestHost.Post(
            McpHttpWire.Request(41, "tools/call", """{"name":"acme.wait","arguments":{}}"""),
            sessionId);
        var callTask = client.SendAsync(callRequest, cancellationToken);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        using var cancelResponse = await client.SendAsync(
            McpHttpTestHost.Post(
                McpHttpWire.Notification("notifications/cancelled", """{"requestId":41,"reason":"stop"}"""),
                sessionId),
            cancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, cancelResponse.StatusCode);

        using var cancelledResponse = await callTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, cancelledResponse.StatusCode);
        Assert.Equal(
            string.Empty,
            await cancelledResponse.Content.ReadAsStringAsync(cancellationToken));

        using var otherResponse = await client.SendAsync(
            McpHttpTestHost.Post(
                McpHttpWire.Request(42, "tools/call", """{"name":"acme.echo","arguments":{}}"""),
                sessionId),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, otherResponse.StatusCode);
        var other = await McpHttpTestHost.ReadJsonAsync(otherResponse, cancellationToken);
        Assert.True((bool?)other["result"]!["structuredContent"]!["data"]!["ok"]);
    }

    [Fact]
    public async Task LegacyInitializeAndDestructiveCallBatchStreamsElicitation()
    {
        var calls = new List<string>();
        var options = new McpHttpOptions
        {
            Mcp = new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    Confirmation = McpConfirmationPolicy.Destructive,
                },
            },
        };
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication(calls), options);
        using var client = host.CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        var batch = McpHttpWire.Batch(
            McpHttpWire.Initialize(capabilitiesJson: """{"elicitation":{}}"""),
            McpHttpWire.Request(
                22,
                "tools/call",
                """{"name":"acme.write","arguments":{"path":"batch.txt"}}"""));

        using var response = await client.SendAsync(
            McpHttpTestHost.Post(batch),
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        var sessionId = McpHttpTestHost.GetSessionId(response);
        Assert.NotNull(sessionId);

        using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var elicitationNode = await McpHttpTestHost.ReadSseNodeAsync(reader, timeout.Token);
        Assert.NotNull(elicitationNode);
        var elicitation = elicitationNode!.AsObject();
        Assert.Equal("elicitation/create", (string?)elicitation["method"]);
        var serverRequestId = elicitation["id"]!.DeepClone();

        var confirmation = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = serverRequestId.DeepClone(),
            ["result"] = new JsonObject
            {
                ["action"] = "accept",
                ["content"] = new JsonObject { ["confirm"] = true },
            },
        };

        using var accepted = await client.SendAsync(
            McpHttpTestHost.Post(confirmation.ToJsonString(), sessionId),
            timeout.Token);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        var finalNode = await McpHttpTestHost.ReadSseNodeAsync(reader, timeout.Token);
        Assert.NotNull(finalNode);
        var finalArray = Assert.IsType<JsonArray>(finalNode);
        Assert.Equal([1, 22], finalArray.Select(node => (int?)node!["id"]));

        var initialize = finalArray.Single(node => (int?)node!["id"] == 1)!.AsObject();
        Assert.Equal("2025-06-18", (string?)initialize["result"]!["protocolVersion"]);
        var call = finalArray.Single(node => (int?)node!["id"] == 22)!.AsObject();
        Assert.True((bool?)call["result"]!["structuredContent"]!["data"]!["written"]);
        Assert.Equal(["write:batch.txt"], calls);
    }

    [Fact]
    public async Task BatchProgressBeforeInitializeStillCarriesSessionHeader()
    {
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication());
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        var batch = McpHttpWire.Batch(
            McpHttpWire.ModernRequest(
                31,
                "tools/call",
                """{"name":"acme.work","arguments":{}}""",
                """{"progressToken":"p-batch"}"""),
            McpHttpWire.Initialize(32));

        using var response = await client.SendAsync(
            McpHttpTestHost.Post(batch),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        var sessionId = McpHttpTestHost.GetSessionId(response);
        Assert.False(string.IsNullOrWhiteSpace(sessionId));

        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        var events = McpHttpTestHost.ParseSseNodes(text);
        var progress = events
            .OfType<JsonObject>()
            .Where(node => (string?)node["method"] == "notifications/progress")
            .ToList();
        Assert.Equal(2, progress.Count);
        Assert.All(progress, node => Assert.Equal("p-batch", (string?)node["params"]!["progressToken"]));

        var finalArray = Assert.IsType<JsonArray>(events[^1]);
        Assert.Equal([31, 32], finalArray.Select(node => (int?)node!["id"]));
        Assert.True((bool?)finalArray[0]!["result"]!["structuredContent"]!["data"]!["done"]);
        Assert.Equal("2025-06-18", (string?)finalArray[1]!["result"]!["protocolVersion"]);

        using var listResponse = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Request(33, "tools/list"), sessionId),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
    }

    [Fact]
    public async Task UnexpectedHandlerExceptionsReturnGenericInternalError()
    {
        const string secret = "sensitive-internal-detail-9f3c";
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Configure(options => options with { RethrowHandlerExceptions = true })
            .Command(
                "acme.boom",
                command => command.Summary("Throw.").ReadOnly(),
                context => ThrowSecret())
            .Build();

        await using var host = await McpHttpTestHost.StartAsync(application);
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var response = await client.SendAsync(
            McpHttpTestHost.Post(
                McpHttpWire.ModernRequest(
                    51,
                    "tools/call",
                    """{"name":"acme.boom","arguments":{}}""")),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        var json = JsonNode.Parse(text)!.AsObject();
        Assert.Equal(-32603, (int?)json["error"]!["code"]);
        Assert.Equal("Internal error.", (string?)json["error"]!["message"]);

        static int ThrowSecret() => throw new InvalidOperationException(secret);
    }

    [Fact]
    public async Task SessionCapRejectsNewInitializes()
    {
        var options = new McpHttpOptions { MaxSessions = 1 };
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication(), options);
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var first = await client.SendAsync(McpHttpTestHost.Post(McpHttpWire.Initialize()), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var sessionId = McpHttpTestHost.GetSessionId(first);
        Assert.NotNull(sessionId);

        using var rejected = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Initialize()),
            cancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
        Assert.Null(McpHttpTestHost.GetSessionId(rejected));

        using var modern = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.ModernRequest(1, "tools/list")),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, modern.StatusCode);

        using var deleted = await client.SendAsync(
            McpHttpTestHost.Delete(sessionId),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        using var replacement = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Initialize()),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, replacement.StatusCode);
        Assert.NotNull(McpHttpTestHost.GetSessionId(replacement));
    }

    [Fact]
    public async Task IdleSessionsAreEvictedOpportunistically()
    {
        var options = new McpHttpOptions
        {
            MaxSessions = 1,
            SessionIdleTimeout = TimeSpan.FromMilliseconds(200),
        };
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication(), options);
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;

        using var first = await client.SendAsync(McpHttpTestHost.Post(McpHttpWire.Initialize()), cancellationToken);
        var firstSession = McpHttpTestHost.GetSessionId(first);
        Assert.NotNull(firstSession);

        await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);

        using var second = await client.SendAsync(McpHttpTestHost.Post(McpHttpWire.Initialize()), cancellationToken);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondSession = McpHttpTestHost.GetSessionId(second);
        Assert.NotNull(secondSession);

        using var stale = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Request(1, "tools/list"), firstSession),
            cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, stale.StatusCode);

        using var current = await client.SendAsync(
            McpHttpTestHost.Post(McpHttpWire.Request(2, "tools/list"), secondSession),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
    }

    [Fact]
    public async Task EventStreamCapRejectsAdditionalStreamsUntilDisconnect()
    {
        var options = new McpHttpOptions { MaxEventStreams = 1 };
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication(), options);
        using var client = host.CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        var firstResponse = await client.SendAsync(
            McpHttpTestHost.Get(),
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal("text/event-stream", firstResponse.Content.Headers.ContentType?.MediaType);

        var firstStream = await firstResponse.Content.ReadAsStreamAsync(timeout.Token);
        var firstReader = new StreamReader(firstStream, Encoding.UTF8);
        Assert.Equal(": connected", await firstReader.ReadLineAsync(timeout.Token));

        using var secondResponse = await client.SendAsync(
            McpHttpTestHost.Get(),
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, secondResponse.StatusCode);

        firstReader.Dispose();
        firstStream.Dispose();
        firstResponse.Dispose();

        HttpResponseMessage? replacement = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);

        while (DateTime.UtcNow < deadline)
        {
            var candidate = await client.SendAsync(
                McpHttpTestHost.Get(),
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token);

            if (candidate.StatusCode == HttpStatusCode.OK)
            {
                replacement = candidate;
                break;
            }

            candidate.Dispose();
            await Task.Delay(25, timeout.Token);
        }

        Assert.NotNull(replacement);

        using (replacement)
        {
            Assert.Equal("text/event-stream", replacement!.Content.Headers.ContentType?.MediaType);
            var replacementStream = await replacement.Content.ReadAsStreamAsync(timeout.Token);
            using var replacementReader = new StreamReader(replacementStream, Encoding.UTF8);
            Assert.Equal(": connected", await replacementReader.ReadLineAsync(timeout.Token));
        }
    }

    [Fact]
    public async Task ConcurrentModernToolsListRequestsUseCachedResponsesSafely()
    {
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication());
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;
        var tasks = Enumerable.Range(1, 12).Select(async id =>
        {
            using var response = await client.SendAsync(
                McpHttpTestHost.Post(McpHttpWire.ModernRequest(id, "tools/list")),
                cancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var json = await McpHttpTestHost.ReadJsonAsync(response, cancellationToken);
            return (ExpectedId: id, Json: json);
        }).ToArray();

        var results = await Task.WhenAll(tasks);

        foreach (var (expectedId, json) in results)
        {
            Assert.Equal(expectedId, (int?)json["id"]);
            var result = json["result"]!.AsObject();
            Assert.Equal("complete", (string?)result["resultType"]);
            Assert.Equal("public", (string?)result["cacheScope"]);
            Assert.Contains(
                result["tools"]!.AsArray(),
                node => (string?)node!["name"] == "acme.echo");
        }
    }

    [Fact]
    public async Task BatchWithProgressStreamsCachedToolsListResponseOverSse()
    {
        await using var host = await McpHttpTestHost.StartAsync(CreateApplication());
        using var client = host.CreateClient();
        var cancellationToken = TestContext.Current.CancellationToken;
        var batch = McpHttpWire.Batch(
            McpHttpWire.ModernRequest(
                1,
                "tools/call",
                """{"name":"acme.echo","arguments":{"value":"sse"}}""",
                """{"progressToken":"p-sse"}"""),
            McpHttpWire.ModernRequest(2, "tools/list"));

        using var response = await client.SendAsync(
            McpHttpTestHost.Post(batch),
            cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        var events = McpHttpTestHost.ParseSseNodes(text);
        var responses = Assert.Single(events.OfType<JsonArray>())
            .Select(node => node!.AsObject())
            .ToArray();
        Assert.Equal([1, 2], responses.Select(item => (int?)item["id"]));

        var call = responses.Single(item => (int?)item["id"] == 1);
        Assert.Equal("sse", (string?)call["result"]!["structuredContent"]!["data"]!["value"]);

        var list = responses.Single(item => (int?)item["id"] == 2);
        Assert.Equal("complete", (string?)list["result"]!["resultType"]);
        Assert.Contains(
            list["result"]!["tools"]!.AsArray(),
            node => (string?)node!["name"] == "acme.echo");
    }
}
