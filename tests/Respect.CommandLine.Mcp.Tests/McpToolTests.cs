using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Mcp.Tests;

public sealed class McpToolTests
{
    private static JsonObject FindTool(JsonObject listResponse, string name)
    {
        foreach (var node in listResponse["result"]!["tools"]!.AsArray())
        {
            if (string.Equals((string?)node!["name"], name, StringComparison.Ordinal))
            {
                return node!.AsObject();
            }
        }

        throw new Xunit.Sdk.XunitException($"Tool '{name}' was not listed.");
    }

    private static StaticCommandLineApplication CreateSchemaApp()
        => StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.deploy",
                command => command
                    .Summary("Deploy a project.")
                    .Description("Longer deployment description.")
                    .Option("target", option => option
                        .Takes(ValueTypeRef.String)
                        .Required()
                        .AllowedValues("linux", "windows")
                        .Summary("Target platform."))
                    .Option("jobs", option => option
                        .Takes(ValueTypeRef.Int32)
                        .Default(4)
                        .Summary("Parallel jobs."))
                    .Option("dry-run", option => option
                        .Negatable()
                        .Summary("Plan only."))
                    .Option("verbose", option => option
                        .Repeatable()
                        .Summary("Be verbose."))
                    .Option("tag", option => option
                        .Takes(ValueTypeRef.String)
                        .Repeatable()
                        .Summary("Tag."))
                    .Option("token", option => option
                        .Takes(ValueTypeRef.String)
                        .Secret()
                        .Default("s3cr3t")
                        .Summary("Registry token."))
                    .Option("include", option => option
                        .TakesMany(ValueTypeRef.Path)
                        .Summary("Include paths."))
                    .Argument("project", argument => argument
                        .Required()
                        .OfType(ValueTypeRef.Path)
                        .Summary("Project file."))
                    .Argument("extras", argument => argument
                        .Many(0, 5)
                        .Summary("Extra operands.")),
                context => 0)
            .Command(
                "acme.list",
                command => command
                    .Summary("List files.")
                    .ReadOnly()
                    .Effects(CommandEffect.FileRead),
                context => 0)
            .Command(
                "acme.remove",
                command => command
                    .Summary("Remove remote files.")
                    .Effects(CommandEffect.FileDelete | CommandEffect.Network),
                context => 0)
            .Build();

    [Fact]
    public async Task InputSchemaCapturesTypesDefaultsChoicesArityAndVisibility()
    {
        var server = McpServer.Create(CreateSchemaApp());
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(1, "tools/list"));

        var tool = FindTool(messages[0], "acme.deploy");
        Assert.Equal("acme deploy", (string?)tool["title"]);
        Assert.Contains("Deploy a project.", (string?)tool["description"], StringComparison.Ordinal);
        Assert.Contains("Longer deployment description.", (string?)tool["description"], StringComparison.Ordinal);

        var schema = tool["inputSchema"]!.AsObject();
        Assert.Equal("object", (string?)schema["type"]);
        Assert.False((bool?)schema["additionalProperties"]);

        var required = schema["required"]!.AsArray().Select(node => (string?)node).ToArray();
        Assert.Contains("target", required);
        Assert.Contains("project", required);
        Assert.DoesNotContain("jobs", required);
        Assert.DoesNotContain("extras", required);

        var properties = schema["properties"]!.AsObject();

        var target = properties["target"]!.AsObject();
        Assert.Equal("string", (string?)target["type"]);
        Assert.Equal(["linux", "windows"], target["enum"]!.AsArray().Select(node => (string?)node));
        Assert.Equal("Target platform.", (string?)target["description"]);

        var jobs = properties["jobs"]!.AsObject();
        Assert.Equal("integer", (string?)jobs["type"]);
        Assert.Equal("int32", (string?)jobs["format"]);
        Assert.Equal(4, (int?)jobs["default"]);

        var dryRun = properties["dry-run"]!.AsObject();
        Assert.Equal("boolean", (string?)dryRun["type"]);
        Assert.Contains("--no-dry-run", (string?)dryRun["description"], StringComparison.Ordinal);

        var verbose = properties["verbose"]!.AsObject();
        Assert.Equal("integer", (string?)verbose["type"]);
        Assert.Equal(0, (int?)verbose["minimum"]);
        Assert.Contains("occurrences", (string?)verbose["description"], StringComparison.Ordinal);

        var tag = properties["tag"]!.AsObject();
        Assert.Equal("array", (string?)tag["type"]);
        Assert.Equal("string", (string?)tag["items"]!["type"]);
        Assert.False(tag.ContainsKey("maxItems"));

        var token = properties["token"]!.AsObject();
        Assert.Equal("string", (string?)token["type"]);
        Assert.True((bool?)token["writeOnly"]);
        Assert.False(token.ContainsKey("default"));

        var include = properties["include"]!.AsObject();
        Assert.Equal("array", (string?)include["type"]);
        Assert.Equal(1, (int?)include["minItems"]);
        Assert.False(include.ContainsKey("maxItems"));

        var project = properties["project"]!.AsObject();
        Assert.Equal("string", (string?)project["type"]);
        Assert.Equal("Project file.", (string?)project["description"]);

        var extras = properties["extras"]!.AsObject();
        Assert.Equal("array", (string?)extras["type"]);
        Assert.Equal(5, (int?)extras["maxItems"]);

        Assert.NotNull(tool["outputSchema"]);
        var annotations = tool["annotations"]!.AsObject();
        Assert.False((bool?)annotations["readOnlyHint"]);
        Assert.False(annotations.ContainsKey("destructiveHint"));
        Assert.False(annotations.ContainsKey("openWorldHint"));
    }

    [Fact]
    public async Task ToolAnnotationsFollowExecutionModeAndEffects()
    {
        var server = McpServer.Create(CreateSchemaApp());
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(1, "tools/list"));

        var list = FindTool(messages[0], "acme.list")["annotations"]!.AsObject();
        Assert.True((bool?)list["readOnlyHint"]);
        Assert.False((bool?)list["destructiveHint"]);
        Assert.True((bool?)list["idempotentHint"]);

        var remove = FindTool(messages[0], "acme.remove")["annotations"]!.AsObject();
        Assert.False((bool?)remove["readOnlyHint"]);
        Assert.True((bool?)remove["destructiveHint"]);
        Assert.True((bool?)remove["openWorldHint"]);
    }

    [Fact]
    public async Task ToolsListExcludesGroupsHiddenAndBuiltInCommands()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.group",
                command => command
                    .Summary("Group.")
                    .Subcommand("acme.group.child", "child", child => child.Summary("Child.")),
                context => 0)
            .Handler("acme.group.child", context => 0)
            .Command("acme.hidden", command => command.Hidden().Summary("Hidden."), context => 0)
            .Command("acme.visible", command => command.Summary("Visible."), context => 0)
            .AddMcp()
            .Build();

        var server = McpServer.Create(application);
        var defaultManifest = await server.DescribeAsync(TestContext.Current.CancellationToken);
        var names = defaultManifest["tools"]!.AsArray().Select(node => (string?)node!["name"]).ToArray();
        Assert.Contains("acme.visible", names);
        Assert.DoesNotContain("acme.group", names);
        Assert.DoesNotContain("acme.hidden", names);
        Assert.DoesNotContain("respect.mcp.serve", names);

        var hiddenServer = McpServer.Create(application, new McpOptions
        {
            IncludeHidden = true,
            ToolFilter = command => command.Id.Value != "acme.group.child",
        });
        var hiddenManifest = await hiddenServer.DescribeAsync(TestContext.Current.CancellationToken);
        var hiddenNames = hiddenManifest["tools"]!.AsArray().Select(node => (string?)node!["name"]).ToArray();
        Assert.Contains("acme.hidden", hiddenNames);
        Assert.DoesNotContain("acme.group.child", hiddenNames);
    }

    [Fact]
    public async Task ToolsCallReturnsEnvelopeInContentAndStructuredContent()
    {
        var observed = new List<string>();
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.greet",
                command => command
                    .Summary("Greet someone.")
                    .Option("name", option => option
                        .Takes(ValueTypeRef.String)
                        .Required())
                    .Option("loud", option => option.Summary("Shout.")),
                (context, _) =>
                {
                    var name = context.Values.GetValue<string>("name");
                    var loud = context.Values.HasFlag("loud");
                    observed.Add(name + ":" + loud);
                    context.Output.WriteLine("greeting " + name);
                    context.Output.AddData("greeting", (loud ? "HELLO " : "hello ") + name);
                    context.Output.WriteDiagnostic(Diagnostic.Warning("ACME1", "a warning"));
                    return ValueTask.FromResult(new CommandResult
                    {
                        ExitCode = 0,
                        NextCommands =
                        [
                            new NextCommand
                            {
                                Command = "greet",
                                CommandId = new CommandId("acme.greet"),
                                Arguments = ["--name", "Grace"],
                                Title = "Greet Grace",
                            },
                        ],
                    });
                })
            .Build();

        var server = McpServer.Create(application);
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(
                1,
                "tools/call",
                """{"name":"acme.greet","arguments":{"name":"Ada","loud":true}}"""));

        Assert.Equal(["Ada:True"], observed);

        var response = messages[0];
        var result = response["result"]!.AsObject();
        Assert.Equal("complete", (string?)result["resultType"]);
        Assert.False((bool?)result["isError"]);
        Assert.NotNull(result["_meta"]!["io.modelcontextprotocol/serverInfo"]);

        var content = result["content"]!.AsArray();
        var texts = content.Select(node => (string?)node!["text"]).ToArray();
        Assert.Contains(texts, text => text is not null && text.Contains("greeting Ada", StringComparison.Ordinal));
        Assert.Contains(texts, text => text is not null && text.Contains("warning ACME1", StringComparison.Ordinal));
        Assert.Contains(texts, text => text is not null && text.StartsWith('{'));

        var structured = result["structuredContent"]!.AsObject();
        Assert.Equal(OutputEnvelope.CurrentVersion, (int?)structured["contractVersion"]);
        Assert.Equal("Success", (string?)structured["status"]);
        Assert.Equal(0, (int?)structured["exitCode"]);
        Assert.Equal("greet", (string?)structured["command"]);
        Assert.Equal("acme.greet", (string?)structured["commandId"]);
        Assert.Equal("HELLO Ada", (string?)structured["data"]!["greeting"]);
        Assert.Equal("Greet Grace", (string?)structured["nextCommands"]![0]!["title"]);
        Assert.Equal("ACME1", (string?)structured["diagnostics"]![0]!["code"]);
    }

    [Fact]
    public async Task LegacyToolCallShapeDependsOnNegotiatedRevision()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.ping",
                command => command.Option("value", option => option.Takes(ValueTypeRef.String)),
                context =>
                {
                    context.Output.AddData("value", context.Values.GetValueOrDefault<string>("value"));
                    return 0;
                })
            .Build();

        var server = McpServer.Create(application);

        var (_, _, modernMessages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(
                1,
                "tools/call",
                """{"name":"acme.ping","arguments":{"value":"x"}}"""));

        var modernResult = modernMessages[0]["result"]!.AsObject();
        Assert.Equal("complete", (string?)modernResult["resultType"]);
        Assert.NotNull(modernResult["structuredContent"]);

        var (_, _, legacyMessages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.Request(
                1,
                "initialize",
                """{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}"""),
            McpTestWire.Request(
                2,
                "tools/call",
                """{"name":"acme.ping","arguments":{"value":"x"}}"""));

        var legacyResult = legacyMessages[1]["result"]!.AsObject();
        Assert.False(legacyResult.ContainsKey("resultType"));
        Assert.NotNull(legacyResult["structuredContent"]);
        Assert.Equal("x", (string?)legacyResult["structuredContent"]!["data"]!["value"]);

        var (_, _, oldMessages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.Request(
                1,
                "initialize",
                """{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"tests","version":"1.0"}}"""),
            McpTestWire.Request(
                2,
                "tools/call",
                """{"name":"acme.ping","arguments":{"value":"x"}}"""));

        var oldResult = oldMessages[1]["result"]!.AsObject();
        Assert.False(oldResult.ContainsKey("structuredContent"));
        Assert.Contains(
            oldResult["content"]!.AsArray(),
            node => ((string?)node!["text"])!.Contains("\"value\":\"x\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ToolShapeErrorsAndEngineDiagnosticsBecomeToolErrors()
    {
        var invocations = 0;
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.run",
                command => command
                    .Option("name", option => option
                        .Takes(ValueTypeRef.String)
                        .Required())
                    .Option("count", option => option
                        .Takes(ValueTypeRef.Int32))
                    .Option("mode", option => option
                        .Takes(ValueTypeRef.String)
                        .AllowedValues("fast", "safe"))
                    .Option("flag")
                    .Argument("first", argument => argument.Optional())
                    .Argument("second", argument => argument.Optional()),
                context =>
                {
                    invocations++;
                    return 0;
                })
            .Build();

        var server = McpServer.Create(application);

        var cases = new (string Arguments, string Code, string? Fragment)[]
        {
            (""""{}"""", "RCL1004", "name"),
            ("""{"nam":"Ada"}""", "RCL1002", "name"),
            ("""{"name":"Ada","count":"many"}""", "RCL1006", "an integer"),
            ("""{"name":"Ada","mode":"slow"}""", "RCL1006", "fast"),
            ("""{"name":"Ada","flag":"yes"}""", "RCL1006", "a boolean"),
            ("""{"second":"only"}""", "RCL1008", "first"),
        };

        foreach (var (argumentsJson, code, fragment) in cases)
        {
            var (_, _, messages) = await McpTestWire.ExchangeAsync(
                server,
                McpTestWire.ModernRequest(
                    1,
                    "tools/call",
                    "{\"name\":\"acme.run\",\"arguments\":" + argumentsJson + "}"));

            var result = messages[0]["result"]!.AsObject();
            Assert.True((bool?)result["isError"], argumentsJson);
            var envelope = result["structuredContent"]!.AsObject();
            Assert.Equal("UsageError", (string?)envelope["status"]);
            Assert.Equal(ExitCodes.UsageError, (int?)envelope["exitCode"]);
            var diagnostic = envelope["diagnostics"]!.AsArray()[0]!.AsObject();
            Assert.Equal(code, (string?)diagnostic["code"]);
            var suggestionText = string.Join(
                " ",
                diagnostic["suggestions"]?.AsArray().Select(node => (string?)node) ?? []);
            Assert.Contains(fragment ?? string.Empty, (string?)diagnostic["message"] + suggestionText, StringComparison.Ordinal);
        }

        Assert.Equal(0, invocations);
    }

    [Fact]
    public async Task HandlerFailureIsReportedAsAToolErrorWithRespectEnvelope()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.fail",
                command => command.Summary("Fail."),
                context => throw new InvalidOperationException("boom"))
            .Build();

        var server = McpServer.Create(application);
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(
                1,
                "tools/call",
                """{"name":"acme.fail","arguments":{}}"""));

        var result = messages[0]["result"]!.AsObject();
        Assert.True((bool?)result["isError"]);
        var envelope = result["structuredContent"]!.AsObject();
        Assert.Equal("Failure", (string?)envelope["status"]);
        Assert.Equal(ExitCodes.Failure, (int?)envelope["exitCode"]);
        Assert.Equal("RCL3002", (string?)envelope["diagnostics"]![0]!["code"]);
        Assert.Contains("boom", (string?)envelope["diagnostics"]![0]!["message"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownToolAndMalformedCallParamsAreProtocolErrors()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command("acme.ok", command => command.Summary("Ok."), context => 0)
            .Build();

        var server = McpServer.Create(application);
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(
                1,
                "tools/call",
                """{"name":"missing.tool"}"""),
            McpTestWire.ModernRequest(
                2,
                "tools/call",
                """{"name":"acme.ok","arguments":[]}"""),
            McpTestWire.ModernRequest(
                3,
                "tools/call",
                """{}"""));

        Assert.Equal(-32602, (int?)McpTestWire.ById(messages, 1)["error"]!["code"]);
        Assert.Equal("Unknown tool: missing.tool", (string?)McpTestWire.ById(messages, 1)["error"]!["message"]);
        Assert.Equal(-32602, (int?)McpTestWire.ById(messages, 2)["error"]!["code"]);
        Assert.Equal(-32602, (int?)McpTestWire.ById(messages, 3)["error"]!["code"]);
    }

    [Fact]
    public async Task ArgumentConversionSupportsRepeatableFlagsNegationArraysDashValuesAndPassthrough()
    {
        var seen = new Dictionary<string, object?>();

        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.convert",
                command => command
                    .Option("verbose", option => option.Repeatable())
                    .Option("dry-run", option => option.Negatable())
                    .Option("tag", option => option
                        .Takes(ValueTypeRef.String)
                        .Repeatable())
                    .Option("include", option => option
                        .TakesMany(ValueTypeRef.String))
                    .Argument("file", argument => argument.Required())
                    .AllowUnmatchedTokens(),
                context =>
                {
                    seen["occurrences"] = context.Values.GetOccurrenceCount("verbose");
                    seen["dry-source"] = context.Values.GetSource("dry-run");
                    seen["dry-flag"] = context.Values.HasFlag("dry-run");
                    seen["tags"] = context.Values.GetValues<string>("tag");
                    seen["include"] = context.Values.GetValues<string>("include");
                    seen["file"] = context.Values.GetValue<string>("file");
                    seen["unparsed"] = context.Values.UnparsedTokens;
                    return 0;
                })
            .Build();

        var server = McpServer.Create(application);
        var arguments = new JsonObject
        {
            ["verbose"] = 3,
            ["dry-run"] = false,
            ["tag"] = new JsonArray("one", "two"),
            ["include"] = new JsonArray("a", "b"),
            ["file"] = "--strange",
            ["passthrough"] = new JsonArray("--extra", "tail"),
        };

        var callParams = new JsonObject
        {
            ["name"] = "acme.convert",
            ["arguments"] = arguments,
        };

        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(1, "tools/call", callParams.ToJsonString()));

        var result = messages[0]["result"]!.AsObject();
        Assert.False((bool?)result["isError"]);
        Assert.Equal(3, seen["occurrences"]);
        Assert.Equal(ValueSource.CommandLine, seen["dry-source"]);
        Assert.Equal(false, seen["dry-flag"]);
        Assert.Equal(["one", "two"], (IReadOnlyList<string>)seen["tags"]!);
        Assert.Equal(["a", "b"], (IReadOnlyList<string>)seen["include"]!);
        Assert.Equal("--strange", seen["file"]);
        Assert.Contains("--extra", (IReadOnlyList<string>)seen["unparsed"]!);
        Assert.Contains("tail", (IReadOnlyList<string>)seen["unparsed"]!);
    }

    [Fact]
    public async Task BuiltInCompletionCommandsAreExcludedByDefaultAndIncludable()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command("acme.echo", command => command.Summary("Echo."), context => 0)
            .AddCompletion()
            .AddMcp()
            .Build();

        var defaultServer = McpServer.Create(application);
        var defaultManifest = await defaultServer.DescribeAsync(TestContext.Current.CancellationToken);
        var defaultNames = defaultManifest["tools"]!.AsArray().Select(node => (string?)node!["name"]).ToArray();
        Assert.DoesNotContain("respect.completion.bash", defaultNames);
        Assert.Contains("acme.echo", defaultNames);

        var builtInServer = McpServer.Create(application, new McpOptions { IncludeBuiltInCommands = true });
        var builtInManifest = await builtInServer.DescribeAsync(TestContext.Current.CancellationToken);
        var builtInNames = builtInManifest["tools"]!.AsArray().Select(node => (string?)node!["name"]).ToArray();
        Assert.Contains("respect.completion.bash", builtInNames);
        Assert.DoesNotContain("respect.mcp.serve", builtInNames);
        Assert.DoesNotContain("respect.mcp.describe", builtInNames);
    }

    [Fact]
    public async Task VariadicOptionValuesThatLookLikeOptionsAreRejectedRatherThanInjected()
    {
        var invocations = 0;
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.tags",
                command => command
                    .Option("include", option => option
                        .TakesMany(ValueTypeRef.String)
                        .Summary("Include tags."))
                    .Option("json", option => option.Takes(ValueTypeRef.String).Summary("Not the global flag.")),
                context =>
                {
                    invocations++;
                    return 0;
                })
            .Build();

        var server = McpServer.Create(application);
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(
                1,
                "tools/call",
                """{"name":"acme.tags","arguments":{"include":["safe","--json"]}}"""));

        var result = messages[0]["result"]!.AsObject();
        Assert.True((bool?)result["isError"]);
        Assert.Equal("RCL1006", (string?)result["structuredContent"]!["diagnostics"]![0]!["code"]);
        Assert.Equal(0, invocations);
    }

    [Fact]
    public async Task RecursiveOptionsAreExposedOnDescendants()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.root",
                command => command
                    .Summary("Root.")
                    .Option("verbose", option => option.Recursive().Summary("Verbose."))
                    .Subcommand("acme.root.child", "child", child => child.Summary("Child.")),
                context => 0)
            .Handler("acme.root.child", context => 0)
            .Build();

        var server = McpServer.Create(application);
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(1, "tools/list"));

        var child = FindTool(messages[0], "acme.root.child");
        var properties = child["inputSchema"]!["properties"]!.AsObject();
        Assert.True(properties.ContainsKey("verbose"));
        Assert.Equal("boolean", (string?)properties["verbose"]!["type"]);
    }
}
