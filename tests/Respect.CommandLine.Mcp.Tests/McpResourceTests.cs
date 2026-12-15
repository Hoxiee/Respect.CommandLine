using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Mcp.Tests;

public sealed class McpResourceTests
{
    private static StaticCommandLineApplication CreateApp()
        => StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.root",
                command => command
                    .Summary("Root.")
                    .Option("verbose", option => option
                        .Recursive()
                        .Summary("Verbose."))
                    .Subcommand(
                        "acme.root.greet",
                        "greet",
                        child => child
                            .Summary("Greet.")
                            .Option("token", option => option
                                .Takes(ValueTypeRef.String)
                                .Secret()
                                .Default("hidden-secret")
                                .Summary("Token."))
                            .Argument("name", argument => argument.Required().Summary("Who."))),
                context => 0)
            .Handler("acme.root.greet", context => 0)
            .Build();

    [Fact]
    public async Task ResourcesListAndTemplatesExposeModelAndSchema()
    {
        var server = McpServer.Create(CreateApp());
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(1, "resources/list"),
            McpTestWire.ModernRequest(2, "resources/templates/list"));

        var list = messages[0]["result"]!.AsObject();
        Assert.Equal("complete", (string?)list["resultType"]);
        Assert.Equal(0, (int?)list["ttlMs"]);
        Assert.Equal("public", (string?)list["cacheScope"]);

        var resources = list["resources"]!.AsArray();
        Assert.Equal(2, resources.Count);
        Assert.Equal("respect://commands", (string?)resources[0]!["uri"]);
        Assert.Equal("commands", (string?)resources[0]!["name"]);
        Assert.Equal("application/json", (string?)resources[0]!["mimeType"]);
        Assert.Equal("respect://schema/output", (string?)resources[1]!["uri"]);
        Assert.Equal("application/schema+json", (string?)resources[1]!["mimeType"]);

        var templates = messages[1]["result"]!["resourceTemplates"]!.AsArray();
        var template = Assert.Single(templates)!.AsObject();
        Assert.Equal("respect://commands/{id}", (string?)template["uriTemplate"]);
        Assert.Equal("application/json", (string?)template["mimeType"]);
    }

    [Fact]
    public async Task ResourcesReadReturnsCommandsDescriptorsWithSecretDefaultsMasked()
    {
        var server = McpServer.Create(CreateApp());
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(1, "resources/read", """{"uri":"respect://commands"}"""),
            McpTestWire.ModernRequest(
                2,
                "resources/read",
                """{"uri":"respect://commands/acme.root.greet"}"""),
            McpTestWire.ModernRequest(
                3,
                "resources/read",
                """{"uri":"respect://schema/output"}"""));

        var treeText = (string?)messages[0]["result"]!["contents"]![0]!["text"];
        Assert.NotNull(treeText);
        var tree = JsonNode.Parse(treeText!)!.AsObject();
        Assert.Equal(1, (int?)tree["contractVersion"]);
        Assert.Equal("acme", (string?)tree["server"]);
        var entry = Assert.Single(tree["commands"]!.AsArray())!.AsObject();
        Assert.Equal("acme.root.greet", (string?)entry["id"]);
        Assert.Equal(["root", "greet"], entry["path"]!.AsArray().Select(node => (string?)node));

        var tokenOption = entry["descriptor"]!["options"]!.AsArray()
            .Select(node => node!.AsObject())
            .Single(option => (string?)option["name"] == "token");
        Assert.Equal(Redaction.Marker, (string?)tokenOption["defaultValue"]);

        var commandText = (string?)messages[1]["result"]!["contents"]![0]!["text"];
        Assert.NotNull(commandText);
        var command = JsonNode.Parse(commandText!)!.AsObject();
        Assert.Equal("acme.root.greet", (string?)command["id"]);
        Assert.Equal(["root", "greet"], command["path"]!.AsArray().Select(node => (string?)node));
        var inherited = Assert.Single(command["inheritedOptions"]!.AsArray())!.AsObject();
        Assert.Equal("verbose", (string?)inherited["name"]);

        var schemaText = (string?)messages[2]["result"]!["contents"]![0]!["text"];
        Assert.NotNull(schemaText);
        var schema = JsonNode.Parse(schemaText!)!.AsObject();
        Assert.Equal("object", (string?)schema["type"]);
        var required = schema["required"]!.AsArray().Select(node => (string?)node).ToArray();
        foreach (var key in new[] { "contractVersion", "command", "commandId", "status", "exitCode", "data", "nextCommands", "diagnostics" })
        {
            Assert.Contains(key, required);
        }
    }

    [Fact]
    public async Task UnknownResourcesUseTheErasNotFoundErrorAndMissingUriIsInvalidParams()
    {
        var server = McpServer.Create(CreateApp());

        var (_, _, modern) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(1, "resources/read", """{"uri":"respect://nope"}"""),
            McpTestWire.ModernRequest(2, "resources/read", """{}"""));

        Assert.Equal(-32602, (int?)modern[0]["error"]!["code"]);
        Assert.Equal(-32602, (int?)modern[1]["error"]!["code"]);

        var (_, _, legacy) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.Request(
                1,
                "initialize",
                """{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}"""),
            McpTestWire.Request(2, "resources/read", """{"uri":"respect://nope"}"""));

        Assert.Equal(-32002, (int?)legacy[1]["error"]!["code"]);
    }

    [Fact]
    public async Task ResourcesCanBeDisabled()
    {
        var server = McpServer.Create(CreateApp(), new McpOptions { ExposeResources = false });
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(1, "server/discover"),
            McpTestWire.ModernRequest(2, "resources/list"));

        var capabilities = messages[0]["result"]!["capabilities"]!.AsObject();
        Assert.False(capabilities.ContainsKey("resources"));
        Assert.Equal(-32601, (int?)messages[1]["error"]!["code"]);

        var manifest = await server.DescribeAsync(TestContext.Current.CancellationToken);
        Assert.Empty(manifest["resources"]!.AsArray());
        Assert.Empty(manifest["resourceTemplates"]!.AsArray());
    }
}
