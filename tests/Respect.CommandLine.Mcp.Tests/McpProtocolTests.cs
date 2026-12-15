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
}
