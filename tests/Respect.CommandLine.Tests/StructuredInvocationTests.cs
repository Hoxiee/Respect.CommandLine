using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class StructuredInvocationTests
{
    // ---- Binding ---------------------------------------------------------------------------

    [Fact]
    public void BindSupportsOptionsFlagsPositionalsAndDefaults()
    {
        var command = CommandBuilder.Create("acme.build", "build")
            .Option("configuration", option => option
                .Takes(ValueTypeRef.String)
                .AllowedValues("debug", "release")
                .Default("debug"))
            .Option("jobs", option => option
                .Takes(ValueTypeRef.Int32)
                .Default(1))
            .Option("dry-run", option => option.Negatable())
            .Option("verbose", option => option.Repeatable())
            .Argument("project", argument => argument.Required())
            .Argument("extras", argument => argument.Many(0, 3))
            .Build();

        var result = Bind(
            command,
            new JsonObject
            {
                ["configuration"] = "RELEASE",
                ["jobs"] = 8,
                ["dry-run"] = false,
                ["verbose"] = 2,
                ["project"] = "src/App.csproj",
                ["extras"] = new JsonArray("a", "b"),
            });

        Assert.False(result.HasErrors);
        Assert.Empty(result.Diagnostics);
        Assert.Equal("release", result.Values.GetValue<string>("configuration"));
        Assert.Equal(ValueSource.CommandLine, result.Values.GetSource("configuration"));
        Assert.Equal(8, result.Values.GetValue<int>("jobs"));
        Assert.True(result.Values.WasSpecified("dry-run"));
        Assert.False(result.Values.HasFlag("dry-run"));
        Assert.Equal(2, result.Values.GetOccurrenceCount("verbose"));
        Assert.True(result.Values.GetValue<bool>("verbose"));
        Assert.Equal("src/App.csproj", result.Values.GetValue<string>("project"));
        Assert.Equal(["a", "b"], result.Values.GetValues<string>("extras"));
    }

    [Fact]
    public void BindBindsDeclaredDefaultsWhenInputOmitsThem()
    {
        var command = CommandBuilder.Create("acme.build", "build")
            .Option("jobs", option => option.Takes(ValueTypeRef.Int32).Default(4))
            .Argument("target", argument => argument.Optional().Default("debug"))
            .Build();

        var result = Bind(command, new JsonObject());

        Assert.False(result.HasErrors);
        Assert.Equal(4, result.Values.GetValue<int>("jobs"));
        Assert.Equal(ValueSource.Default, result.Values.GetSource("jobs"));
        Assert.False(result.Values.WasSpecified("jobs"));
        Assert.Equal("debug", result.Values.GetValue<string>("target"));
        Assert.Equal(ValueSource.Default, result.Values.GetSource("target"));
    }

    [Fact]
    public void BindReportsMissingRequiredOption()
    {
        var command = CommandBuilder.Create("acme.build", "build")
            .Option("name", option => option.Takes(ValueTypeRef.String).Required())
            .Build();

        var result = Bind(command, new JsonObject());

        Assert.True(result.HasErrors);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.MissingRequiredOption, diagnostic.Code);
        Assert.Equal("name", diagnostic.Target);
    }

    [Fact]
    public void BindReportsMissingRequiredArgument()
    {
        var command = CommandBuilder.Create("acme.build", "build")
            .Argument("project", argument => argument.Required())
            .Build();

        var result = Bind(command, new JsonObject());

        Assert.True(result.HasErrors);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.MissingRequiredArgument, diagnostic.Code);
        Assert.Equal("project", diagnostic.Target);
    }

    [Fact]
    public void BindReportsAnOptionalPositionalGap()
    {
        var command = CommandBuilder.Create("acme.build", "build")
            .Argument("first", argument => argument.Optional())
            .Argument("second", argument => argument.Optional())
            .Build();

        var result = Bind(command, new JsonObject { ["second"] = "only" });

        Assert.True(result.HasErrors);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.MissingRequiredArgument, diagnostic.Code);
        Assert.Equal("first", diagnostic.Target);
        Assert.Contains("before 'second'", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindReportsUnknownPropertyWithSuggestions()
    {
        var command = CommandBuilder.Create("acme.build", "build")
            .Option("name", option => option.Takes(ValueTypeRef.String))
            .Build();

        var result = Bind(command, new JsonObject { ["nam"] = "Ada" });

        Assert.True(result.HasErrors);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.UnknownOption, diagnostic.Code);
        Assert.Equal("nam", diagnostic.Target);
        Assert.Contains("name", diagnostic.Suggestions);
    }

    [Fact]
    public void BindReportsAllowedValueAndJsonKindFailuresWithStableCodes()
    {
        var command = CommandBuilder.Create("acme.run", "run")
            .Option("mode", option => option
                .Takes(ValueTypeRef.String)
                .AllowedValues("fast", "safe"))
            .Option("count", option => option.Takes(ValueTypeRef.Int32))
            .Option("flag")
            .Build();

        var allowed = Bind(command, new JsonObject { ["mode"] = "slow" });
        var allowedDiagnostic = Assert.Single(allowed.Diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidValue, allowedDiagnostic.Code);
        Assert.Equal("mode", allowedDiagnostic.Target);
        Assert.Contains("not one of fast, safe", allowedDiagnostic.Message, StringComparison.Ordinal);

        var kind = Bind(command, new JsonObject { ["count"] = "many" });
        var kindDiagnostic = Assert.Single(kind.Diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidValue, kindDiagnostic.Code);
        Assert.Equal("count", kindDiagnostic.Target);
        Assert.Contains("an integer", kindDiagnostic.Message, StringComparison.Ordinal);

        var flag = Bind(command, new JsonObject { ["flag"] = "yes" });
        var flagDiagnostic = Assert.Single(flag.Diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidValue, flagDiagnostic.Code);
        Assert.Equal("flag", flagDiagnostic.Target);
        Assert.Contains("a boolean", flagDiagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindSupportsNegatableAndRepeatableFlags()
    {
        var command = CommandBuilder.Create("acme.build", "build")
            .Option("dry-run", option => option.Negatable())
            .Option("verbose", option => option.Repeatable())
            .Option("cache")
            .Build();

        var negated = Bind(command, new JsonObject { ["dry-run"] = false });
        Assert.True(negated.Values.WasSpecified("dry-run"));
        Assert.Equal(ValueSource.CommandLine, negated.Values.GetSource("dry-run"));
        Assert.False(negated.Values.GetValue<bool>("dry-run"));

        var repeated = Bind(command, new JsonObject { ["verbose"] = 3 });
        Assert.Equal(3, repeated.Values.GetOccurrenceCount("verbose"));
        Assert.True(repeated.Values.GetValue<bool>("verbose"));

        var omitted = Bind(command, new JsonObject { ["cache"] = false });
        Assert.False(omitted.Values.WasSpecified("cache"));
        Assert.Equal(ValueSource.None, omitted.Values.GetSource("cache"));
    }

    [Fact]
    public void BindSupportsPassthroughAndDashLikePositionals()
    {
        var command = CommandBuilder.Create("acme.wrap", "wrap")
            .Option("known")
            .Argument("file", argument => argument.Required())
            .AllowUnmatchedTokens()
            .Build();

        var result = Bind(
            command,
            new JsonObject
            {
                ["known"] = true,
                ["file"] = "--strange",
                ["passthrough"] = new JsonArray("--extra", "tail"),
            });

        Assert.False(result.HasErrors);
        Assert.True(result.Values.HasFlag("known"));
        Assert.Equal("--strange", result.Values.GetValue<string>("file"));
        Assert.Contains("--extra", result.Values.UnparsedTokens);
        Assert.Contains("tail", result.Values.UnparsedTokens);
    }

    [Fact]
    public void BindReportsConflictsAndUnsatisfiedDependencies()
    {
        var command = CommandBuilder.Create("acme.build", "build")
            .Option("jobs", option => option
                .Takes(ValueTypeRef.Int32)
                .ConflictsWith("serial"))
            .Option("serial", option => option.ConflictsWith("jobs"))
            .Option("a", option => option.Takes(ValueTypeRef.String))
            .Option("b", option => option.Takes(ValueTypeRef.String).DependsOn("a"))
            .Build();

        var conflict = Bind(command, new JsonObject { ["jobs"] = 4, ["serial"] = true });
        Assert.Contains(conflict.Diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCodes.ConflictingOptions
            && diagnostic.Message.Contains("'--jobs'", StringComparison.Ordinal)
            && diagnostic.Message.Contains("'--serial'", StringComparison.Ordinal));

        var dependency = Bind(command, new JsonObject { ["b"] = "x" });
        var dependencyDiagnostic = Assert.Single(dependency.Diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCodes.UnsatisfiedDependency);
        Assert.Contains("'--a'", dependencyDiagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindAcceptsJsonElementJsonObjectAndPropertyMapsEqually()
    {
        var command = CommandBuilder.Create("acme.build", "build")
            .Option("jobs", option => option.Takes(ValueTypeRef.Int32).Default(1))
            .Option("tag", option => option.Takes(ValueTypeRef.String).Repeatable())
            .Argument("project", argument => argument.Required())
            .Build();

        using var document = JsonDocument.Parse("""{"jobs":5,"tag":["a","b"],"project":"app.csproj"}""");
        var fromElement = Bind(command, document.RootElement);
        var fromObject = Bind(command, new JsonObject
        {
            ["jobs"] = 5,
            ["tag"] = new JsonArray("a", "b"),
            ["project"] = "app.csproj",
        });
        var fromMap = Bind(command, new Dictionary<string, JsonNode?>
        {
            ["jobs"] = JsonValue.Create(5),
            ["tag"] = new JsonArray("a", "b"),
            ["project"] = JsonValue.Create("app.csproj"),
        });

        foreach (var result in new[] { fromElement, fromObject, fromMap })
        {
            Assert.False(result.HasErrors);
            Assert.Equal(5, result.Values.GetValue<int>("jobs"));
            Assert.Equal(["a", "b"], result.Values.GetValues<string>("tag"));
            Assert.Equal("app.csproj", result.Values.GetValue<string>("project"));
        }
    }

    [Fact]
    public void BindRejectsNonObjectJsonElement()
    {
        using var document = JsonDocument.Parse("[1, 2]");

        Assert.Throws<ArgumentException>(() =>
            StructuredInvocation.Bind(SampleCommand(), document.RootElement));
    }

    [Fact]
    public void BindUsesCatalogRecursiveOptions()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.root",
                command => command
                    .Option("verbose", option => option.Recursive())
                    .Subcommand("acme.root.child", "child", child => child
                        .Argument("path", argument => argument.Required())),
                context => 0)
            .Handler("acme.root.child", context => 0)
            .Build();

        var result = StructuredInvocation.Bind(
            application.Catalog,
            new CommandId("acme.root.child"),
            new JsonObject { ["verbose"] = true, ["path"] = "file.txt" });

        Assert.False(result.HasErrors);
        Assert.True(result.Values.HasFlag("verbose"));
        Assert.Equal("file.txt", result.Values.GetValue<string>("path"));
    }

    [Fact]
    public void BindReportsUnknownCatalogCommand()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command("acme.ping", command => command.Summary("Ping."), context => 0)
            .Build();

        var result = StructuredInvocation.Bind(
            application.Catalog,
            new CommandId("acme.missing"),
            new JsonObject());

        Assert.True(result.HasErrors);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.UnknownCommand, diagnostic.Code);
        Assert.Equal("acme.missing", diagnostic.Target);
    }

    [Fact]
    public void BindMatchesEquivalentArgvBinding()
    {
        var command = CommandBuilder.Create("acme.build", "build")
            .Option("configuration", option => option
                .Takes(ValueTypeRef.String)
                .AllowedValues("debug", "release")
                .Default("debug"))
            .Option("jobs", option => option
                .Takes(ValueTypeRef.Int32)
                .Default(1))
            .Option("dry-run", option => option.Negatable())
            .Option("verbose", option => option.Repeatable())
            .Option("tag", option => option.Takes(ValueTypeRef.String).Repeatable())
            .Argument("project", argument => argument.Required())
            .Argument("extras", argument => argument.Many(0, 3))
            .Build();

        var options = new StructuredInvocationOptions
        {
            Binding = new BindingOptions { EnvironmentVariableReader = static _ => null },
        };

        var structured = StructuredInvocation.Bind(
            command,
            new JsonObject
            {
                ["configuration"] = "RELEASE",
                ["jobs"] = 8,
                ["dry-run"] = false,
                ["verbose"] = 2,
                ["tag"] = new JsonArray("one", "two"),
                ["project"] = "app.csproj",
                ["extras"] = new JsonArray("a", "b"),
            },
            options);

        var parse = ArgumentParser.Parse(
            command,
            [
                "--configuration=RELEASE",
                "--jobs=8",
                "--no-dry-run",
                "--verbose",
                "--verbose",
                "--tag=one",
                "--tag=two",
                "app.csproj",
                "a",
                "b",
            ]);
        var argv = ValueBinder.Bind(parse, options.Binding);

        AssertDiagnosticsEqual([.. parse.Diagnostics, .. argv.Diagnostics], structured.Diagnostics);
        AssertValuesEqual(argv.Values, structured.Values);
        Assert.False(structured.HasErrors);
    }

    [Fact]
    public void BindDiagnosticsMatchEquivalentArgvDiagnostics()
    {
        var command = CommandBuilder.Create("acme.build", "build")
            .Option("a", option => option.Takes(ValueTypeRef.String))
            .Option("b", option => option.Takes(ValueTypeRef.String).DependsOn("a"))
            .Option("mode", option => option
                .Takes(ValueTypeRef.String)
                .AllowedValues("fast", "safe"))
            .Build();

        var options = new StructuredInvocationOptions
        {
            Binding = new BindingOptions { EnvironmentVariableReader = static _ => null },
        };

        var structured = StructuredInvocation.Bind(
            command,
            new JsonObject { ["b"] = "x", ["mode"] = "slow" },
            options);

        var parse = ArgumentParser.Parse(command, ["--b=x", "--mode=slow"]);
        var argv = ValueBinder.Bind(parse, options.Binding);

        AssertDiagnosticsEqual([.. parse.Diagnostics, .. argv.Diagnostics], structured.Diagnostics);
        Assert.True(structured.HasErrors);
        Assert.Contains(structured.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.UnsatisfiedDependency);
        Assert.Contains(structured.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.InvalidValue);
    }

    // ---- Execution -------------------------------------------------------------------------

    [Fact]
    public async Task StructuredExecutionMatchesEquivalentArgvEnvelope()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.build",
                command => command
                    .Option("configuration", option => option
                        .Takes(ValueTypeRef.String)
                        .AllowedValues("debug", "release")
                        .Default("debug"))
                    .Option("jobs", option => option
                        .Takes(ValueTypeRef.Int32)
                        .Default(1))
                    .Option("dry-run", option => option.Negatable())
                    .Argument("project", argument => argument.Required()),
                context =>
                {
                    context.Output.WriteLine("building");
                    context.Output.AddData("configuration", context.Values.GetValueOrDefault<string>("configuration"));
                    context.Output.AddData("jobs", context.Values.GetValueOrDefault<int>("jobs"));
                    context.Output.AddData("dry-run", context.Values.HasFlag("dry-run"));
                    context.Output.AddData("project", context.Values.GetValueOrDefault<string>("project"));
                    return 0;
                })
            .Build();

        var arguments = new JsonObject
        {
            ["configuration"] = "RELEASE",
            ["jobs"] = 8,
            ["dry-run"] = false,
            ["project"] = "app.csproj",
        };

        var structured = await application.ExecuteAsync(
            new CommandId("acme.build"),
            arguments,
            cancellationToken: TestContext.Current.CancellationToken);
        var argv = await application.ExecuteAsync(
            ["build", "--configuration=RELEASE", "--jobs=8", "--no-dry-run", "app.csproj"],
            TestContext.Current.CancellationToken);

        Assert.True(structured.IsSuccess);
        Assert.Equal(argv.ExitCode, structured.ExitCode);
        Assert.True(JsonNode.DeepEquals(argv.Envelope.ToJson(), structured.Envelope.ToJson()));
        Assert.Equal(argv.Text, structured.Text);
        Assert.Equal("release", (string?)structured.Envelope.Data?["configuration"]);
        Assert.Equal(8, (int?)structured.Envelope.Data?["jobs"]);
        Assert.False((bool?)structured.Envelope.Data?["dry-run"]);
        Assert.Equal("app.csproj", (string?)structured.Envelope.Data?["project"]);
    }

    [Fact]
    public async Task StructuredExecutionReturnsUsageEnvelopeForShapeErrorsWithoutRunningHandler()
    {
        var ran = false;
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.run",
                command => command
                    .Option("name", option => option.Takes(ValueTypeRef.String).Required()),
                context =>
                {
                    ran = true;
                    return 0;
                })
            .Build();

        var result = await application.ExecuteAsync(
            new CommandId("acme.run"),
            new JsonObject { ["nam"] = "Ada" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(ran);
        Assert.Equal(ExitCodes.UsageError, result.ExitCode);
        Assert.Equal(ExecutionStatus.UsageError, result.Envelope.Status);
        Assert.Equal("acme.run", result.Envelope.CommandId?.Value);
        Assert.Null(result.Envelope.Data);
        Assert.Empty(result.Envelope.NextCommands);
        var diagnostic = Assert.Single(result.Envelope.Diagnostics);
        Assert.Equal(DiagnosticCodes.UnknownOption, diagnostic.Code);
        Assert.Equal("nam", diagnostic.Target);
        Assert.Contains("name", diagnostic.Suggestions);
    }

    [Fact]
    public async Task StructuredExecutionReportsUnknownCommandId()
    {
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command("acme.ping", command => command.Summary("Ping."), context => 0)
            .Build();

        var result = await application.ExecuteAsync(
            new CommandId("acme.missing"),
            new JsonObject(),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, result.ExitCode);
        Assert.Equal(ExecutionStatus.UsageError, result.Envelope.Status);
        Assert.Null(result.Envelope.Command);
        Assert.Null(result.Envelope.CommandId);
        var diagnostic = Assert.Single(result.Envelope.Diagnostics);
        Assert.Equal(DiagnosticCodes.UnknownCommand, diagnostic.Code);
        Assert.Equal("acme.missing", diagnostic.Target);
    }

    [Fact]
    public async Task StructuredExecutionPreservesDiagnosticDetails()
    {
        using var detailsDocument = JsonDocument.Parse("""{"field":"name","constraint":"required"}""");
        var details = detailsDocument.RootElement.Clone();
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.run",
                command => command.Summary("Run."),
                context =>
                {
                    context.Output.WriteDiagnostic(new Diagnostic
                    {
                        Code = DiagnosticCodes.ValidationFailed,
                        Severity = DiagnosticSeverity.Warning,
                        Message = "Name is required.",
                        Target = "name",
                        Details = details,
                    });
                    return 0;
                })
            .Build();

        var result = await application.ExecuteAsync(
            new CommandId("acme.run"),
            new JsonObject(),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        var diagnostic = Assert.Single(result.Envelope.Diagnostics);
        Assert.Equal("required", diagnostic.Details!.Value.GetProperty("constraint").GetString());
        var json = JsonNode.Parse(result.Envelope.ToJsonString())!.AsObject();
        Assert.Equal("required", (string?)json["diagnostics"]![0]!["details"]!["constraint"]);
    }

    [Fact]
    public async Task StructuredExecutionWorksOnDynamicApplicationWithJsonElement()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.echo", "echo")
            .Option("loud", option => option.Negatable())
            .Argument("text", argument => argument.Required())
            .ToContribution("acme"));

        var application = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
        });
        application.Handlers.Add(new CommandId("acme.echo"), context =>
        {
            var text = context.Values.GetValue<string>("text");
            context.Output.AddData("text", text);
            context.Output.AddData("loud", context.Values.HasFlag("loud"));
            return 0;
        });

        using var document = JsonDocument.Parse("""{"loud":false,"text":"hello"}""");
        var result = await application.ExecuteAsync(
            new CommandId("acme.echo"),
            document.RootElement,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal("echo", result.Envelope.Command);
        Assert.Equal("hello", (string?)result.Envelope.Data?["text"]);
        Assert.False((bool?)result.Envelope.Data?["loud"]);
    }

    [Fact]
    public void BindRepresentsOptionalValueBareAndAttachedFormsAndMatchesArgv()
    {
        var command = CommandBuilder.Create("acme.run", "run")
            .Option("pager", option => option.TakesOptional(ValueTypeRef.String).Default("auto"))
            .Build();
        var options = new StructuredInvocationOptions
        {
            Binding = new BindingOptions { EnvironmentVariableReader = static _ => null },
        };

        var bare = StructuredInvocation.Bind(command, new JsonObject { ["pager"] = new JsonArray() }, options);
        var bareArgv = ArgumentParser.Parse(command, ["--pager"]);
        Assert.False(bare.HasErrors);
        Assert.Equal(ValueBinder.Bind(bareArgv, options.Binding).Values.GetValue<string>("pager"), bare.Values.GetValue<string>("pager"));
        Assert.True(bare.Values.WasSpecified("pager"));
        Assert.Equal(ValueSource.CommandLine, bare.Values.GetSource("pager"));

        var attached = StructuredInvocation.Bind(command, new JsonObject { ["pager"] = "never" }, options);
        var attachedArray = StructuredInvocation.Bind(command, new JsonObject { ["pager"] = new JsonArray("never") }, options);
        var attachedArgv = ArgumentParser.Parse(command, ["--pager=never"]);
        Assert.False(attached.HasErrors);
        Assert.False(attachedArray.HasErrors);
        Assert.Equal("never", attached.Values.GetValue<string>("pager"));
        Assert.Equal("never", attachedArray.Values.GetValue<string>("pager"));
        Assert.Equal(ValueBinder.Bind(attachedArgv, options.Binding).Values.GetValue<string>("pager"), attached.Values.GetValue<string>("pager"));

        var tooMany = StructuredInvocation.Bind(
            command,
            new JsonObject { ["pager"] = new JsonArray("always", "never") },
            options);
        Assert.True(tooMany.HasErrors);
        var diagnostic = Assert.Single(tooMany.Diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidValue, diagnostic.Code);
        Assert.Contains("at most one value", diagnostic.Message, StringComparison.Ordinal);

        var nullValue = StructuredInvocation.Bind(command, new JsonObject { ["pager"] = null }, options);
        Assert.True(nullValue.HasErrors);
        Assert.Equal(DiagnosticCodes.InvalidValue, Assert.Single(nullValue.Diagnostics).Code);
    }

    [Fact]
    public void BindReportsOptionArgumentNameCollisionInsteadOfDroppingTheOption()
    {
        var command = new CommandDescriptor
        {
            Id = new CommandId("acme.collide"),
            Name = "collide",
            Options = [new OptionDescriptor { Name = "target", ValueType = ValueTypeRef.String, Arity = Arity.ExactlyOne }],
            Arguments = [new ArgumentDescriptor { Name = "target", Arity = Arity.ExactlyOne }],
        };

        var result = StructuredInvocation.Bind(command, new JsonObject { ["target"] = "value" });

        Assert.True(result.HasErrors);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidDescriptor, diagnostic.Code);
        Assert.Equal("target", diagnostic.Target);
        Assert.Contains("option '--target' and argument 'target'", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StructuredEarlyFailureComposesDiagnosticsRouteWarningsAndRedaction()
    {
        const string hostSecret = "host-secret-value";
        const string inputSecret = "input-secret-value";
        var descriptor = CommandBuilder.Create("acme.run", "run")
            .Option("token", option => option.Takes(ValueTypeRef.String).Secret())
            .Build() with
        {
            Visibility = CommandVisibility.Deprecated,
        };
        var application = StaticCommandLineApplication.Create(new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            HandleConsoleCancellation = false,
            Redaction = new SecretRedactor([hostSecret]),
            InitialDiagnostics =
            [
                Diagnostic.Warning(DiagnosticCodes.Preview, "Host setup mentions " + hostSecret + "."),
            ],
        })
            .Command(descriptor, context => 0)
            .Build();

        var result = await application.ExecuteAsync(
            new CommandId("acme.run"),
            new JsonObject
            {
                ["token"] = inputSecret,
                [hostSecret + "-h"] = 1,
                [inputSecret + "-i"] = 2,
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, result.ExitCode);
        Assert.Equal(ExecutionStatus.UsageError, result.Envelope.Status);
        Assert.Equal("run", result.Envelope.Command);
        Assert.Equal("acme.run", result.Envelope.CommandId?.Value);
        Assert.Null(result.Envelope.Data);
        Assert.Empty(result.Envelope.NextCommands);
        Assert.Equal(string.Empty, result.Text);

        var diagnostics = result.Envelope.Diagnostics;
        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCodes.Preview
            && diagnostic.Message.Contains("[REDACTED]", StringComparison.Ordinal)
            && !diagnostic.Message.Contains(hostSecret, StringComparison.Ordinal));
        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCodes.InvalidDescriptor
            && diagnostic.Severity == DiagnosticSeverity.Warning);
        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.Code == DiagnosticCodes.Deprecated
            && diagnostic.Severity == DiagnosticSeverity.Warning
            && diagnostic.Message.Contains("'run' is deprecated", StringComparison.Ordinal));
        Assert.Contains(diagnostics, diagnostic => diagnostic.Target == "[REDACTED]-h");
        Assert.Contains(diagnostics, diagnostic => diagnostic.Target == "[REDACTED]-i");

        var json = result.Envelope.ToJsonString();
        Assert.DoesNotContain(hostSecret, json, StringComparison.Ordinal);
        Assert.DoesNotContain(inputSecret, json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StructuredUnknownCommandFailureReportsInitialDiagnosticsAndRedactsUnknownId()
    {
        const string secret = "secret-command";
        var application = StaticCommandLineApplication.Create(new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            HandleConsoleCancellation = false,
            Redaction = new SecretRedactor([secret]),
            InitialDiagnostics = [Diagnostic.Warning(DiagnosticCodes.Preview, "Host warning.")],
        })
            .Command("acme.ping", command => command.Summary("Ping."), context => 0)
            .Build();

        var result = await application.ExecuteAsync(
            new CommandId("acme." + secret),
            new JsonObject(),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, result.ExitCode);
        Assert.Equal(ExecutionStatus.UsageError, result.Envelope.Status);
        Assert.Null(result.Envelope.Command);
        Assert.Null(result.Envelope.CommandId);
        Assert.Null(result.Envelope.Data);
        Assert.Empty(result.Envelope.NextCommands);
        Assert.Contains(result.Envelope.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.Preview);
        var unknown = Assert.Single(result.Envelope.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.UnknownCommand);
        Assert.Equal("acme.[REDACTED]", unknown.Target);
        Assert.DoesNotContain(secret, result.Envelope.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsyncJsonElementClonesInputBeforeAwaitingCatalog()
    {
        var contribution = CommandBuilder.Create("acme.echo", "echo")
            .Argument("text", argument => argument.Required())
            .ToContribution("acme");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new CommandRegistry();
        registry.RegisterSource(new StubProvider("acme", contribution)
        {
            Behaviour = async _ =>
            {
                await gate.Task.ConfigureAwait(false);
                return [contribution];
            },
        });
        var application = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            HandleConsoleCancellation = false,
        });
        application.Handlers.Add(new CommandId("acme.echo"), context =>
        {
            context.Output.AddData("text", context.Values.GetValue<string>("text"));
            return 0;
        });

        var document = JsonDocument.Parse("""{"text":"hello"}""");
        var pending = application.ExecuteAsync(
            new CommandId("acme.echo"),
            document.RootElement,
            cancellationToken: TestContext.Current.CancellationToken);
        document.Dispose();
        gate.SetResult();
        var result = await pending;

        Assert.True(result.IsSuccess);
        Assert.Equal("hello", (string?)result.Envelope.Data?["text"]);
    }

    // ---- Collisions, partitions, duplicates, cancellation, and early secrets ----------------

    [Fact]
    public async Task StructuredExecutionBindsArgumentsNamedLikeInjectedStandardOptions()
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.echo",
                command => command
                    .Argument("help", argument => argument.Required())
                    .Argument("version", argument => argument.Required())
                    .Argument("json", argument => argument.Required())
                    .Argument("no-color", argument => argument.Required()),
                context =>
                {
                    seen["help"] = context.Values.GetValue<string>("help");
                    seen["version"] = context.Values.GetValue<string>("version");
                    seen["json"] = context.Values.GetValue<string>("json");
                    seen["no-color"] = context.Values.GetValue<string>("no-color");
                    return 0;
                })
            .Build();

        var result = await application.ExecuteAsync(
            new CommandId("acme.echo"),
            new JsonObject
            {
                ["help"] = "h",
                ["version"] = "v",
                ["json"] = "j",
                ["no-color"] = "n",
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal("h", seen["help"]);
        Assert.Equal("v", seen["version"]);
        Assert.Equal("j", seen["json"]);
        Assert.Equal("n", seen["no-color"]);
    }

    [Fact]
    public async Task StructuredExecutionResolvesArgumentOverGlobalOptionWithDefault()
    {
        string? seen = null;
        var application = StaticCommandLineApplication.Create(new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            HandleConsoleCancellation = false,
            Parser = ParserOptions.Default with
            {
                GlobalOptions =
                [
                    new OptionDescriptor
                    {
                        Name = "target",
                        ValueType = ValueTypeRef.String,
                        Arity = Arity.ExactlyOne,
                        DefaultValue = "global-default",
                    },
                ],
            },
        })
            .Command(
                "acme.run",
                command => command.Argument("target", argument => argument.Required()),
                context =>
                {
                    seen = context.Values.GetValue<string>("target");
                    return 0;
                })
            .Build();

        var result = await application.ExecuteAsync(
            new CommandId("acme.run"),
            new JsonObject { ["target"] = "local" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal("local", seen);
    }

    [Fact]
    public async Task StructuredExecutionResolvesArgumentOverInheritedRecursiveOption()
    {
        string? seen = null;
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.repo",
                command => command
                    .Option("target", option => option
                        .Takes(ValueTypeRef.String)
                        .Recursive()
                        .Default("parent-default"))
                    .Subcommand(
                        "acme.repo.sync",
                        "sync",
                        sync => sync.Argument("target", argument => argument.Required())),
                context => 0)
            .Handler("acme.repo.sync", context =>
            {
                seen = context.Values.GetValue<string>("target");
                return 0;
            })
            .Build();

        var result = await application.ExecuteAsync(
            new CommandId("acme.repo.sync"),
            new JsonObject { ["target"] = "local" },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal("local", seen);
    }

    [Fact]
    public void BindRejectsCommandDeclaredArgumentCollisionEvenWhenInjectedGlobalsExist()
    {
        var descriptor = new CommandDescriptor
        {
            Id = new CommandId("acme.collide"),
            Name = "collide",
            Options =
            [
                new OptionDescriptor
                {
                    Name = "version",
                    ValueType = ValueTypeRef.String,
                    Arity = Arity.ExactlyOne,
                },
            ],
            Arguments = [new ArgumentDescriptor { Name = "version", Arity = Arity.ExactlyOne }],
        };

        var result = StructuredInvocation.Bind(descriptor, new JsonObject { ["version"] = "v" });

        Assert.True(result.HasErrors);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidDescriptor, diagnostic.Code);
        Assert.Equal("version", diagnostic.Target);
    }

    [Fact]
    public void BindSplitsRepeatableMultiValueRangeFeasibly()
    {
        var command = CommandBuilder.Create("acme.run", "run")
            .Option("item", option => option
                .TakesMany(ValueTypeRef.String, 3, 4)
                .Repeatable())
            .Build();
        var values = new[] { "a", "b", "c", "d", "e", "f", "g", "h", "i" };

        var result = Bind(
            command,
            new JsonObject { ["item"] = new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()) });

        Assert.False(result.HasErrors);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(values, result.Values.GetValues<string>("item"));

        var ten = Bind(
            command,
            new JsonObject
            {
                ["item"] = new JsonArray(values.Append("j").Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            });
        Assert.False(ten.HasErrors);
        Assert.Equal(values.Append("j"), ten.Values.GetValues<string>("item"));

        var infeasible = Bind(
            command,
            new JsonObject
            {
                ["item"] = new JsonArray(values.Take(5).Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()),
            });
        Assert.True(infeasible.HasErrors);
        var diagnostic = Assert.Single(infeasible.Diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidValue, diagnostic.Code);
        Assert.Equal("item", diagnostic.Target);
        Assert.Contains("cannot be split", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BindDetectsDuplicateJsonPropertiesLikeArgv()
    {
        var command = CommandBuilder.Create("acme.run", "run")
            .Option("jobs", option => option.Takes(ValueTypeRef.Int32))
            .Option("tag", option => option.Takes(ValueTypeRef.String).Repeatable())
            .Build();

        using var nonStrictDocument = JsonDocument.Parse(
            """{"jobs":1,"jobs":2,"tag":["a"],"tag":["b"]}""");
        var nonStrict = StructuredInvocation.Bind(command, nonStrictDocument.RootElement, HermeticOptions());
        Assert.False(nonStrict.HasErrors);
        Assert.Empty(nonStrict.Diagnostics);
        Assert.Equal(2, nonStrict.Values.GetValue<int>("jobs"));
        Assert.Equal(["a", "b"], nonStrict.Values.GetValues<string>("tag"));

        using var strictDocument = JsonDocument.Parse("""{"jobs":1,"jobs":2}""");
        var strict = StructuredInvocation.Bind(
            command,
            strictDocument.RootElement,
            new StructuredInvocationOptions
            {
                Parser = ParserOptions.Default with { StrictRepeats = true },
                Binding = new BindingOptions { EnvironmentVariableReader = static _ => null },
            });
        Assert.True(strict.HasErrors);
        var repeated = Assert.Single(strict.Diagnostics);
        Assert.Equal(DiagnosticCodes.RepeatedOption, repeated.Code);
        Assert.Equal("jobs", repeated.Target);
        Assert.Contains("only once", repeated.Message, StringComparison.Ordinal);

        using var unknownDocument = JsonDocument.Parse("""{"extra":1,"extra":2}""");
        var unknown = StructuredInvocation.Bind(command, unknownDocument.RootElement, HermeticOptions());
        Assert.True(unknown.HasErrors);
        var diagnostic = Assert.Single(unknown.Diagnostics);
        Assert.Equal(DiagnosticCodes.UnknownOption, diagnostic.Code);
        Assert.Equal("extra", diagnostic.Target);
    }

    [Fact]
    public void BindRejectsDuplicateArgumentAndPassthroughJsonProperties()
    {
        var command = CommandBuilder.Create("acme.wrap", "wrap")
            .Argument("project", argument => argument.Required())
            .AllowUnmatchedTokens()
            .Build();

        using var argumentDocument = JsonDocument.Parse("""{"project":"a","project":"b"}""");
        var argumentResult = StructuredInvocation.Bind(
            command, argumentDocument.RootElement, HermeticOptions());
        Assert.True(argumentResult.HasErrors);
        var argumentDiagnostic = Assert.Single(argumentResult.Diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidValue, argumentDiagnostic.Code);
        Assert.Equal("project", argumentDiagnostic.Target);
        Assert.Contains("more than once", argumentDiagnostic.Message, StringComparison.Ordinal);

        using var passthroughDocument = JsonDocument.Parse(
            """{"project":"a","passthrough":["x"],"passthrough":["y"]}""");
        var passthroughResult = StructuredInvocation.Bind(
            command, passthroughDocument.RootElement, HermeticOptions());
        Assert.True(passthroughResult.HasErrors);
        var passthroughDiagnostic = Assert.Single(passthroughResult.Diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidValue, passthroughDiagnostic.Code);
        Assert.Equal("passthrough", passthroughDiagnostic.Target);
        Assert.Contains("more than once", passthroughDiagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StructuredExecutionReportsStrictDuplicateJsonOption()
    {
        var application = StaticCommandLineApplication.Create(new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            HandleConsoleCancellation = false,
            Parser = ParserOptions.Default with { StrictRepeats = true },
        })
            .Command(
                "acme.run",
                command => command.Option("jobs", option => option.Takes(ValueTypeRef.Int32)),
                context => 0)
            .Build();

        using var document = JsonDocument.Parse("""{"jobs":1,"jobs":2}""");
        var result = await application.ExecuteAsync(
            new CommandId("acme.run"),
            document.RootElement,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, result.ExitCode);
        Assert.Equal(ExecutionStatus.UsageError, result.Envelope.Status);
        var diagnostic = Assert.Single(result.Envelope.Diagnostics);
        Assert.Equal(DiagnosticCodes.RepeatedOption, diagnostic.Code);
        Assert.Equal("jobs", diagnostic.Target);
    }

    [Fact]
    public async Task StructuredExecuteAsyncReturnsCancelledResultForPreCancelledToken()
    {
        const string secret = "initial-secret";
        var ran = false;
        var application = StaticCommandLineApplication.Create(new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            Redaction = new SecretRedactor([secret]),
            InitialDiagnostics = [Diagnostic.Warning(DiagnosticCodes.Preview, "Host warning " + secret)],
        })
            .Command(
                "acme.run",
                command => command.Summary("Run."),
                context =>
                {
                    ran = true;
                    return 0;
                })
            .Build();
        using var source = new CancellationTokenSource();
        source.Cancel();

        var result = await application.ExecuteAsync(
            new CommandId("acme.run"),
            new JsonObject(),
            cancellationToken: source.Token);

        Assert.False(ran);
        Assert.Equal(ExitCodes.Cancelled, result.ExitCode);
        Assert.Equal(ExecutionStatus.Cancelled, result.Envelope.Status);
        Assert.Contains(result.Envelope.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.Cancelled);
        Assert.Contains(
            result.Envelope.Diagnostics,
            diagnostic => diagnostic.Code == DiagnosticCodes.Preview
                && diagnostic.Message.Contains("[REDACTED]", StringComparison.Ordinal)
                && !diagnostic.Message.Contains(secret, StringComparison.Ordinal));
        Assert.DoesNotContain(secret, result.Envelope.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StructuredExecuteAsyncReturnsCancelledResultWhenCancelledDuringCatalogRetrieval()
    {
        var contribution = CommandBuilder.Create("acme.echo", "echo")
            .Argument("text", argument => argument.Required())
            .ToContribution("acme");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var registry = new CommandRegistry();
        registry.RegisterSource(new StubProvider("acme", contribution)
        {
            Behaviour = async cancellationToken =>
            {
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                return [contribution];
            },
        });
        // HandleConsoleCancellation defaults to true: structured preflight shares the linked
        // console-cancellation scope argv uses, so an interrupt during catalog retrieval returns
        // the documented cancelled result rather than faulting.
        var application = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
        });
        var ran = false;
        application.Handlers.Add(new CommandId("acme.echo"), context =>
        {
            ran = true;
            return 0;
        });
        using var source = new CancellationTokenSource();
        var pending = application.ExecuteAsync(
            new CommandId("acme.echo"),
            new JsonObject { ["text"] = "hello" },
            cancellationToken: source.Token);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        source.Cancel();
        var result = await pending;

        Assert.False(ran);
        Assert.Equal(ExitCodes.Cancelled, result.ExitCode);
        Assert.Equal(ExecutionStatus.Cancelled, result.Envelope.Status);
        var diagnostic = Assert.Single(result.Envelope.Diagnostics);
        Assert.Equal(DiagnosticCodes.Cancelled, diagnostic.Code);
    }

    [Fact]
    public async Task StructuredEarlyFailureRejectsOversizedSecretAndSuppressesUnsafeDiagnostics()
    {
        const string normalSecret = "normal-secret-value";
        var oversized = new string('x', SecretRedactor.MaxSecretLength + 1);
        var ran = false;
        var descriptor = CommandBuilder.Create("acme.run", "run")
            .Option("token", option => option.Takes(ValueTypeRef.String).Secret())
            .Option("other", option => option.Takes(ValueTypeRef.String).Secret())
            .Argument("project", argument => argument.Required())
            .Build() with
        {
            Visibility = CommandVisibility.Deprecated,
            DeprecationMessage = "Use next.",
        };
        var application = StaticCommandLineApplication.Create(new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            HandleConsoleCancellation = false,
        })
            .Command(descriptor, context =>
            {
                ran = true;
                return 0;
            })
            .Build();

        var result = await application.ExecuteAsync(
            new CommandId("acme.run"),
            new JsonObject
            {
                ["token"] = oversized,
                ["other"] = normalSecret,
                [normalSecret + "-property"] = 1,
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(ran);
        Assert.Equal(ExitCodes.UsageError, result.ExitCode);
        Assert.Equal(ExecutionStatus.UsageError, result.Envelope.Status);
        var diagnostic = Assert.Single(result.Envelope.Diagnostics);
        Assert.Equal(DiagnosticCodes.SecretRejected, diagnostic.Code);
        Assert.Equal("run", diagnostic.Target);
        Assert.DoesNotContain(
            result.Envelope.Diagnostics,
            item => item.Code == DiagnosticCodes.Deprecated);
        var json = result.Envelope.ToJsonString();
        Assert.DoesNotContain(normalSecret, json, StringComparison.Ordinal);
        Assert.DoesNotContain(oversized, json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StructuredEarlyFailureRedactsMultipleSecretsAndDefaults()
    {
        const string defaultValue = "default-secret";
        const string firstSecret = "first-input-secret";
        const string secondSecret = "second-input-secret";
        var application = StaticCommandLineApplication.Create(new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            HandleConsoleCancellation = false,
        })
            .Command(
                "acme.run",
                command => command
                    .Option("token", option => option
                        .Takes(ValueTypeRef.String)
                        .Secret()
                        .Default(defaultValue))
                    .Option("key", option => option
                        .Takes(ValueTypeRef.String)
                        .Secret())
                    .Argument("project", argument => argument.Required().Secret()),
                context => 0)
            .Build();

        var result = await application.ExecuteAsync(
            new CommandId("acme.run"),
            new JsonObject
            {
                ["token"] = firstSecret,
                ["key"] = secondSecret,
                ["project"] = "project-value",
                [firstSecret + "-" + secondSecret] = 1,
            },
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, result.ExitCode);
        var diagnostic = Assert.Single(result.Envelope.Diagnostics);
        Assert.Equal(DiagnosticCodes.UnknownOption, diagnostic.Code);
        Assert.Contains("[REDACTED]", diagnostic.Target, StringComparison.Ordinal);
        Assert.DoesNotContain(firstSecret, diagnostic.Target, StringComparison.Ordinal);
        Assert.DoesNotContain(secondSecret, diagnostic.Target, StringComparison.Ordinal);
        var json = result.Envelope.ToJsonString();
        Assert.DoesNotContain(defaultValue, json, StringComparison.Ordinal);
        Assert.DoesNotContain(firstSecret, json, StringComparison.Ordinal);
        Assert.DoesNotContain(secondSecret, json, StringComparison.Ordinal);
    }

    // ---- Helpers ---------------------------------------------------------------------------

    private static CommandDescriptor SampleCommand()
        => CommandBuilder.Create("acme.ping", "ping").Build();

    private static StructuredInvocationResult Bind(CommandDescriptor command, JsonElement arguments)
        => StructuredInvocation.Bind(command, arguments, HermeticOptions());

    private static StructuredInvocationResult Bind(CommandDescriptor command, JsonObject arguments)
        => StructuredInvocation.Bind(command, arguments, HermeticOptions());

    private static StructuredInvocationResult Bind(
        CommandDescriptor command,
        IReadOnlyDictionary<string, JsonNode?> arguments)
        => StructuredInvocation.Bind(command, arguments, HermeticOptions());

    private static StructuredInvocationOptions HermeticOptions()
        => new()
        {
            Binding = new BindingOptions { EnvironmentVariableReader = static _ => null },
        };

    private static void AssertDiagnosticsEqual(
        ImmutableArray<Diagnostic> expected,
        ImmutableArray<Diagnostic> actual)
    {
        Assert.Equal(expected.Length, actual.Length);

        for (var index = 0; index < expected.Length; index++)
        {
            var left = expected[index];
            var right = actual[index];
            Assert.Equal(left.Code, right.Code);
            Assert.Equal(left.Severity, right.Severity);
            Assert.Equal(left.Message, right.Message);
            Assert.Equal(left.Target, right.Target);
            Assert.Equal(left.TokenIndex, right.TokenIndex);
            Assert.Equal(left.Suggestions, right.Suggestions);
            Assert.Equal(left.Details?.GetRawText(), right.Details?.GetRawText());
        }
    }

    private static void AssertValuesEqual(IParsedValues expected, IParsedValues actual)
    {
        Assert.Equal(expected.Names, actual.Names);
        Assert.Equal(expected.UnparsedTokens, actual.UnparsedTokens);

        foreach (var name in expected.Names)
        {
            Assert.Equal(expected.GetSource(name), actual.GetSource(name));
            Assert.Equal(expected.GetOccurrenceCount(name), actual.GetOccurrenceCount(name));
            Assert.Equal(expected.WasSpecified(name), actual.WasSpecified(name));

            var expectedValues = expected.GetRawValues(name);
            var actualValues = actual.GetRawValues(name);
            Assert.Equal(expectedValues.Count, actualValues.Count);

            for (var index = 0; index < expectedValues.Count; index++)
            {
                Assert.Equal(expectedValues[index], actualValues[index]);
            }

            Assert.Equal(expected.TryGetRawValue(name, out var expectedValue), actual.TryGetRawValue(name, out var actualValue));
            Assert.Equal(expectedValue, actualValue);
        }
    }
}
