using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Mcp.Tests;

public sealed class McpSecurityTests
{
    private const string ElicitationCapabilities = """{"elicitation":{}}""";

    private static StaticCommandLineApplication CreateApp(List<string>? calls = null)
    {
        calls ??= [];

        return StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.read",
                command => command
                    .Summary("Read data.")
                    .ReadOnly()
                    .Effects(CommandEffect.FileRead),
                context =>
                {
                    calls.Add("read");
                    context.Output.AddData("read", true);
                    return 0;
                })
            .Command(
                "acme.write",
                command => command
                    .Summary("Write a file.")
                    .Effects(CommandEffect.FileWrite)
                    .Option("path", option => option
                        .Takes(ValueTypeRef.String)
                        .Required())
                    .Option("token", option => option
                        .Takes(ValueTypeRef.String)
                        .Secret())
                    .AllowUnmatchedTokens(),
                context =>
                {
                    calls.Add("write");
                    context.Output.AddData("written", true);
                    return 0;
                })
            .Command(
                "acme.delete",
                command => command
                    .Summary("Delete data.")
                    .Effects(CommandEffect.FileDelete),
                context =>
                {
                    calls.Add("delete");
                    return 0;
                })
            .Command(
                "acme.process",
                command => command
                    .Summary("Run a process.")
                    .Effects(CommandEffect.Process),
                context =>
                {
                    calls.Add("process");
                    return 0;
                })
            .Command(
                "acme.echo",
                command => command
                    .Summary("Echo a value.")
                    .Option("secret", option => option
                        .Takes(ValueTypeRef.String)
                        .Secret())
                    .Argument("value", argument => argument.Required()),
                context =>
                {
                    calls.Add("echo");
                    return 0;
                })
            .Build();
    }

    private static JsonObject ResultOf(JsonObject response)
        => response["result"]!.AsObject();

    private static JsonObject EnvelopeOf(JsonObject response)
        => ResultOf(response)["structuredContent"]!.AsObject();

    private static string FirstDiagnosticCode(JsonObject response)
        => (string?)EnvelopeOf(response)["diagnostics"]![0]!["code"] ?? string.Empty;

    private static List<JsonObject> ReadAudit(MemoryStream stream)
    {
        var text = Encoding.UTF8.GetString(stream.ToArray());
        var events = new List<JsonObject>();

        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            events.Add(JsonNode.Parse(line)!.AsObject());
        }

        return events;
    }

    private static JsonObject FirstAuditEvent(MemoryStream stream, string kind)
        => ReadAudit(stream).First(item => (string?)item["kind"] == kind);

    private static bool HasId(JsonObject message, int id)
        => message["id"] is { } node
            && node.GetValueKind() == JsonValueKind.Number
            && (int?)node == id;

    private static async Task<JsonObject> CallModernAsync(
        McpServer server,
        int id,
        string toolName,
        string argumentsJson,
        string? clientCapabilitiesJson = null)
    {
        var parameters = "{\"name\":\"" + toolName + "\",\"arguments\":" + argumentsJson + "}";
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(id, "tools/call", parameters, clientCapabilitiesJson));

        return McpTestWire.ById(messages, id);
    }

    [Fact]
    public async Task AllowlistAndDenylistControlDiscoveryResourcesAndCalls()
    {
        var calls = new List<string>();
        using var audit = new MemoryStream();
        var server = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    AllowedTools = ["acme.*"],
                    DeniedTools = ["acme.delete"],
                    Confirmation = McpConfirmationPolicy.None,
                    AuditSink = new McpJsonLinesAuditSink(audit),
                },
            });

        var manifest = await server.DescribeAsync(TestContext.Current.CancellationToken);
        var listed = manifest["tools"]!.AsArray().Select(node => (string?)node!["name"]).ToArray();
        Assert.Contains("acme.read", listed);
        Assert.Contains("acme.write", listed);
        Assert.DoesNotContain("acme.delete", listed);

        var denied = await CallModernAsync(server, 1, "acme.delete", "{}");
        Assert.True((bool?)ResultOf(denied)["isError"]);
        Assert.Equal(McpDiagnosticCodes.PolicyDenied, FirstDiagnosticCode(denied));
        Assert.Contains("acme.delete", (string?)EnvelopeOf(denied)["diagnostics"]![0]!["message"], StringComparison.Ordinal);
        Assert.Empty(calls);

        var allowed = await CallModernAsync(server, 2, "acme.read", "{}");
        Assert.False((bool?)ResultOf(allowed)["isError"]);
        Assert.Equal(["read"], calls);

        var (_, _, resourceMessages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(3, "resources/read", """{"uri":"respect://commands/acme.delete"}"""),
            McpTestWire.ModernRequest(4, "resources/read", """{"uri":"respect://commands/acme.read"}"""));

        Assert.Equal(-32602, (int?)resourceMessages[0]["error"]!["code"]);
        Assert.NotNull(resourceMessages[1]["result"]!["contents"]);

        var auditEvents = ReadAudit(audit);
        var deniedEvent = auditEvents.Single(item => (string?)item["kind"] == "ToolCallDenied" && (string?)item["toolName"] == "acme.delete");
        Assert.Equal("RCL4001", (string?)deniedEvent["diagnosticCode"]);
        Assert.Contains("denied by pattern", (string?)deniedEvent["reason"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyAllowlistDeniesEveryTool()
    {
        var calls = new List<string>();
        var server = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    AllowedTools = [],
                    Confirmation = McpConfirmationPolicy.None,
                },
            });

        var manifest = await server.DescribeAsync(TestContext.Current.CancellationToken);
        Assert.Empty(manifest["tools"]!.AsArray());

        var denied = await CallModernAsync(server, 1, "acme.read", "{}");
        Assert.True((bool?)ResultOf(denied)["isError"]);
        Assert.Equal(McpDiagnosticCodes.PolicyDenied, FirstDiagnosticCode(denied));
        Assert.Contains("not in the allowlist", (string?)EnvelopeOf(denied)["diagnostics"]![0]!["message"], StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task DenylistWinsOverAnAllowlist()
    {
        var calls = new List<string>();
        var server = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    AllowedTools = ["acme.*"],
                    DeniedTools = ["acme.rea?"],
                    Confirmation = McpConfirmationPolicy.None,
                },
            });

        var denied = await CallModernAsync(server, 1, "acme.read", "{}");

        Assert.True((bool?)ResultOf(denied)["isError"]);
        Assert.Contains("denied by pattern 'acme.rea?'", (string?)EnvelopeOf(denied)["diagnostics"]![0]!["message"], StringComparison.Ordinal);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task ReadOnlyModeExposesAndAllowsOnlyDeclaredReadOnlyTools()
    {
        var calls = new List<string>();
        using var audit = new MemoryStream();
        var server = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    ReadOnlyMode = true,
                    Confirmation = McpConfirmationPolicy.None,
                    AuditSink = new McpJsonLinesAuditSink(audit),
                },
            });

        var manifest = await server.DescribeAsync(TestContext.Current.CancellationToken);
        var listed = manifest["tools"]!.AsArray().Select(node => (string?)node!["name"]).ToArray();
        Assert.Equal(["acme.read"], listed);

        var read = await CallModernAsync(server, 1, "acme.read", "{}");
        Assert.False((bool?)ResultOf(read)["isError"]);
        Assert.Equal(["read"], calls);

        var write = await CallModernAsync(server, 2, "acme.write", """{"path":"out.txt"}""");
        Assert.True((bool?)ResultOf(write)["isError"]);
        Assert.Equal(McpDiagnosticCodes.PolicyDenied, FirstDiagnosticCode(write));
        Assert.Contains("read-only mode", (string?)EnvelopeOf(write)["diagnostics"]![0]!["message"], StringComparison.Ordinal);
        Assert.Equal(["read"], calls);

        var (_, _, resourceMessages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(3, "resources/read", """{"uri":"respect://commands/acme.write"}"""));

        Assert.Equal(-32602, (int?)resourceMessages[0]["error"]!["code"]);
        Assert.Contains(ReadAudit(audit), item => (string?)item["kind"] == "ToolCallDenied" && (string?)item["toolName"] == "acme.write");
    }

    [Fact]
    public async Task HostConfirmationApprovesAndAuditsRedactedArguments()
    {
        var calls = new List<string>();
        using var audit = new MemoryStream();
        McpConfirmationRequest? seen = null;

        var server = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    ConfirmationHandler = (request, _) =>
                    {
                        seen = request;
                        return ValueTask.FromResult(McpConfirmationDecision.Allow);
                    },
                    AuditSink = new McpJsonLinesAuditSink(audit),
                },
            });

        var response = await CallModernAsync(
            server,
            1,
            "acme.write",
            """{"path":"out.txt","token":"super-secret","passthrough":["--raw-secret"]}""");

        Assert.False((bool?)ResultOf(response)["isError"]);
        Assert.Equal(["write"], calls);
        Assert.NotNull(seen);
        Assert.Equal("acme.write", seen!.ToolName);
        Assert.Equal("acme.write", seen.CommandId.Value);
        Assert.True(seen.Destructive);
        Assert.True((seen.Effects & CommandEffect.FileWrite) != 0);
        Assert.Equal("out.txt", (string?)seen.Arguments["path"]);
        Assert.Equal(Redaction.Marker, (string?)seen.Arguments["token"]);
        Assert.Equal(Redaction.Marker, (string?)seen.Arguments["passthrough"]);

        var events = ReadAudit(audit);
        var kinds = events.Select(item => (string?)item["kind"]).ToArray();
        Assert.Equal(["ConfirmationRequested", "ConfirmationApproved", "ToolCallCompleted"], kinds);

        var completed = events[2];
        Assert.Equal("acme.write", (string?)completed["commandId"]);
        Assert.Equal(0, (int?)completed["exitCode"]);
        Assert.True((bool?)completed["success"]);
        Assert.NotNull(completed["durationMs"]);
        Assert.Equal(Redaction.Marker, (string?)completed["arguments"]!["token"]);
        Assert.Equal(Redaction.Marker, (string?)completed["arguments"]!["passthrough"]);
        Assert.DoesNotContain("super-secret", Encoding.UTF8.GetString(audit.ToArray()), StringComparison.Ordinal);
        Assert.DoesNotContain("--raw-secret", Encoding.UTF8.GetString(audit.ToArray()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostConfirmationDeniesFailsAndTimesOutWithoutRunningTheHandler()
    {
        var calls = new List<string>();

        var deniedServer = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    ConfirmationHandler = (_, _) => ValueTask.FromResult(McpConfirmationDecision.Deny),
                },
            });
        var denied = await CallModernAsync(deniedServer, 1, "acme.write", """{"path":"out.txt"}""");
        Assert.True((bool?)ResultOf(denied)["isError"]);
        Assert.Equal(McpDiagnosticCodes.ConfirmationDenied, FirstDiagnosticCode(denied));
        Assert.Empty(calls);

        var failingServer = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    ConfirmationHandler = (_, _) => throw new InvalidOperationException("confirmation broke"),
                },
            });
        var failed = await CallModernAsync(failingServer, 1, "acme.write", """{"path":"out.txt"}""");
        Assert.True((bool?)ResultOf(failed)["isError"]);
        Assert.Equal(McpDiagnosticCodes.ConfirmationRequired, FirstDiagnosticCode(failed));
        Assert.Contains("confirmation broke", (string?)EnvelopeOf(failed)["diagnostics"]![0]!["message"], StringComparison.Ordinal);
        Assert.Empty(calls);

        var timeoutServer = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    ConfirmationTimeout = TimeSpan.FromMilliseconds(50),
                    ConfirmationHandler = async (_, cancellationToken) =>
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                        return McpConfirmationDecision.Allow;
                    },
                },
            });
        var timedOut = await CallModernAsync(timeoutServer, 1, "acme.write", """{"path":"out.txt"}""");
        Assert.True((bool?)ResultOf(timedOut)["isError"]);
        Assert.Equal(McpDiagnosticCodes.ConfirmationExpired, FirstDiagnosticCode(timedOut));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task ConfirmationPolicyAppliesToNonReadOnlyAndNoneOptsOut()
    {
        var calls = new List<string>();
        var allServer = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    Confirmation = McpConfirmationPolicy.AllNonReadOnly,
                    ConfirmationHandler = (_, _) => ValueTask.FromResult(McpConfirmationDecision.Allow),
                },
            });

        var echo = await CallModernAsync(allServer, 1, "acme.echo", """{"value":"hi"}""");
        Assert.False((bool?)ResultOf(echo)["isError"]);
        Assert.Equal(["echo"], calls);

        var read = await CallModernAsync(allServer, 2, "acme.read", "{}");
        Assert.False((bool?)ResultOf(read)["isError"]);

        var noneServer = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    Confirmation = McpConfirmationPolicy.None,
                },
            });
        var write = await CallModernAsync(noneServer, 3, "acme.write", """{"path":"out.txt"}""");
        Assert.False((bool?)ResultOf(write)["isError"]);
        Assert.Contains("write", calls);
    }

    [Fact]
    public async Task ModernElicitationIssuesSignedStateAndExecutesOnlyAfterAcceptedRetry()
    {
        var calls = new List<string>();
        using var audit = new MemoryStream();
        var server = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    AuditSink = new McpJsonLinesAuditSink(audit),
                },
            });

        var first = await CallModernAsync(
            server,
            1,
            "acme.write",
            """{"path":"out.txt","token":"hidden"}""",
            ElicitationCapabilities);

        var challenge = ResultOf(first);
        Assert.Equal("input_required", (string?)challenge["resultType"]);
        Assert.Null(challenge["isError"]);
        Assert.Empty(calls);

        var inputRequests = challenge["inputRequests"]!.AsObject();
        var confirmation = inputRequests["confirm"]!.AsObject();
        Assert.Equal("elicitation/create", (string?)confirmation["method"]);
        var elicitationParams = confirmation["params"]!.AsObject();
        Assert.Equal("form", (string?)elicitationParams["mode"]);
        Assert.Contains("acme.write", (string?)elicitationParams["message"], StringComparison.Ordinal);
        Assert.DoesNotContain("hidden", (string?)elicitationParams["message"], StringComparison.Ordinal);
        Assert.Equal("boolean", (string?)elicitationParams["requestedSchema"]!["properties"]!["confirm"]!["type"]);
        var requestState = (string?)challenge["requestState"];
        Assert.False(string.IsNullOrEmpty(requestState));
        Assert.Equal("acme", (string?)challenge["_meta"]!["io.modelcontextprotocol/serverInfo"]!["name"]);
        Assert.Equal(["ConfirmationRequested"], ReadAudit(audit).Select(item => (string?)item["kind"]));

        var retryParameters = new JsonObject
        {
            ["name"] = "acme.write",
            ["arguments"] = new JsonObject
            {
                ["path"] = "out.txt",
                ["token"] = "hidden",
            },
            ["requestState"] = requestState,
            ["inputResponses"] = new JsonObject
            {
                ["confirm"] = new JsonObject
                {
                    ["action"] = "accept",
                    ["content"] = new JsonObject { ["confirm"] = true },
                },
            },
        };

        var (_, _, retryMessages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(2, "tools/call", retryParameters.ToJsonString(), ElicitationCapabilities));

        var approved = McpTestWire.ById(retryMessages, 2);
        Assert.False((bool?)ResultOf(approved)["isError"]);
        Assert.Equal(["write"], calls);

        var eventKinds = ReadAudit(audit).Select(item => (string?)item["kind"]).ToArray();
        Assert.Equal(["ConfirmationRequested", "ConfirmationApproved", "ToolCallCompleted"], eventKinds);

        var replayParameters = (JsonObject)retryParameters.DeepClone();
        var (_, _, replayMessages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(3, "tools/call", replayParameters.ToJsonString(), ElicitationCapabilities));

        var replayed = McpTestWire.ById(replayMessages, 3);
        Assert.True((bool?)ResultOf(replayed)["isError"]);
        Assert.Equal(McpDiagnosticCodes.ConfirmationDenied, FirstDiagnosticCode(replayed));
        Assert.Contains("already been used", (string?)EnvelopeOf(replayed)["diagnostics"]![0]!["message"], StringComparison.Ordinal);
        Assert.Equal(["write"], calls);
        Assert.Equal("ConfirmationDenied", (string?)ReadAudit(audit).Last()["kind"]);
    }

    [Fact]
    public async Task ModernConfirmationRejectsTamperingChangedArgumentsDeclineAndExpiredState()
    {
        var calls = new List<string>();
        var server = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions(),
            });

        var challenge = await CallModernAsync(server, 1, "acme.write", """{"path":"out.txt"}""", ElicitationCapabilities);
        var state = (string?)ResultOf(challenge)["requestState"];
        Assert.NotNull(state);

        var tampered = await RetryModernAsync(
            server,
            2,
            "acme.write",
            """{"path":"out.txt"}""",
            "tampered" + state!,
            "accept",
            true,
            ElicitationCapabilities);
        Assert.True((bool?)ResultOf(tampered)["isError"]);
        Assert.Equal(McpDiagnosticCodes.ConfirmationDenied, FirstDiagnosticCode(tampered));

        var changedArguments = await RetryModernAsync(
            server,
            3,
            "acme.write",
            """{"path":"other.txt"}""",
            state!,
            "accept",
            true,
            ElicitationCapabilities);
        Assert.True((bool?)ResultOf(changedArguments)["isError"]);
        Assert.Equal(McpDiagnosticCodes.ConfirmationDenied, FirstDiagnosticCode(changedArguments));

        var declined = await RetryModernAsync(
            server,
            4,
            "acme.write",
            """{"path":"out.txt"}""",
            state!,
            "decline",
            false,
            ElicitationCapabilities);
        Assert.True((bool?)ResultOf(declined)["isError"]);
        Assert.Equal(McpDiagnosticCodes.ConfirmationDenied, FirstDiagnosticCode(declined));

        var notConfirmedChallenge = await CallModernAsync(
            server,
            5,
            "acme.write",
            """{"path":"out.txt"}""",
            ElicitationCapabilities);
        var notConfirmedState = (string?)ResultOf(notConfirmedChallenge)["requestState"];
        var notConfirmed = await RetryModernAsync(
            server,
            6,
            "acme.write",
            """{"path":"out.txt"}""",
            notConfirmedState!,
            "accept",
            false,
            ElicitationCapabilities);
        Assert.True((bool?)ResultOf(notConfirmed)["isError"]);
        Assert.Equal(McpDiagnosticCodes.ConfirmationDenied, FirstDiagnosticCode(notConfirmed));
        Assert.Empty(calls);

        var shortLived = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    ConfirmationTimeout = TimeSpan.FromMilliseconds(100),
                },
            });
        var expiringChallenge = await CallModernAsync(shortLived, 1, "acme.write", """{"path":"out.txt"}""", ElicitationCapabilities);
        var expiringState = (string?)ResultOf(expiringChallenge)["requestState"];
        await Task.Delay(250, TestContext.Current.CancellationToken);

        var expired = await RetryModernAsync(
            shortLived,
            2,
            "acme.write",
            """{"path":"out.txt"}""",
            expiringState!,
            "accept",
            true,
            ElicitationCapabilities);
        Assert.True((bool?)ResultOf(expired)["isError"]);
        Assert.Equal(McpDiagnosticCodes.ConfirmationExpired, FirstDiagnosticCode(expired));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task DestructiveToolWithoutConfirmationMechanismFailsClosed()
    {
        var calls = new List<string>();
        using var audit = new MemoryStream();
        var server = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    AuditSink = new McpJsonLinesAuditSink(audit),
                },
            });

        var response = await CallModernAsync(server, 1, "acme.write", """{"path":"out.txt"}""");

        Assert.True((bool?)ResultOf(response)["isError"]);
        Assert.Equal(McpDiagnosticCodes.ConfirmationRequired, FirstDiagnosticCode(response));
        Assert.Empty(calls);
        Assert.Contains("elicitation", (string?)EnvelopeOf(response)["diagnostics"]![0]!["message"], StringComparison.Ordinal);
        Assert.Contains(ReadAudit(audit), item => (string?)item["kind"] == "ConfirmationDenied" && (string?)item["diagnosticCode"] == "RCL4002");
    }

    [Fact]
    public async Task LegacyElicitationConfirmsAndDeclinesThroughServerInitiatedRequest()
    {
        var calls = new List<string>();
        var server = McpServer.Create(CreateApp(calls));
        using var input = new AppendableInputStream();
        using var output = new ObservableOutputStream();
        using var runnerCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var runner = server.RunAsync(input, output, runnerCts.Token).AsTask();

        input.AppendLine(McpTestWire.Request(
            1,
            "initialize",
            """{"protocolVersion":"2025-11-25","capabilities":{"elicitation":{}},"clientInfo":{"name":"tests","version":"1.0"}}"""));
        input.AppendLine(McpTestWire.Request(
            2,
            "tools/call",
            """{"name":"acme.write","arguments":{"path":"out.txt","token":"hidden"}}"""));

        var elicitation = await output.WaitForMessageAsync(
            message => (string?)message["method"] == "elicitation/create",
            TestContext.Current.CancellationToken);

        Assert.Matches(@"^respect-\d+$", (string?)elicitation["id"]);
        var parameters = elicitation["params"]!.AsObject();
        Assert.Equal("form", (string?)parameters["mode"]);
        Assert.Contains("acme.write", (string?)parameters["message"], StringComparison.Ordinal);
        Assert.DoesNotContain("hidden", (string?)parameters["message"], StringComparison.Ordinal);
        Assert.Equal("boolean", (string?)parameters["requestedSchema"]!["properties"]!["confirm"]!["type"]);
        Assert.Empty(calls);

        var approve = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = elicitation["id"]!.DeepClone(),
            ["result"] = new JsonObject
            {
                ["action"] = "accept",
                ["content"] = new JsonObject { ["confirm"] = true },
            },
        };
        input.AppendLine(approve.ToJsonString());

        var toolResponse = await output.WaitForMessageAsync(
            message => HasId(message, 2),
            TestContext.Current.CancellationToken);
        Assert.False((bool?)ResultOf(toolResponse)["isError"]);
        Assert.Equal(["write"], calls);

        input.CompleteInput();
        Assert.Equal(0, await runner.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task LegacyElicitationDeclineAndMissingCapabilityFailClosed()
    {
        var calls = new List<string>();
        var server = McpServer.Create(CreateApp(calls));
        using var input = new AppendableInputStream();
        using var output = new ObservableOutputStream();
        using var runnerCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var runner = server.RunAsync(input, output, runnerCts.Token).AsTask();

        input.AppendLine(McpTestWire.Request(
            1,
            "initialize",
            """{"protocolVersion":"2025-11-25","capabilities":{"elicitation":{}},"clientInfo":{"name":"tests","version":"1.0"}}"""));
        input.AppendLine(McpTestWire.Request(
            2,
            "tools/call",
            """{"name":"acme.write","arguments":{"path":"out.txt"}}"""));

        var elicitation = await output.WaitForMessageAsync(
            message => (string?)message["method"] == "elicitation/create",
            TestContext.Current.CancellationToken);

        var decline = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = elicitation["id"]!.DeepClone(),
            ["result"] = new JsonObject { ["action"] = "decline" },
        };
        input.AppendLine(decline.ToJsonString());

        var toolResponse = await output.WaitForMessageAsync(
            message => HasId(message, 2),
            TestContext.Current.CancellationToken);
        Assert.True((bool?)ResultOf(toolResponse)["isError"]);
        Assert.Equal(McpDiagnosticCodes.ConfirmationDenied, FirstDiagnosticCode(toolResponse));
        Assert.Empty(calls);

        input.CompleteInput();
        Assert.Equal(0, await runner.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        var legacyServer = McpServer.Create(CreateApp(calls));
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            legacyServer,
            McpTestWire.Request(
                1,
                "initialize",
                """{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}"""),
            McpTestWire.Request(
                2,
                "tools/call",
                """{"name":"acme.write","arguments":{"path":"out.txt"}}"""));

        var unavailable = McpTestWire.ById(messages, 2);
        Assert.True((bool?)ResultOf(unavailable)["isError"]);
        Assert.Equal(McpDiagnosticCodes.ConfirmationRequired, FirstDiagnosticCode(unavailable));
        Assert.Empty(calls);
    }

    [Fact]
    public async Task LegacyElicitationTimeoutFailsClosed()
    {
        var calls = new List<string>();
        var server = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    ConfirmationTimeout = TimeSpan.FromMilliseconds(50),
                },
            });
        using var input = new AppendableInputStream();
        using var output = new ObservableOutputStream();
        using var runnerCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var runner = server.RunAsync(input, output, runnerCts.Token).AsTask();

        input.AppendLine(McpTestWire.Request(
            1,
            "initialize",
            """{"protocolVersion":"2025-11-25","capabilities":{"elicitation":{}},"clientInfo":{"name":"tests","version":"1.0"}}"""));
        input.AppendLine(McpTestWire.Request(
            2,
            "tools/call",
            """{"name":"acme.write","arguments":{"path":"out.txt"}}"""));

        await output.WaitForMessageAsync(
            message => (string?)message["method"] == "elicitation/create",
            TestContext.Current.CancellationToken);

        var toolResponse = await output.WaitForMessageAsync(
            message => HasId(message, 2),
            TestContext.Current.CancellationToken);

        Assert.True((bool?)ResultOf(toolResponse)["isError"]);
        Assert.Equal(McpDiagnosticCodes.ConfirmationExpired, FirstDiagnosticCode(toolResponse));
        Assert.Empty(calls);

        input.CompleteInput();
        Assert.Equal(0, await runner.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AuditSinkFailureRefusesPreExecutionAndWarnsPostExecution()
    {
        var calls = new List<string>();
        var server = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    ConfirmationHandler = (_, _) => ValueTask.FromResult(McpConfirmationDecision.Allow),
                    AuditSink = new FailingAuditSink(),
                },
            });

        var refused = await CallModernAsync(server, 1, "acme.write", """{"path":"out.txt"}""");
        Assert.True((bool?)ResultOf(refused)["isError"]);
        Assert.Equal(McpDiagnosticCodes.AuditFailed, FirstDiagnosticCode(refused));
        Assert.Empty(calls);

        var postServer = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    Confirmation = McpConfirmationPolicy.None,
                    AuditSink = new FailingAuditSink(),
                },
            });

        var completed = await CallModernAsync(postServer, 2, "acme.write", """{"path":"out.txt"}""");
        Assert.False((bool?)ResultOf(completed)["isError"]);
        Assert.Equal(["write"], calls);
        var diagnostics = EnvelopeOf(completed)["diagnostics"]!.AsArray();
        Assert.Contains(diagnostics, item => (string?)item!["code"] == McpDiagnosticCodes.AuditFailed);
    }

    [Fact]
    public async Task AuditLogRecordsShapeFailuresAndResourceReads()
    {
        var calls = new List<string>();
        using var audit = new MemoryStream();
        var server = McpServer.Create(
            CreateApp(calls),
            new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    Confirmation = McpConfirmationPolicy.None,
                    AuditSink = new McpJsonLinesAuditSink(audit),
                },
            });

        var invalid = await CallModernAsync(server, 1, "acme.write", """{"path":42}""");
        Assert.True((bool?)ResultOf(invalid)["isError"]);
        Assert.Equal(DiagnosticCodes.InvalidValue, FirstDiagnosticCode(invalid));

        var (_, _, resourceMessages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(2, "resources/read", """{"uri":"respect://commands"}"""));
        Assert.NotNull(resourceMessages[0]["result"]);

        var events = ReadAudit(audit);
        Assert.Equal("ToolCallFailed", (string?)events[0]["kind"]);
        Assert.Equal(DiagnosticCodes.InvalidValue, (string?)events[0]["diagnosticCode"]);
        Assert.Equal("ResourceRead", (string?)events[1]["kind"]);
        Assert.Equal("respect://commands", (string?)events[1]["resourceUri"]);
        Assert.True((bool?)events[1]["success"]);
        Assert.NotNull(events[0]["timestamp"]);
    }

    [Fact]
    public void InvalidSecurityOptionsAreRejectedAtServerConstruction()
    {
        var app = CreateApp();

        Assert.Throws<ArgumentOutOfRangeException>(() => McpServer.Create(
            app,
            new McpOptions
            {
                Security = new McpSecurityOptions { ConfirmationTimeout = TimeSpan.Zero },
            }));

        Assert.Throws<ArgumentException>(() => McpServer.Create(
            app,
            new McpOptions
            {
                Security = new McpSecurityOptions { AllowedTools = ["acme.*", " "] },
            }));

        Assert.Throws<ArgumentException>(() => McpServer.Create(
            app,
            new McpOptions
            {
                Security = new McpSecurityOptions { DeniedTools = [""] },
            }));
    }

    private static async Task<JsonObject> RetryModernAsync(
        McpServer server,
        int id,
        string toolName,
        string argumentsJson,
        string requestState,
        string action,
        bool confirm,
        string clientCapabilitiesJson)
    {
        var parameters = new JsonObject
        {
            ["name"] = toolName,
            ["arguments"] = JsonNode.Parse(argumentsJson),
            ["requestState"] = requestState,
            ["inputResponses"] = new JsonObject
            {
                ["confirm"] = new JsonObject
                {
                    ["action"] = action,
                    ["content"] = new JsonObject { ["confirm"] = confirm },
                },
            },
        };

        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(id, "tools/call", parameters.ToJsonString(), clientCapabilitiesJson));

        return McpTestWire.ById(messages, id);
    }

    private sealed class FailingAuditSink : IMcpAuditSink
    {
        public async ValueTask WriteAsync(McpAuditEvent entry, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            throw new IOException("audit disk full");
        }
    }
}
