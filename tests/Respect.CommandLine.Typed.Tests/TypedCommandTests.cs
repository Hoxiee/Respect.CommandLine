using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Respect.CommandLine.Typed;
using Xunit;

namespace Respect.CommandLine.Typed.Tests;

public sealed class TypedCommandTests
{
    [Fact]
    public void DescriptorMapsEveryDeclaredAttribute()
    {
        var descriptor = KitchenArgs.Descriptor;

        Assert.Equal(new CommandId("tests.kitchen"), descriptor.Id);
        Assert.Equal("kitchen", descriptor.Name);
        Assert.Equal(["kitchen-cmd"], descriptor.Aliases);
        Assert.Equal("Kitchen sink command.", descriptor.Summary);
        Assert.Equal("Exercises every descriptor field.", descriptor.Description);
        Assert.Equal("1.0", descriptor.Since);
        Assert.Equal("tools", descriptor.Group);
        Assert.Equal(3, descriptor.Order);
        Assert.Equal("tests.payload", descriptor.PayloadType);
        Assert.NotNull(descriptor.OutputSchema);
        var outputSchema = JsonNode.Parse(descriptor.OutputSchema!)!.AsObject();
        Assert.Equal("object", (string?)outputSchema["type"]);
        var outputProperties = outputSchema["properties"]!.AsObject();
        Assert.Contains("name", outputProperties);
        Assert.Contains("total_count", outputProperties);
        Assert.Contains("tags", outputProperties);
        Assert.DoesNotContain("ignored", outputProperties);
        Assert.Equal("integer", (string?)outputProperties["total_count"]!["type"]);
        Assert.Equal("array", (string?)outputProperties["tags"]!["type"]);
        Assert.Equal("string", (string?)outputProperties["tags"]!["items"]!["type"]);
        var outputRequired = outputSchema["required"]!.AsArray().Select(node => (string?)node).ToArray();
        Assert.Contains("name", outputRequired);
        Assert.Equal(CommandExecutionMode.ReadOnly, descriptor.Execution);
        Assert.Equal(CommandEffect.FileRead | CommandEffect.Network, descriptor.Effects);
        Assert.True(descriptor.AllowUnmatchedTokens);
        Assert.Equal(2, descriptor.Examples.Length);
        Assert.Equal("tests kitchen --output out target", descriptor.Examples[1].CommandLine);
        Assert.Equal("Writes output.", descriptor.Examples[1].Description);

        Assert.Equal(4, descriptor.Options.Length);
        var output = descriptor.FindOption("output")!;
        Assert.Equal('o', output.Short);
        Assert.Equal(["out"], output.Aliases);
        Assert.Equal("DIR", output.ValueName);
        Assert.Equal(new ValueTypeRef("path"), output.ValueType);
        Assert.Equal("out", output.DefaultValue);
        Assert.True(output.Hidden);
        Assert.True(output.Recursive);
        Assert.Equal("KITCHEN_OUTPUT", output.EnvironmentVariable);
        Assert.Equal(["dry-run"], output.ConflictsWith);
        Assert.Equal(["mode"], output.DependsOn);
        Assert.True(output.Secret);
        Assert.Equal(CommandEffect.FileWrite, output.Effects);
        Assert.Equal("1.1", output.Since);
        Assert.Equal(Arity.ExactlyOne, output.Arity);

        var mode = descriptor.FindOption("mode")!;
        Assert.Equal('m', mode.Short);
        Assert.True(mode.Required);
        Assert.Equal(["fast", "safe"], mode.AllowedValues);

        var tag = descriptor.FindOption("tag")!;
        Assert.Equal(["tags"], tag.Aliases);
        Assert.True(tag.Repeatable);
        Assert.Equal(new CompletionHint
        {
            Kind = CompletionKind.Values,
            Values = ["alpha", "beta"],
        }, tag.Completion);

        var dryRun = descriptor.FindOption("dry-run")!;
        Assert.True(dryRun.SupportsNegation);
        Assert.Equal(Arity.Zero, dryRun.Arity);

        Assert.Equal(2, descriptor.Arguments.Length);
        var target = descriptor.FindArgument("target")!;
        Assert.Equal("TARGET", target.ValueName);
        Assert.True(target.IsRequired);
        Assert.True(target.Secret);
        Assert.Equal(CommandEffect.FileRead, target.Effects);
        Assert.Equal("1.0", target.Since);

        var extra = descriptor.FindArgument("extra")!;
        Assert.Equal(new Arity(0, 3), extra.Arity);
        Assert.Equal("EXTRA", extra.ValueName);
        Assert.Equal("x", extra.DefaultValue);
        Assert.Equal(["x", "y"], extra.AllowedValues);
        Assert.Equal("1.2", extra.Since);

        var validation = DescriptorValidator.Validate(descriptor);
        Assert.True(validation.IsValid, validation.ToMessage());
    }

    [Fact]
    public void DescriptorRoundTripsThroughJson()
    {
        var original = KitchenArgs.Descriptor;

        var json = CommandModelJson.Serialize(original);
        var restored = CommandModelJson.Deserialize(json);

        Assert.Equal(original, restored);
        Assert.DoesNotContain("System.Type", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NestedAndPrimaryConstructorRecordsBind()
    {
        var nested = await RunStaticAsync<NestedCommands.NestedArgs>(
            ["nested", "Ada", "--count", "3", "--verbose"],
            (arguments, context) =>
            {
                Assert.Equal(3, arguments.Count);
                Assert.Equal("Ada", arguments.Name);
                Assert.True(arguments.Verbose);
                context.Output.WriteLine("nested");
            });

        Assert.Equal(ExitCodes.Success, nested.Exit);
        Assert.Equal("nested\n", nested.Stdout);

        var direct = await RunStaticAsync<NestedCommands.DirectParameterArgs>(
            ["direct", "--value", "9"],
            (arguments, context) =>
            {
                Assert.Equal(9, arguments.Value);
                context.Output.WriteLine("direct");
            });

        Assert.Equal(ExitCodes.Success, direct.Exit);
        Assert.Equal("direct\n", direct.Stdout);
    }

    [Fact]
    public void EnumBindingUsesGeneratedMapperAndRejectsUnknownToken()
    {
        var descriptor = EnumArgs.Descriptor;
        var mode = descriptor.FindOption("mode")!;
        Assert.Equal(new ValueTypeRef("string"), mode.ValueType);
        Assert.Equal(["prod", "staging", "canary"], mode.AllowedValues);
        Assert.Equal("staging", mode.DefaultValue);

        var parsed = new FakeParsedValues()
            .Single("mode", "prod")
            .Single("optional-mode", "canary")
            .Many("modes", "staging", "prod")
            .Single("wait", new Duration(30))
            .Single("delay", new Duration(5));

        Assert.True(EnumArgs.TryBind(parsed, out var arguments, out var diagnostic));
        Assert.Null(diagnostic);
        Assert.Equal(DeployMode.Production, arguments!.Mode);
        Assert.Equal(DeployMode.Canary, arguments.OptionalMode);
        Assert.Equal([DeployMode.Staging, DeployMode.Production], arguments.Modes);
        Assert.Equal(new Duration(30), arguments.Wait);
        Assert.Equal(new Duration(5), arguments.Delay);

        var invalid = new FakeParsedValues().Single("mode", "bogus");
        Assert.False(EnumArgs.TryBind(invalid, out var rejected, out var invalidDiagnostic));
        Assert.Null(rejected);
        Assert.NotNull(invalidDiagnostic);
        Assert.Equal(DiagnosticCodes.InvalidValue, invalidDiagnostic!.Code);
        Assert.Equal("mode", invalidDiagnostic.Target);

        var nullableEnum = new FakeParsedValues().Single("optional-mode", null);
        Assert.True(EnumArgs.TryBind(nullableEnum, out var nullBound, out _));
        Assert.Null(nullBound!.OptionalMode);

        var nonNullableEnum = new FakeParsedValues().Single("mode", null);
        Assert.False(EnumArgs.TryBind(nonNullableEnum, out _, out var enumNullDiagnostic));
        Assert.Equal(DiagnosticCodes.InvalidValue, enumNullDiagnostic?.Code);
        Assert.Equal("mode", enumNullDiagnostic?.Target);
    }

    [Fact]
    public void CustomConvertersAreExposedAndBound()
    {
        var descriptor = EnumArgs.Descriptor;
        var wait = descriptor.FindOption("wait")!;
        Assert.Equal(new ValueTypeRef("tests.duration"), wait.ValueType);

        Assert.Single(EnumArgs.Converters);
        var converter = Assert.IsType<DurationConverter>(EnumArgs.Converters[0]);
        Assert.Equal("tests.duration", converter.TypeName);

        var bindOnly = new FakeParsedValues().Single("wait", new Duration(12));
        Assert.True(EnumArgs.TryBind(bindOnly, out var arguments, out _));
        Assert.Equal(new Duration(12), arguments!.Wait);

        var wrongType = new FakeParsedValues().Single("wait", "12s");
        Assert.False(EnumArgs.TryBind(wrongType, out _, out var diagnostic));
        Assert.Equal(DiagnosticCodes.InvalidValue, diagnostic?.Code);
        Assert.Equal("wait", diagnostic?.Target);
    }

    [Fact]
    public void CompletionMappingEmitsStaticProviders()
    {
        var descriptor = CompletionArgs.Descriptor;

        Assert.Equal(
            new CompletionHint { Kind = CompletionKind.Values, Values = ["one", "two"] },
            descriptor.FindOption("values")!.Completion);
        Assert.Equal(
            new CompletionHint { Kind = CompletionKind.File, FilePattern = "*.json" },
            descriptor.FindOption("file")!.Completion);
        Assert.Equal(
            new CompletionHint { Kind = CompletionKind.Directory },
            descriptor.FindOption("directory")!.Completion);
        Assert.Equal(
            new CompletionHint { Kind = CompletionKind.Command },
            descriptor.FindOption("command")!.Completion);
        Assert.Equal(
            new CompletionHint { Kind = CompletionKind.Custom, Provider = "themes" },
            descriptor.FindOption("theme")!.Completion);
        Assert.Equal(
            new CompletionHint { Kind = CompletionKind.Custom, Provider = "inline" },
            descriptor.FindOption("inline-provider")!.Completion);

        Assert.Single(CompletionArgs.CompletionProviders);
        var provider = Assert.IsType<ThemeProvider>(CompletionArgs.CompletionProviders[0]);
        Assert.Equal("themes", provider.Name);
    }

    [Fact]
    public async Task PassthroughAndUnmatchedTokensAreBound()
    {
        string[]? captured = null;

        var result = await RunStaticAsync<TailArgs>(
            ["tail", "first", "--known", "value", "--unknown", "extra", "--", "after"],
            (arguments, context) =>
            {
                captured = arguments.Tail;
                Assert.Equal("first", arguments.First);
                Assert.Equal("value", arguments.Known);
                context.Output.WriteLine("tail");
            });

        Assert.Equal(ExitCodes.Success, result.Exit);
        Assert.NotNull(captured);
        Assert.Contains("--unknown", captured);
        Assert.Contains("extra", captured);
        Assert.Contains("after", captured);
    }

    [Fact]
    public async Task BinderHandlesDefaultsPrecedenceNullabilityAndCollections()
    {
        var config = new DictionaryConfigurationSource(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["name"] = "from-config",
        });
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["TEST_TYPED_NAME"] = "from-env",
        };

        BinderArgs? captured = null;
        var result = await RunStaticAsync<BinderArgs>(
            ["bind", "--tag", "a", "--tag", "b", "--alias", "x", "--alias", "y", "--level", "prod", "--verbose", "--color", "one", "two"],
            (arguments, context) =>
            {
                captured = arguments;
                context.Output.WriteLine("bound");
            },
            options => options with
            {
                EnvironmentVariableReader = name => environment.TryGetValue(name, out var value) ? value : null,
                ConfigurationSources = [config],
            });

        Assert.Equal(ExitCodes.Success, result.Exit);
        Assert.NotNull(captured);
        Assert.Equal(4, captured!.Jobs);
        Assert.Equal("from-env", captured.Name);
        Assert.Null(captured.Retries);
        Assert.True(captured.Verbose);
        Assert.True(captured.Color);
        Assert.Equal(["a", "b"], captured.Tags);
        Assert.Equal(["x", "y"], captured.Aliases);
        Assert.Equal(DeployMode.Production, captured.Level);
        Assert.Equal(["one", "two"], captured.Rest);
        Assert.Empty(captured.Raw);
        Assert.Empty(captured.RawList);
        Assert.True(captured.RawImmutable.IsEmpty);

        var passthrough = new FakeParsedValues().Unparsed("a", "b");
        Assert.True(BinderArgs.TryBind(passthrough, out var passthroughBound, out _));
        Assert.Equal(["a", "b"], passthroughBound!.Raw);
        Assert.Equal(["a", "b"], passthroughBound.RawList);
        Assert.Equal(["a", "b"], passthroughBound.RawImmutable);

        var cliWins = await RunStaticAsync<BinderArgs>(
            ["bind", "--name", "from-cli", "--retries", "3"],
            (_, _) => { },
            options => options with
            {
                EnvironmentVariableReader = name => environment.TryGetValue(name, out var value) ? value : null,
                ConfigurationSources = [config],
            });

        Assert.Equal(ExitCodes.Success, cliWins.Exit);

        var manual = new FakeParsedValues().Single("jobs", "not-an-int");
        Assert.False(BinderArgs.TryBind(manual, out var rejected, out var diagnostic));
        Assert.Null(rejected);
        Assert.Equal(DiagnosticCodes.InvalidValue, diagnostic?.Code);
        Assert.Equal("jobs", diagnostic?.Target);

        var empty = new FakeParsedValues();
        Assert.True(BinderArgs.TryBind(empty, out var defaults, out _));
        Assert.Equal(0, defaults!.Jobs);
        Assert.Null(defaults.Retries);
        Assert.Null(defaults.Color);
        Assert.Null(defaults.Level);
        Assert.Empty(defaults.Tags);
        Assert.Empty(defaults.Aliases);
        Assert.True(defaults.Rest.IsEmpty);
        Assert.Empty(defaults.Raw);

        var badElement = new FakeParsedValues().Many("tag", "ok", 42);
        Assert.False(BinderArgs.TryBind(badElement, out _, out var elementDiagnostic));
        Assert.Equal(DiagnosticCodes.InvalidValue, elementDiagnostic?.Code);
        Assert.Equal("tag", elementDiagnostic?.Target);
    }

    [Fact]
    public async Task StaticAndDynamicHostsExecuteHelpAndJson()
    {
        using var staticOut = new StringWriter();
        using var staticErr = new StringWriter();
        var staticHandler = new RecordingHandler<KitchenArgs>((arguments, context) =>
        {
            context.Output.WriteLine($"static:{arguments.Mode}");
            context.Output.AddData("target", arguments.Target);
        });

        var staticApp = StaticCommandLineApplication.Create("tests", "1.0", "Typed host.")
            .StandardOutput(staticOut)
            .StandardError(staticErr)
            .Command(KitchenArgs.Descriptor, new TypedCommandHandler<KitchenArgs>(staticHandler))
            .Build();

        var run = await staticApp.RunAsync(
            ["kitchen", "secret-target", "--mode", "fast", "--output", "out"],
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, run);
        Assert.Equal("static:fast\n", staticOut.ToString());
        Assert.Equal(1, staticHandler.Calls);

        staticOut.GetStringBuilder().Clear();
        staticErr.GetStringBuilder().Clear();

        var help = await staticApp.RunAsync(["kitchen", "--help"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, help);
        var helpText = staticOut.ToString();
        Assert.Contains("Exercises every descriptor field.", helpText);
        Assert.Contains("--mode", helpText);
        Assert.Contains("TARGET", helpText);

        staticOut.GetStringBuilder().Clear();
        staticErr.GetStringBuilder().Clear();

        var json = await staticApp.RunAsync(
            ["kitchen", "secret-target", "--mode", "safe", "--json"],
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, json);
        var envelope = JsonNode.Parse(staticOut.ToString())!;
        Assert.Equal("Success", envelope["status"]!.GetValue<string>());
        Assert.Equal(Redaction.Marker, envelope["data"]!["target"]!.GetValue<string>());
        Assert.Equal("kitchen", envelope["command"]!.GetValue<string>());

        var registry = new CommandRegistry();
        using var registration = registry.Register(new CommandContribution
        {
            Descriptor = KitchenArgs.Descriptor,
            SourceId = "tests",
        });
        using var dynamicOut = new StringWriter();
        using var dynamicErr = new StringWriter();
        var dynamicHandler = new RecordingHandler<KitchenArgs>((_, context) =>
        {
            context.Output.WriteLine("dynamic");
        });
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "dynamic",
            Version = "1.0",
            StandardOutput = dynamicOut,
            StandardError = dynamicErr,
        });
        app.Handlers.Add(KitchenArgs.Descriptor.Id, new TypedCommandHandler<KitchenArgs>(dynamicHandler));

        var dynamicRun = await app.RunAsync(
            ["kitchen", "secret-target", "--mode", "safe", "--output", "out"],
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, dynamicRun);
        Assert.Equal("dynamic\n", dynamicOut.ToString());
        Assert.Equal(1, dynamicHandler.Calls);
    }

    [Fact]
    public async Task TypedHandlerReturnsUsageErrorWhenBindingFails()
    {
        var handler = new RecordingHandler<KitchenArgs>((_, _) => { });
        var typed = new TypedCommandHandler<KitchenArgs>(handler);
        var context = new CommandContext
        {
            Descriptor = KitchenArgs.Descriptor,
            CommandPath = ["kitchen"],
            Values = new FakeParsedValues().Single("mode", "fast").Single("target", 7),
            Output = new StringOutput(),
        };

        var result = await typed.ExecuteAsync(context, TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, result.ExitCode);
        Assert.False(result.IsSuccess);
        Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidValue, result.Diagnostics[0].Code);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void BinderAcceptsNullOnlyForExplicitlyNullableReferencesAndElements()
    {
        var accepted = new FakeParsedValues()
            .Single("required-text", "value")
            .Single("nullable-text", null)
            .Many("required-array", "one")
            .Many("nullable-array", "one", null)
            .Many("required-list", "one")
            .Many("nullable-list", "one", null)
            .Many("required-immutable", "one")
            .Many("nullable-immutable", "one", null)
            .Single("required-custom", new Duration(1))
            .Single("nullable-custom", null)
            .Single("required-arg", "arg")
            .Single("nullable-arg", null);

        Assert.True(NullabilityArgs.TryBind(accepted, out var arguments, out var diagnostic));
        Assert.Null(diagnostic);
        Assert.Equal("value", arguments!.RequiredText);
        Assert.Null(arguments.NullableText);
        Assert.Equal(["one"], arguments.RequiredArray);
        Assert.Collection(arguments.NullableArray, item => Assert.Equal("one", item), item => Assert.Null(item));
        Assert.Equal(["one"], arguments.RequiredList);
        Assert.Collection(arguments.NullableList, item => Assert.Equal("one", item), item => Assert.Null(item));
        Assert.Equal(["one"], arguments.RequiredImmutable);
        Assert.Collection(arguments.NullableImmutable, item => Assert.Equal("one", item), item => Assert.Null(item));
        Assert.Null(arguments.NullableCustom);
        Assert.Null(arguments.NullableArg);

        AssertInvalidNull("required-text", new FakeParsedValues().Single("required-text", null));
        AssertInvalidNull("required-arg", new FakeParsedValues().Single("required-arg", null));
        AssertInvalidNull("required-custom", new FakeParsedValues().Single("required-custom", null));
        AssertInvalidNull("required-array", new FakeParsedValues().Many("required-array", "one", null));
        AssertInvalidNull("required-list", new FakeParsedValues().Many("required-list", (object?)null));
        AssertInvalidNull("required-immutable", new FakeParsedValues().Many("required-immutable", "one", null));
    }

    [Fact]
    public async Task CustomConverterReturningNullIsSubjectToTargetNullability()
    {
        var invoked = false;
        var rejected = await RunStaticAsync<NullabilityArgs>(
            ["nullability", "a", "--required-text", "x", "--required-custom", "anything"],
            (_, _) => invoked = true);

        Assert.NotEqual(ExitCodes.Success, rejected.Exit);
        Assert.False(invoked);

        NullabilityArgs? captured = null;
        var accepted = await RunStaticAsync<NullabilityArgs>(
            ["nullability", "a", "--required-text", "x", "--nullable-custom", "anything"],
            (arguments, _) => captured = arguments);

        Assert.Equal(ExitCodes.Success, accepted.Exit);
        Assert.NotNull(captured);
        Assert.Null(captured!.NullableCustom);
    }

    private static void AssertInvalidNull(string optionName, FakeParsedValues values)
    {
        Assert.False(NullabilityArgs.TryBind(values, out var rejected, out var diagnostic));
        Assert.Null(rejected);
        Assert.Equal(DiagnosticCodes.InvalidValue, diagnostic?.Code);
        Assert.Equal(optionName, diagnostic?.Target);
    }

    private static async Task<HostRun> RunStaticAsync<TArgs>(
        string[] args,
        Action<TArgs, CommandContext> onExecute,
        Func<ApplicationOptions, ApplicationOptions>? configureOptions = null)
        where TArgs : class, ITypedCommand<TArgs>
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var builder = StaticCommandLineApplication.Create("tests", "1.0", "Typed host.")
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Configure(options =>
            {
                var updated = options with { Converters = options.Converters.With(TArgs.Converters) };
                return configureOptions is null ? updated : configureOptions(updated);
            })
            .Command(TArgs.Descriptor, new TypedCommandHandler<TArgs>(new RecordingHandler<TArgs>(onExecute)));

        var app = builder.Build();
        var exit = await app.RunAsync(args, TestContext.Current.CancellationToken);
        return new HostRun(exit, stdout.ToString(), stderr.ToString());
    }

    private sealed record HostRun(int Exit, string Stdout, string Stderr);

    private sealed class DictionaryConfigurationSource : IConfigurationSource
    {
        private readonly Dictionary<string, string?> _values;

        public DictionaryConfigurationSource(Dictionary<string, string?> values)
        {
            _values = values;
        }

        public bool TryGetValue(ImmutableArray<string> commandPath, string optionName, out string? value)
        {
            _ = commandPath;
            return _values.TryGetValue(optionName, out value);
        }
    }

    private sealed class StringOutput : IOutput
    {
        public bool IsMachineReadable => false;

        public bool SupportsColor => false;

        public int Width => 80;

        public void Write(string text) { }

        public void WriteLine(string text = "") { }

        public void WriteError(string text) { }

        public void WriteErrorLine(string text = "") { }

        public void WriteDiagnostic(Diagnostic diagnostic) { }

        public void SetData(JsonNode? payload) { }

        public void AddData(string key, JsonNode? value) { }
    }
}
