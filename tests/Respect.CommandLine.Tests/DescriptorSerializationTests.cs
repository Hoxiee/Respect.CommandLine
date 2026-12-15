using System.Collections.Immutable;
using System.Text.Json;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Round-trips descriptors through JSON.
/// </summary>
/// <remarks>
/// These are not serialization-detail tests. The framework's claim is that a command is data:
/// that it can be registered at runtime, described to a GUI shell, and executed in another
/// process, all from the same declaration. Every one of those depends on a descriptor surviving
/// a trip through JSON unchanged, so this file is where that claim is checked.
/// </remarks>
public sealed class DescriptorSerializationTests
{
    [Fact]
    public void MinimalDescriptorRoundTrips()
    {
        var original = new CommandDescriptor { Id = new CommandId("acme.build"), Name = "build" };

        var restored = CommandModelJson.Deserialize(CommandModelJson.Serialize(original));

        Assert.Equal(original, restored);
    }

    [Fact]
    public void FullyPopulatedDescriptorRoundTrips()
    {
        var original = CreateKitchenSink();

        var restored = CommandModelJson.Deserialize(CommandModelJson.Serialize(original));

        Assert.Equal(original, restored);
    }

    [Fact]
    public void NestedSubcommandTreeRoundTrips()
    {
        var original = CommandBuilder.Create("acme.build", "build")
            .Subcommand("acme.build.wasm", "wasm", wasm => wasm
                .Summary("Builds for WebAssembly")
                .Option("aot", o => o.Summary("Compile ahead of time"))
                .Subcommand("acme.build.wasm.publish", "publish", publish => publish
                    .Argument("target")))
            .Subcommand("acme.build.native", "native", native => native
                .Option("arch", o => o.Takes(ValueTypeRef.String).AllowedValues("x64", "arm64")))
            .Build();

        var restored = CommandModelJson.Deserialize(CommandModelJson.Serialize(original));

        Assert.Equal(original, restored);
        Assert.Equal(2, restored.Subcommands.Length);
        Assert.Equal("publish", restored.Subcommands[0].Subcommands[0].Name);
    }

    [Fact]
    public void IdentifierIsAPlainString()
    {
        var json = CommandModelJson.Serialize(
            new CommandDescriptor { Id = new CommandId("acme.build"), Name = "build" });

        Assert.Contains("\"id\":\"acme.build\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void CommandIdRoundTripsAsADictionaryPropertyName()
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new CommandIdJsonConverter());

        var json = JsonSerializer.Serialize(
            new Dictionary<CommandId, string> { [new CommandId("acme.build")] = "build" },
            options);
        var restored = JsonSerializer.Deserialize<Dictionary<CommandId, string>>(json, options);

        Assert.Equal("build", restored![new CommandId("acme.build")]);
    }

    [Fact]
    public void ACommandContributionRoundTripsThroughTheDocumentedMetadata()
    {
        var original = new CommandContribution
        {
            Descriptor = new CommandDescriptor { Id = new CommandId("acme.build"), Name = "build" },
            SourceId = "acme",
            ParentPath = ["root"],
            Priority = 42,
        };

        var json = JsonSerializer.Serialize(original, CommandModelJson.ContributionTypeInfo);
        var restored = JsonSerializer.Deserialize(json, CommandModelJson.ContributionTypeInfo);

        Assert.Equal(original, restored);
    }

    [Fact]
    public void ValueTypeIsAPlainString()
    {
        var json = CommandModelJson.Serialize(CommandBuilder.Create("acme.build", "build")
            .Option("jobs", o => o.Takes(ValueTypeRef.Int32))
            .Build());

        Assert.Contains("\"valueType\":\"int\"", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, 0, "0")]
    [InlineData(0, 1, "0..1")]
    [InlineData(1, 1, "1")]
    [InlineData(2, 2, "2")]
    [InlineData(1, 3, "1..3")]
    [InlineData(0, Arity.Unbounded, "0..*")]
    [InlineData(1, Arity.Unbounded, "1..*")]
    public void ArityUsesRangeNotation(int minimum, int maximum, string expected)
    {
        var arity = new Arity(minimum, maximum);

        Assert.Equal(expected, arity.ToString());
        Assert.True(Arity.TryParse(expected, out var parsed));
        Assert.Equal(arity, parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("x")]
    [InlineData("..")]
    [InlineData("1..")]
    [InlineData("..1")]
    [InlineData("-1")]
    [InlineData("3..1")]
    [InlineData("1..2..3")]
    public void MalformedArityIsRejected(string text)
        => Assert.False(Arity.TryParse(text, out _));

    [Fact]
    public void UnboundedArityDoesNotLeakIntMaxValue()
    {
        var json = CommandModelJson.Serialize(CommandBuilder.Create("acme.build", "build")
            .Argument("files", a => a.Many())
            .Build());

        Assert.DoesNotContain("2147483647", json, StringComparison.Ordinal);
        Assert.Contains("\"arity\":\"1..*\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void EnumsAreWrittenAsNames()
    {
        var json = CommandModelJson.Serialize(CommandBuilder.Create("acme.old", "old")
            .Deprecated("Use 'new' instead.")
            .Build());

        Assert.Contains("\"visibility\":\"Deprecated\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyCollectionsAreOmitted()
    {
        var json = CommandModelJson.Serialize(
            new CommandDescriptor { Id = new CommandId("acme.build"), Name = "build" });

        Assert.DoesNotContain("[]", json, StringComparison.Ordinal);
        Assert.DoesNotContain("aliases", json, StringComparison.Ordinal);
        Assert.DoesNotContain("options", json, StringComparison.Ordinal);
    }

    [Fact]
    public void NullMembersAreOmitted()
    {
        var json = CommandModelJson.Serialize(
            new CommandDescriptor { Id = new CommandId("acme.build"), Name = "build" });

        Assert.DoesNotContain("null", json, StringComparison.Ordinal);
        Assert.DoesNotContain("summary", json, StringComparison.Ordinal);
    }

    [Fact]
    public void AbsentCollectionsDeserializeToEmptyRatherThanDefault()
    {
        var restored = CommandModelJson.Deserialize("""{"id":"acme.build","name":"build"}""");

        // A default ImmutableArray throws on almost every member, so "absent means empty" is a
        // correctness requirement for anything reading a deserialized descriptor.
        Assert.False(restored.Aliases.IsDefault);
        Assert.False(restored.Options.IsDefault);
        Assert.False(restored.Arguments.IsDefault);
        Assert.False(restored.Subcommands.IsDefault);
        Assert.False(restored.Examples.IsDefault);
        Assert.Empty(restored.Metadata);
    }

    [Fact]
    public void DefaultedMembersTakeTheirDeclaredDefaults()
    {
        var restored = CommandModelJson.Deserialize(
            """{"id":"acme.build","name":"build","options":[{"name":"force"}],"arguments":[{"name":"project"}]}""");

        // Comparing whole objects, not individual members, is deliberate. A declared default is
        // easy to lose: the generated deserializer builds every member in one object initializer
        // and passes default(T) for whatever the JSON omitted, so a property initializer does not
        // survive on its own. Whole-object equality catches that for any member, including ones
        // added after this test was written.
        Assert.Equal(new OptionDescriptor { Name = "force" }, Assert.Single(restored.Options));
        Assert.Equal(new ArgumentDescriptor { Name = "project" }, Assert.Single(restored.Arguments));

        // Named here as well, so a failure says which default was lost rather than just "unequal".
        Assert.Equal(ValueTypeRef.Boolean, restored.Options[0].ValueType);
        Assert.Equal(Arity.Zero, restored.Options[0].Arity);
        Assert.Equal(ValueTypeRef.String, restored.Arguments[0].ValueType);
        Assert.Equal(Arity.ExactlyOne, restored.Arguments[0].Arity);
    }

    [Fact]
    public void MinimalJsonEqualsTheMinimalDescriptor()
    {
        var restored = CommandModelJson.Deserialize("""{"id":"acme.build","name":"build"}""");

        Assert.Equal(new CommandDescriptor { Id = new CommandId("acme.build"), Name = "build" }, restored);
        Assert.Equal(CommandVisibility.Normal, restored.Visibility);
    }

    [Fact]
    public void CompletionHintRoundTripsFromMinimalJson()
    {
        var restored = CommandModelJson.Deserialize(
            """{"id":"acme.build","name":"build","arguments":[{"name":"p","completion":{"kind":"File"}}]}""");

        Assert.Equal(
            new CompletionHint { Kind = CompletionKind.File },
            Assert.Single(restored.Arguments).Completion);
    }

    [Fact]
    public void BareNumberIsAcceptedAsAnArity()
    {
        var restored = CommandModelJson.Deserialize(
            """{"id":"acme.build","name":"build","arguments":[{"name":"project","arity":2}]}""");

        Assert.Equal(new Arity(2, 2), Assert.Single(restored.Arguments).Arity);
    }

    [Fact]
    public void MissingRequiredMemberIsAnError()
        => Assert.Throws<System.Text.Json.JsonException>(
            () => CommandModelJson.Deserialize("""{"name":"build"}"""));

    [Fact]
    public void MalformedIdentifierIsAnError()
        => Assert.Throws<System.Text.Json.JsonException>(
            () => CommandModelJson.Deserialize("""{"id":"Acme.Build","name":"build"}"""));

    [Fact]
    public void MalformedArityIsAnErrorWhenDeserializing()
        => Assert.Throws<System.Text.Json.JsonException>(
            () => CommandModelJson.Deserialize(
                """{"id":"acme.build","name":"build","arguments":[{"name":"p","arity":"lots"}]}"""));

    [Fact]
    public void DescriptorListRoundTrips()
    {
        ImmutableArray<CommandDescriptor> original =
        [
            CommandBuilder.Create("acme.build", "build").Build(),
            CommandBuilder.Create("acme.test", "test").Build(),
        ];

        var json = System.Text.Json.JsonSerializer.Serialize(
            original,
            CommandModelJson.DescriptorListTypeInfo);
        var restored = System.Text.Json.JsonSerializer.Deserialize(
            json,
            CommandModelJson.DescriptorListTypeInfo);

        Assert.True(StructuralComparison(original, restored));
    }

    [Fact]
    public void IndentedOptionsProduceTheSameValue()
    {
        var original = CreateKitchenSink();

        var indented = System.Text.Json.JsonSerializer.Serialize(
            original,
            (System.Text.Json.Serialization.Metadata.JsonTypeInfo<CommandDescriptor>)
                CommandModelJson.IndentedOptions.GetTypeInfo(typeof(CommandDescriptor)));

        Assert.Contains("\n", indented, StringComparison.Ordinal);
        Assert.Equal(original, CommandModelJson.Deserialize(indented));
    }

    private static bool StructuralComparison(
        ImmutableArray<CommandDescriptor> left,
        ImmutableArray<CommandDescriptor> right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }

        for (var i = 0; i < left.Length; i++)
        {
            if (left[i] != right[i])
            {
                return false;
            }
        }

        return true;
    }

    private static CommandDescriptor CreateKitchenSink() => CommandBuilder.Create("acme.build", "build")
        .Alias("b", "compile")
        .Summary("Compiles the project")
        .Description("A longer description that a reference page would print in full.")
        .AllowUnmatchedTokens()
        .Since("0.1.0")
        .Group("build")
        .Order(4)
        .PayloadType("acme.build-result")
        .ReadOnly()
        .Effects(CommandEffect.FileRead | CommandEffect.Process)
        .Metadata("category", "development")
        .Metadata("icon", "hammer")
        .Option("output", o => o
            .Short('o')
            .Alias("out-dir")
            .Takes(ValueTypeRef.Path)
            .ValueName("DIR")
            .Summary("Write generated files to DIR")
            .Description("Created if it does not exist.")
            .Default("bin")
            .FromEnvironment("ACME_OUTPUT")
            .CompletesDirectories()
            .Secret()
            .Effects(CommandEffect.FileWrite)
            .Since("0.1.0"))
        .Option("jobs", o => o.Short('j').Takes(ValueTypeRef.Int32).ConflictsWith("serial"))
        .Option("serial", o => o.Summary("Build one project at a time").ConflictsWith("jobs"))
        .Option("verbose", o => o.Short('v').Repeatable().Recursive().Summary("Increase verbosity"))
        .Option("colour", o => o.Takes(ValueTypeRef.String).AllowedValues("always", "never", "auto").Default("auto"))
        .Option("pager", o => o.TakesOptional(ValueTypeRef.String))
        .Option("define", o => o.Short('D').TakesMany(ValueTypeRef.String, 1, 2).Repeatable())
        .Option("optimize", o => o.Negatable().Summary("Enable optimizations"))
        .Option("dump-ir", o => o.Hidden())
        .Option("sign", o => o.Takes(ValueTypeRef.Path).DependsOn("output"))
        .Argument("files", a => a
            .OfType(ValueTypeRef.Path)
            .Many()
            .ValueName("FILE")
            .Summary("The files to compile")
            .CompletesFiles("*.acme")
            .Secret()
            .Effects(CommandEffect.FileRead))
        .Example("acme build -o out src/App.acme", "Build one file into out/")
        .Example("acme build --colour=never")
        .Build();
}
