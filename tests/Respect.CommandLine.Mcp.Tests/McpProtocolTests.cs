using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Mcp.Tests;

public sealed class McpProtocolTests
{
    private static StaticCommandLineApplication CreateApp(string? summary = null)
        => StaticCommandLineApplication.Create("acme", "3.2.1", summary)
            .Command(
                "acme.greet",
                command => command
                    .Summary("Greet someone.")
                    .Option("name", option => option
                        .Takes(ValueTypeRef.String)
                        .Required()),
                context =>
                {
                    context.Output.WriteLine("hello " + context.Values.GetValue<string>("name"));
                    context.Output.AddData("greeting", "hello " + context.Values.GetValue<string>("name"));
                    return 0;
                })
            .Build();

    [Fact]
    public async Task LegacyInitializeNegotiatesAndToolsListWorksAfterIt()
    {
        var server = McpServer.Create(CreateApp());
        var (exit, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.Request(
                1,
                "initialize",
                """{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}"""),
            McpTestWire.Notification("notifications/initialized"),
            McpTestWire.Request(2, "tools/list"));

        Assert.Equal(0, exit);
        Assert.Equal(2, messages.Count);

        var initialize = messages[0]["result"]!.AsObject();
        Assert.Equal("2025-11-25", (string?)initialize["protocolVersion"]);
        Assert.False(initialize.ContainsKey("resultType"));
        Assert.NotNull(initialize["capabilities"]!["tools"]);
        Assert.NotNull(initialize["capabilities"]!["resources"]);
        Assert.Equal("acme", (string?)initialize["serverInfo"]!["name"]);
        Assert.Equal("3.2.1", (string?)initialize["serverInfo"]!["version"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)initialize["instructions"]));

        var listResult = messages[1]["result"]!.AsObject();
        Assert.False(listResult.ContainsKey("resultType"));
        var tool = Assert.Single(listResult["tools"]!.AsArray())!.AsObject();
        Assert.Equal("acme.greet", (string?)tool["name"]);
        Assert.NotNull(tool["outputSchema"]);
        Assert.NotNull(tool["annotations"]);
    }

    [Fact]
    public async Task LegacyInitializeNegotiatesKnownOlderRevisionAndFallsBackForUnknown()
    {
        var server = McpServer.Create(CreateApp());

        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.Request(
                1,
                "initialize",
                """{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}"""),
            McpTestWire.Request(2, "tools/list"),
            McpTestWire.Request(
                3,
                "initialize",
                """{"protocolVersion":"1999-01-01","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}"""));

        Assert.Equal("2025-03-26", (string?)messages[0]["result"]!["protocolVersion"]);

        var tool = Assert.Single(messages[1]["result"]!["tools"]!.AsArray())!.AsObject();
        Assert.False(tool.ContainsKey("outputSchema"));
        Assert.False(tool.ContainsKey("title"));

        Assert.Equal("2025-11-25", (string?)messages[2]["result"]!["protocolVersion"]);
    }

    [Fact]
    public async Task LegacyTwoThousandTwentyFourRevisionGetsTheMinimalToolShape()
    {
        var server = McpServer.Create(CreateApp());
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.Request(
                1,
                "initialize",
                """{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}"""),
            McpTestWire.Request(2, "tools/list"));

        Assert.Equal("2024-11-05", (string?)messages[0]["result"]!["protocolVersion"]);
        var tool = Assert.Single(messages[1]["result"]!["tools"]!.AsArray())!.AsObject();
        Assert.Equal("acme.greet", (string?)tool["name"]);
        Assert.False(tool.ContainsKey("annotations"));
        Assert.False(tool.ContainsKey("title"));
        Assert.False(tool.ContainsKey("outputSchema"));
    }

    [Fact]
    public async Task ModernServerDiscoverAdvertisesStatelessCapabilities()
    {
        var server = McpServer.Create(CreateApp("Acme developer tools."));
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(1, "server/discover"),
            McpTestWire.ModernRequest(2, "tools/list"));

        Assert.Equal(2, messages.Count);

        var discover = messages[0]["result"]!.AsObject();
        Assert.Equal("complete", (string?)discover["resultType"]);
        var versions = discover["supportedVersions"]!.AsArray();
        Assert.Equal("2026-07-28", (string?)Assert.Single(versions));
        Assert.Equal(0, (int?)discover["ttlMs"]);
        Assert.Equal("public", (string?)discover["cacheScope"]);
        Assert.NotNull(discover["capabilities"]!["tools"]);
        Assert.NotNull(discover["capabilities"]!["resources"]);
        Assert.Equal("acme", (string?)discover["_meta"]!["io.modelcontextprotocol/serverInfo"]!["name"]);
        Assert.Equal("Acme developer tools.", (string?)discover["_meta"]!["io.modelcontextprotocol/serverInfo"]!["description"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)discover["instructions"]));

        var list = messages[1]["result"]!.AsObject();
        Assert.Equal("complete", (string?)list["resultType"]);
        Assert.Equal(0, (int?)list["ttlMs"]);
        Assert.Equal("public", (string?)list["cacheScope"]);
        var tool = Assert.Single(list["tools"]!.AsArray())!.AsObject();
        Assert.Equal("acme greet", (string?)tool["title"]);
        Assert.Equal("complete", (string?)list["resultType"]);
        Assert.NotNull(tool["outputSchema"]);
        Assert.NotNull(list["_meta"]!["io.modelcontextprotocol/serverInfo"]);
    }

    [Fact]
    public async Task ModernRequestsValidateVersionAndClientCapabilities()
    {
        var server = McpServer.Create(CreateApp());
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.Request(
                1,
                "tools/list",
                """{"_meta":{"io.modelcontextprotocol/protocolVersion":"1900-01-01","io.modelcontextprotocol/clientCapabilities":{}}}"""),
            McpTestWire.Request(
                2,
                "tools/list",
                """{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}}"""));

        var unsupported = messages[0]["error"]!.AsObject();
        Assert.Equal(-32022, (int?)unsupported["code"]);
        Assert.Equal("1900-01-01", (string?)unsupported["data"]!["requested"]);
        Assert.Equal("2026-07-28", (string?)unsupported["data"]!["supported"]![0]);

        var invalid = messages[1]["error"]!.AsObject();
        Assert.Equal(-32602, (int?)invalid["code"]);
        Assert.Contains("clientCapabilities", (string?)invalid["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task PingLegacyReturnsEmptyResultAndModernPingIsUnknownMethod()
    {
        var server = McpServer.Create(CreateApp());
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.Request(1, "ping"),
            McpTestWire.ModernRequest(2, "ping"));

        Assert.Equal(2, messages.Count);
        Assert.Equal(1, (int?)messages[0]["id"]);
        Assert.NotNull(messages[0]["result"]);
        Assert.Equal(-32601, (int?)messages[1]["error"]!["code"]);
    }

    [Fact]
    public async Task MalformedInputGetsJsonRpcErrorsAndTheServerContinues()
    {
        var server = McpServer.Create(CreateApp(), new McpOptions { MaxFrameBytes = 96 });
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            "{not-json",
            "[]",
            """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":[]}""",
            McpTestWire.Request(2, "no/such/method"),
            McpTestWire.Request(3, "ping", "{\"pad\":\"" + new string('x', 200) + "\"}"),
            McpTestWire.Request(4, "ping"));

        Assert.Equal(-32700, (int?)messages[0]["error"]!["code"]);
        Assert.Equal(-32600, (int?)messages[1]["error"]!["code"]);
        Assert.Equal(1, (int?)messages[2]["id"]);
        Assert.Equal(-32602, (int?)messages[2]["error"]!["code"]);
        Assert.Equal(-32601, (int?)messages[3]["error"]!["code"]);
        Assert.Equal(-32700, (int?)messages[4]["error"]!["code"]);
        Assert.Equal(4, (int?)messages[5]["id"]);
        Assert.NotNull(messages[5]["result"]);
    }

    [Fact]
    public async Task DescribeAsyncBuildsAManifestForGenerationAndInspection()
    {
        var server = McpServer.Create(CreateApp("Acme developer tools."));
        var manifest = await server.DescribeAsync(TestContext.Current.CancellationToken);

        Assert.Equal("acme", (string?)manifest["server"]!["name"]);
        Assert.Equal("3.2.1", (string?)manifest["server"]!["version"]);
        Assert.Equal("2026-07-28", (string?)manifest["protocolVersions"]![0]);
        Assert.Equal("2025-11-25", (string?)manifest["legacyProtocolVersions"]![0]);
        Assert.NotNull(manifest["capabilities"]!["tools"]);
        Assert.NotNull(manifest["capabilities"]!["resources"]);
        Assert.Single(manifest["tools"]!.AsArray());
        Assert.Equal("acme.greet", (string?)manifest["tools"]![0]!["name"]);
        Assert.NotNull(manifest["tools"]![0]!["outputSchema"]);
        Assert.Equal(2, manifest["resources"]!.AsArray().Count);
        Assert.Single(manifest["resourceTemplates"]!.AsArray());
    }

    [Fact]
    public async Task StaticAddMcpRegistersDescribeAndKeepsMcpCommandsOutOfTools()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Configure(options => options with
            {
                StandardOutput = stdout,
                StandardError = stderr,
                Terminal = TerminalCapabilities.Plain,
            })
            .Command("acme.echo", command => command.Summary("Echo."), context => 0)
            .AddMcp()
            .Build();

        var exit = await application.RunAsync(["mcp", "describe"], TestContext.Current.CancellationToken);
        Assert.Equal(0, exit);
        Assert.DoesNotContain(
            application.Catalog.Diagnostics,
            diagnostic => diagnostic.Code == DiagnosticCodes.ShadowedGlobalOption);
        Assert.True(application.Catalog.TryGetById(McpCommands.ServeId, out _));

        var manifest = JsonNode.Parse(stdout.ToString())!.AsObject();
        var names = manifest["tools"]!.AsArray()
            .Select(node => (string?)node!["name"])
            .ToArray();

        Assert.Contains("acme.echo", names);
        Assert.DoesNotContain("respect.mcp.serve", names);
        Assert.DoesNotContain("respect.mcp.describe", names);

        var known = await application.ExecuteAsync(["mcp", "describe"], TestContext.Current.CancellationToken);
        Assert.True(known.IsSuccess);
        Assert.Equal("acme.echo", (string?)known.Envelope.Data!["tools"]![0]!["name"]);
    }

    [Fact]
    public async Task DynamicAddMcpRegistersCommandsAndReflectsNewRegistryEntries()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.one", "one").Summary("First.").ToContribution("acme"));

        var application = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
        });

        application.Handlers.Add(new CommandId("acme.one"), context => 0);
        application.AddMcp();

        var server = McpServer.Create(application);
        var before = await server.DescribeAsync(TestContext.Current.CancellationToken);
        Assert.Single(before["tools"]!.AsArray());

        registry.Register(CommandBuilder.Create("acme.two", "two").Summary("Second.").ToContribution("acme"));
        application.Handlers.Add(new CommandId("acme.two"), context => 0);

        var after = await server.DescribeAsync(TestContext.Current.CancellationToken);
        var names = after["tools"]!.AsArray().Select(node => (string?)node!["name"]).ToArray();
        Assert.Contains("acme.one", names);
        Assert.Contains("acme.two", names);
    }

    [Fact]
    public async Task DescribeAsyncReturnsFreshIndependentManifests()
    {
        var server = McpServer.Create(CreateApp("Acme developer tools."));
        var cancellationToken = TestContext.Current.CancellationToken;
        var first = await server.DescribeAsync(cancellationToken);
        first["server"]!["name"] = "changed";
        first["tools"]![0]!["outputSchema"]!["properties"]!["data"]!["mutated"] = true;
        first["tools"]!.AsArray().Clear();
        first["resources"]!.AsArray().Clear();

        var second = await server.DescribeAsync(cancellationToken);

        Assert.NotSame(first, second);
        Assert.Equal("acme", (string?)second["server"]!["name"]);
        Assert.Equal("3.2.1", (string?)second["server"]!["version"]);
        Assert.Single(second["tools"]!.AsArray());
        Assert.Equal("acme.greet", (string?)second["tools"]![0]!["name"]);
        Assert.NotNull(second["tools"]![0]!["inputSchema"]!["properties"]!["name"]);
        Assert.NotNull(second["tools"]![0]!["outputSchema"]!["properties"]!["data"]);
        Assert.Equal(2, second["resources"]!.AsArray().Count);
        Assert.Single(second["resourceTemplates"]!.AsArray());
    }

    [Fact]
    public async Task ToolsListCachesRepeatedModernAndLegacyShapesWithPayloadSchema()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.count",
                command => command
                    .Summary("Count things.")
                    .OutputSchema("""{"type":"object","properties":{"total":{"type":"integer"}},"required":["total"]}"""),
                context => 0)
            .Command("acme.plain", command => command.Summary("No payload schema."), context => 0)
            .Build();
        var server = McpServer.Create(application);

        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(1, "tools/list"),
            McpTestWire.ModernRequest(2, "tools/list"),
            McpTestWire.Request(
                3,
                "initialize",
                """{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}"""),
            McpTestWire.Request(4, "tools/list"),
            McpTestWire.Request(
                5,
                "initialize",
                """{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}"""),
            McpTestWire.Request(6, "tools/list"),
            McpTestWire.Request(
                7,
                "initialize",
                """{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}"""),
            McpTestWire.Request(8, "tools/list"));

        Assert.Equal(8, messages.Count);

        foreach (var id in new[] { 1, 2 })
        {
            var result = McpTestWire.ById(messages, id)["result"]!.AsObject();
            Assert.Equal("complete", (string?)result["resultType"]);
            Assert.Equal(0, (int?)result["ttlMs"]);
            Assert.Equal("public", (string?)result["cacheScope"]);
            Assert.Equal("acme", (string?)result["_meta"]!["io.modelcontextprotocol/serverInfo"]!["name"]);
            var tools = result["tools"]!.AsArray();
            Assert.Equal(2, tools.Count);
            var count = tools.Single(node => (string?)node!["name"] == "acme.count")!.AsObject();
            var countSchema = count["outputSchema"]!.AsObject();
            Assert.Empty(countSchema["properties"]!["data"]!.AsObject());
            Assert.Equal("Success", (string?)countSchema["if"]!["properties"]!["status"]!["const"]);
            Assert.Equal(["status"], countSchema["if"]!["required"]!.AsArray().Select(node => (string?)node));
            var payload = countSchema["then"]!["properties"]!["data"]!.AsObject();
            Assert.Equal("integer", (string?)payload["properties"]!["total"]!["type"]);
            Assert.Equal(["total"], payload["required"]!.AsArray().Select(node => (string?)node));
            Assert.NotNull(count["title"]);
            Assert.NotNull(count["annotations"]);

            var plain = tools.Single(node => (string?)node!["name"] == "acme.plain")!.AsObject();
            var plainSchema = plain["outputSchema"]!.AsObject();
            Assert.Empty(plainSchema["properties"]!["data"]!.AsObject());
            Assert.False(plainSchema.ContainsKey("if"));
            Assert.False(plainSchema.ContainsKey("then"));
        }

        var legacyJune = McpTestWire.ById(messages, 4)["result"]!.AsObject();
        Assert.False(legacyJune.ContainsKey("resultType"));
        Assert.False(legacyJune.ContainsKey("_meta"));
        var legacyJuneTool = legacyJune["tools"]!.AsArray().Single(node => (string?)node!["name"] == "acme.count")!.AsObject();
        Assert.NotNull(legacyJuneTool["title"]);
        Assert.NotNull(legacyJuneTool["outputSchema"]);
        Assert.NotNull(legacyJuneTool["annotations"]);

        var legacyMarch = McpTestWire.ById(messages, 6)["result"]!.AsObject();
        var legacyMarchTool = legacyMarch["tools"]!.AsArray().Single(node => (string?)node!["name"] == "acme.count")!.AsObject();
        Assert.False(legacyMarchTool.ContainsKey("title"));
        Assert.False(legacyMarchTool.ContainsKey("outputSchema"));
        Assert.NotNull(legacyMarchTool["annotations"]);

        var legacy2024 = McpTestWire.ById(messages, 8)["result"]!.AsObject();
        var legacy2024Tool = legacy2024["tools"]!.AsArray().Single(node => (string?)node!["name"] == "acme.count")!.AsObject();
        Assert.False(legacy2024Tool.ContainsKey("title"));
        Assert.False(legacy2024Tool.ContainsKey("outputSchema"));
        Assert.False(legacy2024Tool.ContainsKey("annotations"));
    }

    [Fact]
    public async Task ConcurrentSessionsAndDescribePopulateProjectionCachesSafely()
    {
        var builder = StaticCommandLineApplication.Create("acme", "1.0.0");

        for (var index = 0; index < 20; index++)
        {
            var toolIndex = index;
            _ = builder.Command(
                $"acme.tool-{toolIndex}",
                command => command.Summary($"Tool {toolIndex}."),
                context => 0);
        }

        var server = McpServer.Create(builder.Build());
        var cancellationToken = TestContext.Current.CancellationToken;
        var sessionTasks = Enumerable.Range(1, 8).Select(async id =>
        {
            var payload = Encoding.UTF8.GetBytes(McpTestWire.ModernRequest(id, "tools/list") + "\n");
            using var input = new MemoryStream(payload);
            using var output = new MemoryStream();
            var exitCode = await server.RunAsync(input, output, cancellationToken);
            Assert.Equal(0, exitCode);
            var response = JsonNode.Parse(Encoding.UTF8.GetString(output.ToArray()))!.AsObject();
            return (ExpectedId: id, Response: response);
        }).ToArray();
        var manifestTasks = Enumerable.Range(0, 4)
            .Select(_ => server.DescribeAsync(cancellationToken).AsTask())
            .ToArray();

        var results = await Task.WhenAll(sessionTasks);
        var manifests = await Task.WhenAll(manifestTasks);

        foreach (var (expectedId, response) in results)
        {
            Assert.Equal(expectedId, (int?)response["id"]);
            var result = response["result"]!.AsObject();
            Assert.Equal("complete", (string?)result["resultType"]);
            Assert.Equal(20, result["tools"]!.AsArray().Count);
        }

        for (var index = 0; index < manifests.Length; index++)
        {
            Assert.Equal(20, manifests[index]["tools"]!.AsArray().Count);

            if (index > 0)
            {
                Assert.NotSame(manifests[0], manifests[index]);
            }
        }
    }

    [Fact]
    public async Task DynamicCatalogChangeInvalidatesCachedToolsList()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.one", "one").Summary("First.").ToContribution("acme"));

        var application = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
        });

        application.Handlers.Add(new CommandId("acme.one"), context => 0);
        application.AddMcp();
        var server = McpServer.Create(application);
        var cancellationToken = TestContext.Current.CancellationToken;

        var (_, _, before) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(1, "tools/list"));
        var beforeNames = before[0]["result"]!["tools"]!.AsArray()
            .Select(node => (string?)node!["name"])
            .ToArray();
        Assert.Equal(["acme.one"], beforeNames);

        registry.Register(CommandBuilder.Create("acme.two", "two").Summary("Second.").ToContribution("acme"));
        application.Handlers.Add(new CommandId("acme.two"), context => 0);

        var (_, _, after) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(2, "tools/list"));
        var afterNames = after[0]["result"]!["tools"]!.AsArray()
            .Select(node => (string?)node!["name"])
            .ToArray();
        Assert.Contains("acme.one", afterNames);
        Assert.Contains("acme.two", afterNames);
    }
}
