using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Mcp.Tests;

public sealed class McpAgentFeaturesTests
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

    [Fact]
    public async Task ToolOutputSchemaEmbedsTheCommandPayloadSchema()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.count",
                command => command
                    .Summary("Count things.")
                    .OutputSchema("""{"type":"object","properties":{"total":{"type":"integer"}},"required":["total"]}"""),
                context =>
                {
                    context.Output.AddData("total", 7);
                    return 0;
                })
            .Command(
                "acme.plain",
                command => command.Summary("No declared payload schema."),
                context => 0)
            .Build();

        var server = McpServer.Create(application);
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(1, "tools/list"));

        var countTool = FindTool(messages[0], "acme.count");
        var countSchema = countTool["outputSchema"]!.AsObject();
        var dataSchema = countSchema["properties"]!["data"]!.AsObject();
        Assert.Empty(dataSchema);
        Assert.Equal("Success", (string?)countSchema["if"]!["properties"]!["status"]!["const"]);
        var payloadSchema = countSchema["then"]!["properties"]!["data"]!.AsObject();
        Assert.Equal("object", (string?)payloadSchema["type"]);
        Assert.Equal("integer", (string?)payloadSchema["properties"]!["total"]!["type"]);
        Assert.Equal(["total"], payloadSchema["required"]!.AsArray().Select(node => (string?)node));

        var plainTool = FindTool(messages[0], "acme.plain");
        var plainData = plainTool["outputSchema"]!["properties"]!["data"]!.AsObject();
        Assert.Empty(plainData);

        var (_, _, callMessages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(
                2,
                "tools/call",
                """{"name":"acme.count","arguments":{}}"""));

        var result = McpTestWire.ById(callMessages, 2)["result"]!.AsObject();
        Assert.Equal(7, (int?)result["structuredContent"]!["data"]!["total"]);
    }

    [Fact]
    public async Task ProgressNotificationsPrecedeTheToolResponseOnlyWhenATokenIsSupplied()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.work",
                command => command.Summary("Work with progress."),
                context =>
                {
                    context.Progress?.Report(1, 3, "one");
                    context.Progress?.Report(3, 3, "three");
                    context.Output.AddData("done", true);
                    return 0;
                })
            .Build();

        var server = McpServer.Create(application);
        var (_, _, messages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(
                1,
                "tools/call",
                """{"name":"acme.work","arguments":{}}""",
                extraMetaJson: """{"progressToken":"token-1"}"""));

        var notifications = messages
            .Where(message => (string?)message["method"] == "notifications/progress")
            .ToList();
        Assert.Equal(2, notifications.Count);
        Assert.Equal(1.0, (double?)notifications[0]["params"]!["progress"]);
        Assert.Equal(3.0, (double?)notifications[0]["params"]!["total"]);
        Assert.Equal("one", (string?)notifications[0]["params"]!["message"]);
        Assert.Equal("token-1", (string?)notifications[0]["params"]!["progressToken"]);
        Assert.Equal(3.0, (double?)notifications[1]["params"]!["progress"]);
        Assert.Equal("three", (string?)notifications[1]["params"]!["message"]);

        var responseIndex = messages.FindIndex(message => (int?)message["id"] == 1);
        Assert.True(responseIndex > messages.IndexOf(notifications[1]));
        Assert.False((bool?)messages[responseIndex]["result"]!["isError"]);

        var (_, _, noTokenMessages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(2, "tools/call", """{"name":"acme.work","arguments":{}}"""));

        Assert.DoesNotContain(noTokenMessages, message => (string?)message["method"] == "notifications/progress");
        Assert.Equal(2, (int?)noTokenMessages.Single()["id"]);
    }

    [Fact]
    public async Task DynamicCatalogEmitsToolsListChangedAndAdvertisesListChangedCapability()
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

        var server = McpServer.Create(application);
        var manifest = await server.DescribeAsync(TestContext.Current.CancellationToken);
        Assert.True((bool?)manifest["capabilities"]!["tools"]!["listChanged"]);

        var staticApplication = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command("acme.static", command => command.Summary("Static."), context => 0)
            .Build();
        var staticManifest = await McpServer.Create(staticApplication)
            .DescribeAsync(TestContext.Current.CancellationToken);
        Assert.False(staticManifest["capabilities"]!["tools"]!.AsObject().ContainsKey("listChanged"));

        using var input = new AppendableInputStream();
        using var output = new ObservableOutputStream();
        using var runnerCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var runner = server.RunAsync(input, output, runnerCts.Token).AsTask();

        input.AppendLine(McpTestWire.Request(1, "ping"));
        await output.WaitForMessageAsync(
            message => (int?)message["id"] == 1,
            TestContext.Current.CancellationToken);

        registry.Register(CommandBuilder.Create("acme.dynamic", "dynamic").Summary("Dynamic.").ToContribution("acme"));
        application.Handlers.Add(new CommandId("acme.dynamic"), context => 0);

        var changed = await output.WaitForMessageAsync(
            message => (string?)message["method"] == "notifications/tools/list_changed",
            TestContext.Current.CancellationToken);
        Assert.Equal("2.0", (string?)changed["jsonrpc"]);

        input.AppendLine(McpTestWire.Request(2, "tools/list"));
        var listResponse = await output.WaitForMessageAsync(
            message => (int?)message["id"] == 2,
            TestContext.Current.CancellationToken);
        Assert.Contains(
            listResponse["result"]!["tools"]!.AsArray(),
            node => (string?)node!["name"] == "acme.dynamic");

        input.CompleteInput();
        Assert.Equal(0, await runner.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ConfigCommandPrintsClientShapesForStdioLaunch()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command("acme.greet", command => command.Summary("Greet."), context => 0)
            .AddMcp()
            .Build();

        var vscode = await application.ExecuteAsync(
            ["mcp", "config", "--client", "vscode", "--command", "/opt/acme", "--name", "custom"],
            TestContext.Current.CancellationToken);
        Assert.True(vscode.IsSuccess, vscode.Text);

        var vscodeConfig = vscode.Envelope.Data!;
        var vscodeServer = vscodeConfig["servers"]!["custom"]!;
        Assert.Equal("stdio", (string?)vscodeServer["type"]);
        Assert.Equal("/opt/acme", (string?)vscodeServer["command"]);
        Assert.Equal(["mcp", "serve"], vscodeServer["args"]!.AsArray().Select(node => (string?)node));

        var claude = await application.ExecuteAsync(
            ["mcp", "config", "--command", "/opt/acme"],
            TestContext.Current.CancellationToken);
        Assert.True(claude.IsSuccess, claude.Text);

        var claudeServer = claude.Envelope.Data!["mcpServers"]!["acme"]!;
        Assert.Equal("/opt/acme", (string?)claudeServer["command"]);
        Assert.Equal(["mcp", "serve"], claudeServer["args"]!.AsArray().Select(node => (string?)node));
        Assert.Null(claude.Envelope.Data!["servers"]);

        var descriptor = McpCommands.Describe();
        Assert.Contains(descriptor.Subcommands, command => command.Id == McpCommands.ConfigId);
        Assert.True(DescriptorValidator.Validate(descriptor).IsValid);
    }

    [Fact]
    public async Task ServeCommandExposesAndResolvesSecurityFlags()
    {
        var serve = McpCommands.Describe().Subcommands.Single(command => command.Name == "serve");
        var optionNames = serve.Options.Select(option => option.Name).ToArray();
        Assert.Contains("read-only", optionNames);
        Assert.Contains("allow", optionNames);
        Assert.Contains("deny", optionNames);
        Assert.Contains("confirm", optionNames);
        Assert.Contains("audit", optionNames);
        Assert.True(DescriptorValidator.Validate(McpCommands.Describe()).IsValid);

        var auditPath = Path.Combine(Path.GetTempPath(), "respect-mcp-audit-" + Guid.NewGuid().ToString("N") + ".jsonl");
        using var memoryAudit = new MemoryStream();

        try
        {
            var values = new FakeParsedValues()
                .Flag("read-only")
                .Many("allow", "acme.read", "acme.*")
                .Many("deny", "acme.delete")
                .Single("confirm", "all")
                .Single("audit", auditPath);

            var baseOptions = new McpOptions
            {
                Security = new McpSecurityOptions
                {
                    DeniedTools = ["acme.base-deny"],
                    Confirmation = McpConfirmationPolicy.Destructive,
                    AuditSink = new McpJsonLinesAuditSink(memoryAudit),
                },
            };

            var resolution = McpCommandSecurity.Apply(baseOptions, values);
            var security = resolution.Options.Security;

            Assert.True(security.ReadOnlyMode);
            Assert.Equal(["acme.read", "acme.*"], security.AllowedTools);
            Assert.Equal(["acme.base-deny", "acme.delete"], security.DeniedTools);
            Assert.Equal(McpConfirmationPolicy.AllNonReadOnly, security.Confirmation);
            Assert.NotNull(security.AuditSink);
            Assert.NotNull(resolution.OwnedResource);

            await security.AuditSink!.WriteAsync(
                new McpAuditEvent { Kind = McpAuditEventKind.ToolCallDenied, ToolName = "acme.delete" },
                TestContext.Current.CancellationToken);
            resolution.OwnedResource!.Dispose();

            var memoryText = Encoding.UTF8.GetString(memoryAudit.ToArray());
            Assert.Contains("ToolCallDenied", memoryText, StringComparison.Ordinal);
            var fileText = await File.ReadAllTextAsync(auditPath, TestContext.Current.CancellationToken);
            Assert.Contains("ToolCallDenied", fileText, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(auditPath))
            {
                File.Delete(auditPath);
            }
        }
    }

    [Fact]
    public async Task DiagnosticDetailsAppearInToolOutputSchemaAndStructuredContent()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.check",
                command => command.Summary("Check a file."),
                context =>
                {
                    using var document = System.Text.Json.JsonDocument.Parse(
                        """{"path":"src/App.csproj","line":12}""");
                    context.Output.WriteDiagnostic(new Diagnostic
                    {
                        Code = DiagnosticCodes.ValidationFailed,
                        Severity = DiagnosticSeverity.Warning,
                        Message = "Check the file.",
                        Target = "path",
                        Details = document.RootElement,
                    });
                    context.Output.AddData("ok", true);
                    return 0;
                })
            .Build();

        var server = McpServer.Create(application);
        var (_, _, listMessages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(1, "tools/list"));

        var tool = FindTool(listMessages[0], "acme.check");
        var diagnosticSchema = tool["outputSchema"]!["properties"]!["diagnostics"]!["items"]!["properties"]!.AsObject();
        Assert.True(diagnosticSchema.ContainsKey("details"));
        Assert.NotNull(diagnosticSchema["details"]);

        var (_, _, callMessages) = await McpTestWire.ExchangeAsync(
            server,
            McpTestWire.ModernRequest(
                2,
                "tools/call",
                """{"name":"acme.check","arguments":{}}"""));

        var result = McpTestWire.ById(callMessages, 2)["result"]!.AsObject();
        var structured = result["structuredContent"]!.AsObject();
        var diagnostic = structured["diagnostics"]!.AsArray()[0]!.AsObject();
        Assert.Equal("src/App.csproj", (string?)diagnostic["details"]!["path"]);
        Assert.Equal(12, (int?)diagnostic["details"]!["line"]);
        var contents = result["content"]!.AsArray();
        Assert.Contains(contents, node =>
            node is not null
            && ((string?)node["text"])?.Contains("\"details\"", StringComparison.Ordinal) == true);
    }

    private sealed class FakeParsedValues : IParsedValues
    {
        private readonly Dictionary<string, List<object?>> _values = new(StringComparer.Ordinal);

        public IReadOnlyList<string> Names => _values.Keys.ToArray();

        public IReadOnlyList<string> UnparsedTokens => [];

        public FakeParsedValues Flag(string name)
        {
            _values[name] = [true];
            return this;
        }

        public FakeParsedValues Single(string name, object? value)
        {
            _values[name] = [value];
            return this;
        }

        public FakeParsedValues Many(string name, params object?[] values)
        {
            _values[name] = [.. values];
            return this;
        }

        public bool WasSpecified(string name)
            => _values.ContainsKey(name);

        public ValueSource GetSource(string name)
            => _values.ContainsKey(name) ? ValueSource.CommandLine : ValueSource.None;

        public int GetOccurrenceCount(string name)
            => _values.TryGetValue(name, out var values) ? values.Count : 0;

        public bool TryGetRawValue(string name, out object? value)
        {
            if (_values.TryGetValue(name, out var values) && values.Count == 1)
            {
                value = values[0];
                return true;
            }

            value = null;
            return false;
        }

        public IReadOnlyList<object?> GetRawValues(string name)
            => _values.TryGetValue(name, out var values) ? values : [];
    }
}
