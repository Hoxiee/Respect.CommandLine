using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class CommandCatalogSnapshotTests
{
    private const string BuildOutputSchema =
        """{"type":"object","properties":{"artifact":{"type":"string"}}}""";

    [Fact]
    public void SnapshotRoundTripsDescriptorsHostMetadataAndOutputSchema()
    {
        var app = BuildApplication(out _, out _);
        var captured = CommandCatalogSnapshot.Capture(app);
        var json = captured.Serialize(indented: true);

        var document = JsonNode.Parse(json)!.AsObject();
        Assert.Equal(CommandCatalogSnapshot.CurrentFormatVersion, (int?)document["formatVersion"]);
        Assert.Equal(CommandCatalogSnapshot.CurrentModelVersion, (int?)document["modelVersion"]);
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse(JsonSerializer.Serialize(
                app.Catalog.ToDescriptors(),
                CommandModelJson.DescriptorListTypeInfo)),
            document["commands"]));

        var restored = CommandCatalogSnapshot.Deserialize(json);

        Assert.Equal("acme", restored.ApplicationName);
        Assert.Equal("Acme developer tools.", restored.Summary);
        Assert.Equal("Builds and ships things.", restored.Description);
        Assert.Equal(new CommandId("acme.root"), restored.RootCommandId);
        Assert.Equal(
            app.Catalog.ToDescriptors().ToArray(),
            restored.Catalog.ToDescriptors().ToArray());

        var build = Assert.Single(restored.Catalog.ToDescriptors(), command => command.Name == "build");
        Assert.Equal(BuildOutputSchema, build.OutputSchema);
        Assert.Equal("acme.build-result", build.PayloadType);
        Assert.Equal("compile", build.Metadata["category"]);
        Assert.Equal("compile", build.Group);
        Assert.Equal(2, build.Order);
        Assert.Equal(CommandExecutionMode.ReadOnly, build.Execution);
        Assert.Equal(CommandEffect.FileRead | CommandEffect.FileWrite, build.Effects);
    }

    [Fact]
    public void SnapshotPreservesEffectiveParserOptionsAndRootMetadata()
    {
        var descriptor = CommandBuilder.Create("acme.echo", "echo")
            .Summary("Echo text.")
            .Build();
        var app = StaticCommandLineApplication.Create(new ApplicationOptions
        {
            Name = "acme",
            Summary = "Acme tools.",
            Description = "A longer description.",
            RootCommandId = new CommandId("acme.root"),
            Terminal = TerminalCapabilities.Plain,
            HandleConsoleCancellation = false,
            Parser = ParserOptions.Default with
            {
                PosixlyCorrect = true,
                AllowAbbreviations = false,
                StrictRepeats = true,
                MaxSuggestions = 5,
                GlobalOptions =
                [
                    new OptionDescriptor
                    {
                        Name = "config",
                        Short = 'c',
                        ValueType = ValueTypeRef.Path,
                        Arity = Arity.ExactlyOne,
                    },
                ],
            },
        })
            .Command(descriptor)
            .Build();

        var snapshot = CommandCatalogSnapshot.Deserialize(
            CommandCatalogSnapshot.Capture(app).Serialize());

        Assert.Equal("acme", snapshot.ApplicationName);
        Assert.Equal("Acme tools.", snapshot.Summary);
        Assert.Equal("A longer description.", snapshot.Description);
        Assert.Equal(new CommandId("acme.root"), snapshot.RootCommandId);
        Assert.True(snapshot.Parser.PosixlyCorrect);
        Assert.False(snapshot.Parser.AllowAbbreviations);
        Assert.True(snapshot.Parser.StrictRepeats);
        Assert.Equal(5, snapshot.Parser.MaxSuggestions);
        Assert.Contains(snapshot.Parser.GlobalOptions, option => option.Name == "config" && option.Short == 'c');
        Assert.Contains(snapshot.Parser.GlobalOptions, option => option.Name == "help");

        var root = snapshot.CreateHelpRequest();
        Assert.Equal(new CommandId("acme.root"), root.Syntax.Command.Id);
        Assert.Equal("acme", root.Syntax.Command.Name);
        Assert.Equal("Acme tools.", root.Syntax.Command.Summary);
        Assert.Equal("A longer description.", root.Syntax.Command.Description);
        Assert.Equal(["acme"], root.InvocationPath.ToArray());
        Assert.Contains(root.Syntax.GlobalOptions, option => option.Name == "config");
        Assert.Contains(root.Syntax.GlobalOptions, option => option.Name == "help");
    }

    [Fact]
    public async Task HelpFromSnapshotMatchesTheLiveApplication()
    {
        var app = BuildApplication(out var stdout, out _);
        var snapshot = CommandCatalogSnapshot.Deserialize(
            CommandCatalogSnapshot.Capture(app).Serialize());
        var token = TestContext.Current.CancellationToken;

        foreach (var arguments in new[]
        {
            Array.Empty<string>(),
            ["--help"],
            ["repo", "--help"],
            ["repo", "sync", "--help"],
            ["build", "--help"],
            ["b", "--help"],
            ["old", "--help"],
            ["hidden", "--help"],
        })
        {
            stdout.GetStringBuilder().Clear();
            var exit = await app.RunAsync(arguments, token);
            Assert.Equal(ExitCodes.Success, exit);
            var liveText = stdout.ToString();

            var request = snapshot.CreateHelpRequest(arguments);
            var snapshotText = TextHelpRenderer.Render(HelpModel.For(request));
            Assert.Equal(liveText, snapshotText);

            var liveData = (await app.ExecuteAsync(arguments, token)).Envelope.Data;
            Assert.NotNull(liveData);
            Assert.True(
                JsonNode.DeepEquals(liveData, JsonHelpRenderer.Document(request)),
                $"JSON help differed for: {string.Join(' ', arguments)}");
        }
    }

    [Fact]
    public void HelpFromSnapshotPreservesGroupOrderAliasesHiddenAndDeprecated()
    {
        var app = BuildApplication(out _, out _);
        var snapshot = CommandCatalogSnapshot.Deserialize(
            CommandCatalogSnapshot.Capture(app).Serialize());

        var root = HelpModel.For(snapshot.CreateHelpRequest());
        var commands = root.Sections.Single(section => section.Id == HelpSectionId.Commands).Entries;
        Assert.Equal(["build", "old", "repo", "clean"], commands.Select(entry => entry.Term).ToArray());
        Assert.DoesNotContain(commands, entry => entry.Term == "hidden");

        var build = Assert.Single(commands, entry => entry.Term == "build");
        Assert.Contains("alias: b", build.Annotations);
        Assert.Contains("group: compile", build.Annotations);
        Assert.Contains("payload: acme.build-result", build.Annotations);
        Assert.Contains("effects: file-read, file-write", build.Annotations);

        var old = Assert.Single(commands, entry => entry.Term == "old");
        Assert.Contains("deprecated", old.Annotations);
        var oldHelp = HelpModel.For(snapshot.CreateHelpRequest(["old"]));
        Assert.Contains(
            oldHelp.Sections.Single(section => section.Id == HelpSectionId.Description).Paragraphs,
            paragraph => paragraph == "Deprecated: Use build instead.");

        var hiddenRoot = HelpModel.For(snapshot.CreateHelpRequest(includeHidden: true));
        Assert.Contains(
            hiddenRoot.Sections.Single(section => section.Id == HelpSectionId.Commands).Entries,
            entry => entry.Term == "hidden");

        var buildHelp = HelpModel.For(snapshot.CreateHelpRequest(["build"]));
        var visibleOptions = buildHelp.Sections.Single(section => section.Id == HelpSectionId.Options).Entries;
        Assert.DoesNotContain(visibleOptions, entry => entry.Term.StartsWith("--secret-token", StringComparison.Ordinal));
        Assert.Contains(visibleOptions, entry => entry.Term.StartsWith("--jobs", StringComparison.Ordinal));

        var completeBuildHelp = HelpModel.For(snapshot.CreateHelpRequest(["build"], includeHidden: true));
        var completeOptions = completeBuildHelp.Sections.Single(section => section.Id == HelpSectionId.Options).Entries;
        Assert.Contains(completeOptions, entry => entry.Term.StartsWith("--secret-token", StringComparison.Ordinal));

        var inherited = HelpModel.For(snapshot.CreateHelpRequest(["repo", "sync"]));
        Assert.Contains(
            inherited.Sections.Single(section => section.Id == HelpSectionId.InheritedOptions).Entries,
            entry => entry.Term == "--verbose");

        var alias = snapshot.CreateHelpRequest(["b"]);
        Assert.Equal(["acme", "b"], alias.InvocationPath.ToArray());
        Assert.Equal("build", alias.Syntax.Command.Name);
    }

    [Fact]
    public void StructuredInvocationAgainstLoadedDescriptorsMatchesTheLiveCatalog()
    {
        var app = BuildApplication(out _, out _);
        var snapshot = CommandCatalogSnapshot.Deserialize(
            CommandCatalogSnapshot.Capture(app).Serialize());

        var arguments = new JsonObject
        {
            ["jobs"] = 4,
            ["format"] = "json",
            ["project"] = "src/App.csproj",
        };

        var live = StructuredInvocation.Bind(
            app.Catalog,
            new CommandId("acme.build"),
            arguments,
            new StructuredInvocationOptions { Parser = snapshot.Parser });
        var restored = StructuredInvocation.Bind(
            snapshot.Catalog,
            new CommandId("acme.build"),
            arguments,
            new StructuredInvocationOptions { Parser = snapshot.Parser });

        Assert.False(restored.HasErrors);
        Assert.Equal(live.Diagnostics.ToArray(), restored.Diagnostics.ToArray());
        Assert.Equal(4, restored.Values.GetValue<int>("jobs"));
        Assert.Equal("json", restored.Values.GetValue<string>("format"));
        Assert.Equal("src/App.csproj", restored.Values.GetValue<string>("project"));

        var missing = StructuredInvocation.Bind(
            snapshot.Catalog,
            new CommandId("acme.build"),
            new JsonObject { ["jobs"] = 4 },
            new StructuredInvocationOptions { Parser = snapshot.Parser });
        Assert.True(missing.HasErrors);
        Assert.Contains(missing.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.MissingRequiredArgument);
    }

    [Fact]
    public void CreateFromDescriptorsIsUsableWithoutAnApplication()
    {
        var descriptor = CommandBuilder.Create("acme.hello", "hello")
            .Summary("Say hello.")
            .Argument("name", argument => argument.Required())
            .Build();
        var snapshot = CommandCatalogSnapshot.Create(
            new ApplicationOptions { Name = "acme", Summary = "Acme tools." },
            [descriptor]);

        var restored = CommandCatalogSnapshot.Deserialize(snapshot.Serialize());

        Assert.Equal("acme", restored.ApplicationName);
        Assert.Contains(restored.Catalog.Roots, command => command.Name == "hello");

        var bound = StructuredInvocation.Bind(
            restored.Catalog,
            new CommandId("acme.hello"),
            new JsonObject { ["name"] = "Ada" },
            new StructuredInvocationOptions { Parser = restored.Parser });
        Assert.False(bound.HasErrors);
        Assert.Equal("Ada", bound.Values.GetValue<string>("name"));

        var help = HelpModel.For(restored.CreateHelpRequest(["hello"]));
        Assert.Equal("acme hello [OPTIONS] <NAME>", Assert.Single(
            help.Sections.Single(section => section.Id == HelpSectionId.Usage).Paragraphs));
    }

    [Fact]
    public void InvalidOrMissingSnapshotContentReportsDiagnostics()
    {
        var cases = new (string Json, string? Target)[]
        {
            ("", null),
            ("{", null),
            ("[]", null),
            ("{}", "formatVersion"),
            ("""{"formatVersion":2,"modelVersion":1,"application":{"name":"acme"},"commands":[]}""", "formatVersion"),
            ("""{"formatVersion":1,"modelVersion":2,"application":{"name":"acme"},"commands":[]}""", "modelVersion"),
            ("""{"formatVersion":1,"modelVersion":1}""", "application"),
            ("""{"formatVersion":1,"modelVersion":1,"application":{"name":""},"commands":[]}""", "application.name"),
            ("""{"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"root"}}""", "commands"),
            ("""{"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"root"},"commands":{}}""", "commands"),
            ("""{"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"root"},"commands":[null]}""", "commands[0]"),
            ("""{"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"root"},"commands":[{"id":"acme.build","name":"build","options":[{"short":"x"}]}]}""", "commands[0]"),
            ("""{"formatVersion":1,"modelVersion":1,"application":{"name":"acme"},"commands":[]}""", "application.rootCommandId"),
        };

        foreach (var (json, target) in cases)
        {
            Assert.False(CommandCatalogSnapshot.TryDeserialize(json, out var snapshot, out var diagnostics));
            Assert.Null(snapshot);
            var diagnostic = Assert.Single(
                diagnostics,
                item => item.Code == DiagnosticCodes.InvalidCatalogSnapshot && item.Severity == DiagnosticSeverity.Error);
            if (target is not null)
            {
                Assert.Equal(target, diagnostic.Target);
            }
        }

        Assert.Throws<JsonException>(() => CommandCatalogSnapshot.Deserialize("{"));
    }

    [Fact]
    public void InvalidDescriptorsInsideASnapshotReportDescriptorDiagnostics()
    {
        const string invalid =
            """{"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"root"},"commands":[{"id":"acme.bad","name":"Bad"}]}""";

        Assert.False(CommandCatalogSnapshot.TryDeserialize(invalid, out var snapshot, out var diagnostics));
        Assert.Null(snapshot);
        Assert.Contains(diagnostics, item => item.Code == DiagnosticCodes.InvalidDescriptor);
        Assert.Throws<JsonException>(() => CommandCatalogSnapshot.Deserialize(invalid));

        const string duplicateName =
            """
            {"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"root"},"commands":[
              {"id":"acme.one","name":"same"},
              {"id":"acme.two","name":"same"}
            ]}
            """;

        Assert.False(CommandCatalogSnapshot.TryDeserialize(duplicateName, out snapshot, out diagnostics));
        Assert.Null(snapshot);
        Assert.Contains(diagnostics, item => item.Code == DiagnosticCodes.CommandNameConflict);
    }

    [Fact]
    public void InvalidParserMetadataReportsSnapshotDiagnostics()
    {
        var cases = new (string Json, string Target)[]
        {
            ("""{"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"Bad Id"},"commands":[]}""", "application.rootCommandId"),
            ("""{"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"root","parser":{"allowAbbreviations":"no"}},"commands":[]}""", "application.parser.allowAbbreviations"),
            ("""{"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"root","parser":{"maxSuggestions":-1}},"commands":[]}""", "application.parser.maxSuggestions"),
            ("""{"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"root","parser":{"globalOptions":[{"name":"Bad Name"}]}},"commands":[]}""", "application.parser.globalOptions"),
        };

        foreach (var (json, target) in cases)
        {
            Assert.False(CommandCatalogSnapshot.TryDeserialize(json, out _, out var diagnostics));
            Assert.Contains(
                diagnostics,
                item => item.Code == DiagnosticCodes.InvalidCatalogSnapshot && item.Target == target);
        }
    }

    [Fact]
    public void InvalidGlobalOptionsReportSnapshotDiagnostics()
    {
        var cases = new (string Options, string Reason)[]
        {
            ("""[{"name":"config","short":"="}]""", "short name"),
            ("""[{"name":"config"},{"name":"config"}]""", "duplicate long name"),
            ("""[{"name":"config","aliases":["cfg"]},{"name":"other","aliases":["cfg"]}]""", "duplicate alias"),
            ("""[{"name":"color","supportsNegation":true},{"name":"no-color"}]""", "negated name collision"),
            ("""[{"name":"config","short":"c"},{"name":"color","short":"c"}]""", "duplicate short name"),
            ("""[{"name":"jobs","valueType":"int"}]""", "flag with non-boolean type"),
            ("""[{"name":"pager","valueType":"string","arity":"1","supportsNegation":true}]""", "negation on value option"),
            ("""[{"name":"out","valueType":"string","arity":"1","required":true,"defaultValue":"bin"}]""", "required with default"),
            ("""[{"name":"force","required":true}]""", "required flag"),
            ("""[{"name":"force","allowedValues":["yes"]}]""", "allowed values on flag"),
            ("""[{"name":"color","valueType":"string","arity":"1","allowedValues":["always","ALWAYS"]}]""", "duplicate allowed values"),
            ("""[{"name":"color","valueType":"string","arity":"1","allowedValues":["always"],"defaultValue":"never"}]""", "default outside allowed values"),
            ("""[{"name":"out","valueType":"path","arity":"1","completion":{"kind":"File","filePattern":"*.cs(e:touch pwned)"}}]""", "completion pattern"),
            ("""[{"name":"out","valueType":"path","arity":"1","completion":{"kind":"Bogus"}}]""", "unknown completion kind"),
        };

        foreach (var (options, reason) in cases)
        {
            var json = SnapshotWithGlobalOptions(options);

            Assert.False(
                CommandCatalogSnapshot.TryDeserialize(json, out var snapshot, out var diagnostics),
                reason);
            Assert.Null(snapshot);
            Assert.Contains(
                diagnostics,
                diagnostic => diagnostic.Code == DiagnosticCodes.InvalidCatalogSnapshot
                    && diagnostic.Severity == DiagnosticSeverity.Error
                    && diagnostic.Target == "application.parser.globalOptions");
        }
    }

    [Fact]
    public void CreateRejectsInvalidGlobalOptions()
    {
        var options = new ApplicationOptions
        {
            Name = "acme",
            Parser = ParserOptions.Default with
            {
                GlobalOptions =
                [
                    new OptionDescriptor { Name = "jobs", ValueType = ValueTypeRef.Int32 },
                ],
            },
        };

        var exception = Assert.Throws<ArgumentException>(() =>
            CommandCatalogSnapshot.Create(options, [CommandBuilder.Create("acme.echo", "echo").Build()]));
        Assert.Contains("globalOptions", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SnapshotSerializationIsStableAcrossCreateSerializeDeserialize()
    {
        var descriptor = CommandBuilder.Create("acme.echo", "echo")
            .Option("loud", option => option.Negatable())
            .Build();
        var options = new ApplicationOptions
        {
            Name = "acme",
            Parser = ParserOptions.Default with
            {
                PosixlyCorrect = true,
                AllowAbbreviations = false,
                StrictRepeats = true,
                MaxSuggestions = 7,
                GlobalOptions =
                [
                    new OptionDescriptor
                    {
                        Name = "profile",
                        Short = 'p',
                        ValueType = ValueTypeRef.String,
                        Arity = Arity.ExactlyOne,
                    },
                    new OptionDescriptor
                    {
                        Name = "trace",
                        Repeatable = true,
                    },
                ],
            },
        };

        var created = CommandCatalogSnapshot.Create(options, [descriptor]);
        var json = created.Serialize();
        var restored = CommandCatalogSnapshot.Deserialize(json);

        Assert.Equal(new CommandId("root"), created.RootCommandId);
        Assert.Equal(created.RootCommandId, restored.RootCommandId);
        Assert.Equal(created.Parser.PosixlyCorrect, restored.Parser.PosixlyCorrect);
        Assert.Equal(created.Parser.AllowAbbreviations, restored.Parser.AllowAbbreviations);
        Assert.Equal(created.Parser.StrictRepeats, restored.Parser.StrictRepeats);
        Assert.Equal(created.Parser.MaxSuggestions, restored.Parser.MaxSuggestions);
        Assert.Equal(created.Parser.GlobalOptions.ToArray(), restored.Parser.GlobalOptions.ToArray());
        Assert.Equal(json, restored.Serialize());
    }

    [Fact]
    public void OversizedSnapshotCommandArrayIsRejectedWithSnapshotDiagnostic()
    {
        var entries = string.Join(",", Enumerable.Repeat("{}", 10_001));
        var json =
            """{"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"root"},"commands":["""
            + entries
            + "]}";

        Assert.False(CommandCatalogSnapshot.TryDeserialize(json, out var snapshot, out var diagnostics));

        Assert.Null(snapshot);
        var diagnostic = Assert.Single(diagnostics, item => item.Code == DiagnosticCodes.InvalidCatalogSnapshot);
        Assert.Equal("commands", diagnostic.Target);
    }

    [Fact]
    public void StructuredInvocationFromSnapshotUsesCapturedParserAndGlobalOptions()
    {
        var descriptor = CommandBuilder.Create("acme.build", "build")
            .Argument("project", argument => argument.Required())
            .Build();
        var snapshot = CommandCatalogSnapshot.Create(
            new ApplicationOptions
            {
                Name = "acme",
                Parser = ParserOptions.Default with
                {
                    GlobalOptions =
                    [
                        new OptionDescriptor
                        {
                            Name = "profile",
                            ValueType = ValueTypeRef.String,
                            Arity = Arity.ExactlyOne,
                        },
                    ],
                },
            },
            [descriptor]);

        var withoutParser = StructuredInvocation.Bind(
            snapshot.Catalog,
            new CommandId("acme.build"),
            new JsonObject { ["profile"] = "dev", ["project"] = "app.csproj" });
        Assert.True(withoutParser.HasErrors);

        var bound = StructuredInvocation.Bind(
            snapshot,
            new CommandId("acme.build"),
            new JsonObject { ["profile"] = "dev", ["project"] = "app.csproj" });
        Assert.False(bound.HasErrors);
        Assert.Equal("dev", bound.Values.GetValue<string>("profile"));
        Assert.Equal("app.csproj", bound.Values.GetValue<string>("project"));

        var withBindingOnly = StructuredInvocation.Bind(
            snapshot,
            new CommandId("acme.build"),
            new JsonObject { ["profile"] = "dev", ["project"] = "app.csproj" },
            new StructuredInvocationOptions
            {
                Binding = new BindingOptions { EnvironmentVariableReader = static _ => null },
            });
        Assert.False(withBindingOnly.HasErrors);
        Assert.Equal("dev", withBindingOnly.Values.GetValue<string>("profile"));
    }

    [Fact]
    public void CreateHelpRequestRejectsNestedUnknownPath()
    {
        var app = BuildApplication(out _, out _);
        var snapshot = CommandCatalogSnapshot.Deserialize(
            CommandCatalogSnapshot.Capture(app).Serialize());

        var exception = Assert.Throws<ArgumentException>(
            () => snapshot.CreateHelpRequest(["repo", "bogus"]));

        Assert.Contains("bogus", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SnapshotWithoutParserMetadataUsesParserDefaults()
    {
        const string json =
            """{"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"root"},"commands":[]}""";

        Assert.True(CommandCatalogSnapshot.TryDeserialize(json, out var snapshot, out var diagnostics));
        Assert.NotNull(snapshot);
        Assert.Empty(diagnostics);
        Assert.Equal(ParserOptions.Default.PosixlyCorrect, snapshot.Parser.PosixlyCorrect);
        Assert.Equal(ParserOptions.Default.AllowAbbreviations, snapshot.Parser.AllowAbbreviations);
        Assert.Equal(ParserOptions.Default.StrictRepeats, snapshot.Parser.StrictRepeats);
        Assert.Equal(ParserOptions.Default.EnableSuggestions, snapshot.Parser.EnableSuggestions);
        Assert.Equal(ParserOptions.Default.MaxSuggestions, snapshot.Parser.MaxSuggestions);
        Assert.Empty(snapshot.Parser.GlobalOptions);
    }

    [Fact]
    public void NestedSnapshotCommandCountIsBounded()
    {
        var children = string.Join(",", Enumerable.Repeat("{}", 10_001));
        var json =
            """{"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"root"},"commands":[{"id":"acme.root","name":"root","subcommands":["""
            + children
            + "]}]}";

        Assert.False(CommandCatalogSnapshot.TryDeserialize(json, out var snapshot, out var diagnostics));
        Assert.Null(snapshot);
        var diagnostic = Assert.Single(diagnostics, item => item.Code == DiagnosticCodes.InvalidCatalogSnapshot);
        Assert.Equal("commands", diagnostic.Target);
    }

    private static string SnapshotWithGlobalOptions(string optionsJson)
        => """{"formatVersion":1,"modelVersion":1,"application":{"name":"acme","rootCommandId":"root","parser":{"globalOptions":"""
            + optionsJson
            + """}},"commands":[]}""";

    private static StaticCommandLineApplication BuildApplication(
        out StringWriter stdout,
        out StringWriter stderr)
    {
        stdout = new StringWriter();
        stderr = new StringWriter();

        var repo = CommandBuilder.Create("acme.repo", "repo")
            .Summary("Manage repositories.")
            .Description("Repository operations.")
            .Alias("r")
            .Group("maintenance")
            .Order(1)
            .Option("verbose", option => option.Short('v').Recursive().Summary("Increase verbosity."))
            .Subcommand("acme.repo.sync", "sync", sync => sync
                .Summary("Sync a repository.")
                .Alias("s")
                .Option("push", option => option.Short('p').Summary("Push after syncing."))
                .Option("remote", option => option
                    .Takes(ValueTypeRef.String)
                    .AllowedValues("origin", "upstream")
                    .Default("origin")
                    .Summary("Remote to use."))
                .Argument("path", argument => argument
                    .Optional()
                    .OfType(ValueTypeRef.Path)
                    .Summary("Repository path.")))
            .Subcommand("acme.repo.status", "status", status => status
                .Summary("Show repository status.")
                .Option("short", option => option.Short('s').Summary("Show short status.")))
            .Build();

        var build = CommandBuilder.Create("acme.build", "build")
            .Summary("Compile a project.")
            .Description("Compiles a project.\n\nRuns the compiler.")
            .Alias("b")
            .Group("compile")
            .Order(2)
            .PayloadType("acme.build-result")
            .OutputSchema(BuildOutputSchema)
            .Metadata("category", "compile")
            .ReadOnly()
            .Effects(CommandEffect.FileRead | CommandEffect.FileWrite)
            .Option("jobs", option => option
                .Short('j')
                .Takes(ValueTypeRef.Int32)
                .Default(1)
                .Summary("Number of parallel jobs."))
            .Option("format", option => option
                .Short('f')
                .Takes(ValueTypeRef.String)
                .AllowedValues("json", "text")
                .Default("text")
                .Summary("Output format."))
            .Option("secret-token", option => option
                .Takes(ValueTypeRef.String)
                .Hidden()
                .Default("hidden-default")
                .Summary("Hidden token."))
            .Argument("project", argument => argument
                .Required()
                .OfType(ValueTypeRef.Path)
                .Summary("Project file."))
            .Build();

        var clean = CommandBuilder.Create("acme.clean", "clean")
            .Summary("Remove build output.")
            .Alias("c")
            .Group("maintenance")
            .Order(2)
            .Option("dry-run", option => option.Negatable().Summary("Show what would be removed."))
            .Build();

        var old = CommandBuilder.Create("acme.old", "old")
            .Summary("Old command.")
            .Deprecated("Use build instead.")
            .Group("legacy")
            .Order(1)
            .Option("legacy", option => option.Summary("Legacy mode."))
            .Build();

        var hidden = CommandBuilder.Create("acme.hidden", "hidden")
            .Summary("Hidden command.")
            .Hidden()
            .Group("maintenance")
            .Order(9)
            .Option("internal", option => option.Hidden().Summary("Internal switch."))
            .Build();

        return StaticCommandLineApplication.Create(new ApplicationOptions
        {
            Name = "acme",
            Version = "1.2.3",
            Summary = "Acme developer tools.",
            Description = "Builds and ships things.",
            RootCommandId = new CommandId("acme.root"),
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
        })
            .Command(repo)
            .Command(build)
            .Command(clean)
            .Command(old)
            .Command(hidden)
            .Build();
    }
}
