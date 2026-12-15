using System.Collections.Immutable;
using System.Text.Json;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Keeps the published descriptor schema honest against the serializer it describes.
/// </summary>
/// <remarks>
/// The schema is the only way a non-.NET host can read the command model, so drift between it
/// and <see cref="CommandModelJson"/> is a broken contract rather than a documentation typo.
/// These tests compare the schema to a representative serialized descriptor using
/// <see cref="JsonDocument"/> directly: no schema validator package is needed, and the
/// repository's own build stays BCL-only.
/// </remarks>
public sealed class CommandDescriptorSchemaTests
{
    [Fact]
    public void SchemaIsDraft202012()
    {
        using var schema = LoadSchema();

        Assert.Equal(
            "https://json-schema.org/draft/2020-12/schema",
            schema.RootElement.GetProperty("$schema").GetString());
    }

    [Fact]
    public void EveryRequiredMemberIsPresentWhenSerialized()
    {
        using var schema = LoadSchema();
        var command = Resolve(schema.RootElement, schema.RootElement);
        var required = command.GetProperty("required")
            .EnumerateArray()
            .Select(member => member.GetString()!)
            .ToArray();

        Assert.Contains("id", required);
        Assert.Contains("name", required);

        var serialized = Serialize(new CommandDescriptor
        {
            Id = new CommandId("acme.build"),
            Name = "build",
        });

        foreach (var member in required)
        {
            Assert.True(
                serialized.TryGetProperty(member, out _),
                $"The schema requires '{member}' but the serializer omitted it.");
        }
    }

    [Fact]
    public void SerializedMembersAreDescribedByTheSchema()
    {
        using var schema = LoadSchema();

        AssertCovered(schema.RootElement, schema.RootElement, Serialize(CreateDescriptor()));
    }

    [Fact]
    public void EnumSpellingsMatchTheSchemaEnums()
    {
        using var schema = LoadSchema();
        var root = schema.RootElement;

        Assert.Equal(
            Enum.GetNames<CommandVisibility>().OrderBy(name => name, StringComparer.Ordinal),
            EnumValues(root, "command", "properties", "visibility").OrderBy(name => name, StringComparer.Ordinal));

        Assert.Equal(
            Enum.GetNames<CompletionKind>().OrderBy(name => name, StringComparer.Ordinal),
            EnumValues(root, "completionHint", "properties", "kind").OrderBy(name => name, StringComparer.Ordinal));

        var serialized = Serialize(CreateDescriptor());

        Assert.Equal(
            nameof(CommandVisibility.Deprecated),
            serialized.GetProperty("visibility").GetString());
        Assert.Equal(
            nameof(CompletionKind.Values),
            serialized.GetProperty("options")[0].GetProperty("completion").GetProperty("kind").GetString());
    }

    [Fact]
    public void OnlyMetadataIsOpen()
    {
        using var schema = LoadSchema();
        var root = schema.RootElement;

        foreach (var definition in new[] { (string?)null, "option", "argument", "example", "completionHint" })
        {
            var descriptor = definition is null
                ? Resolve(root, root)
                : ResolveDefinition(root, definition);

            Assert.False(
                descriptor.GetProperty("additionalProperties").GetBoolean(),
                $"'{definition ?? "command"}' must be closed so unknown members are visible as drift.");
        }

        var metadata = ResolveDefinition(root, "metadata");

        Assert.False(metadata.TryGetProperty("properties", out _));
        Assert.Equal("string", metadata.GetProperty("additionalProperties").GetProperty("type").GetString());
    }

    [Fact]
    public void DerivedMembersAreEmittedAndMarkedReadOnly()
    {
        using var schema = LoadSchema();
        var serialized = Serialize(CreateDescriptor());

        Assert.True(serialized.GetProperty("hasSubcommands").GetBoolean());
        Assert.True(serialized.GetProperty("arguments")[0].GetProperty("isRequired").GetBoolean());

        Assert.True(ReadOnlyFlag(schema.RootElement, "command", "properties", "hasSubcommands"));
        Assert.True(ReadOnlyFlag(schema.RootElement, "argument", "properties", "isRequired"));
    }

    private static bool ReadOnlyFlag(JsonElement root, string definition, params string[] path)
    {
        var element = ResolveDefinition(root, definition);

        foreach (var segment in path)
        {
            element = element.GetProperty(segment);
        }

        return element.GetProperty("readOnly").GetBoolean();
    }

    private static IEnumerable<string> EnumValues(JsonElement root, string definition, params string[] path)
    {
        var element = ResolveDefinition(root, definition);

        foreach (var segment in path)
        {
            element = element.GetProperty(segment);
        }

        return element.GetProperty("enum").EnumerateArray().Select(value => value.GetString()!);
    }

    private static void AssertCovered(JsonElement root, JsonElement schema, JsonElement instance)
    {
        schema = Resolve(root, schema);

        if (instance.ValueKind == JsonValueKind.Object)
        {
            if (!schema.TryGetProperty("properties", out var properties))
            {
                // Only the metadata dictionary takes this branch: arbitrary keys, string values.
                var values = schema.GetProperty("additionalProperties");
                Assert.Equal(JsonValueKind.Object, values.ValueKind);

                foreach (var property in instance.EnumerateObject())
                {
                    AssertCovered(root, values, property.Value);
                }

                return;
            }

            if (schema.TryGetProperty("required", out var required))
            {
                foreach (var member in required.EnumerateArray())
                {
                    var name = member.GetString()!;
                    Assert.True(
                        instance.TryGetProperty(name, out _),
                        $"Required member '{name}' is absent from the serialized value.");
                }
            }

            foreach (var property in instance.EnumerateObject())
            {
                Assert.True(
                    properties.TryGetProperty(property.Name, out var propertySchema),
                    $"The schema does not describe serialized member '{property.Name}'.");

                AssertCovered(root, propertySchema, property.Value);
            }

            return;
        }

        if (instance.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            foreach (var element in instance.EnumerateArray())
            {
                AssertCovered(root, items, element);
            }
        }
    }

    private static JsonElement ResolveDefinition(JsonElement root, string name)
        => Resolve(root, root.GetProperty("$defs").GetProperty(name));

    private static JsonElement Resolve(JsonElement root, JsonElement schema)
    {
        while (schema.TryGetProperty("$ref", out var reference))
        {
            var pointer = reference.GetString()!;
            Assert.StartsWith("#/", pointer, StringComparison.Ordinal);

            schema = root;
            foreach (var raw in pointer[2..].Split('/'))
            {
                var segment = raw
                    .Replace("~1", "/", StringComparison.Ordinal)
                    .Replace("~0", "~", StringComparison.Ordinal);
                schema = schema.GetProperty(segment);
            }
        }

        return schema;
    }

    private static JsonElement Serialize(CommandDescriptor descriptor)
        => JsonSerializer.SerializeToElement(descriptor, CommandModelJson.DescriptorTypeInfo);

    private static JsonDocument LoadSchema() => JsonDocument.Parse(File.ReadAllText(FindSchemaPath()));

    private static string FindSchemaPath()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            var candidate = Path.Combine(
                directory.FullName,
                "docs",
                "schema",
                "command-descriptor.schema.json");

            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(
            "Could not locate docs/schema/command-descriptor.schema.json above the test output directory.");
    }

    /// <summary>
    /// A descriptor with every serializable member set, so the comparison exercises the whole
    /// schema rather than the minimal shape.
    /// </summary>
    private static CommandDescriptor CreateDescriptor() => new()
    {
        Id = new CommandId("acme.build"),
        Name = "build",
        Aliases = ["b", "compile"],
        Summary = "Compiles the project",
        Description = "A longer description that a reference page would print in full.",
        Visibility = CommandVisibility.Deprecated,
        AllowUnmatchedTokens = true,
        DeprecationMessage = "Use 'acme compile' instead.",
        Since = "0.1.0",
        Group = "build",
        Order = 2,
        PayloadType = "acme.build-result",
        Execution = CommandExecutionMode.ReadOnly,
        Effects = CommandEffect.FileRead | CommandEffect.Network,
        Metadata = new Dictionary<string, string>
        {
            ["category"] = "development",
            ["icon"] = "hammer",
        }.ToImmutableDictionary(),
        Options =
        [
            new OptionDescriptor
            {
                Name = "output",
                Short = 'o',
                Aliases = ["out-dir"],
                Summary = "Write generated files to DIR",
                Description = "Created if it does not exist.",
                ValueType = ValueTypeRef.Path,
                Arity = Arity.ExactlyOne,
                Repeatable = true,
                ValueName = "DIR",
                DefaultValue = "bin",
                Required = true,
                Hidden = true,
                Secret = true,
                Effects = CommandEffect.FileWrite,
                Recursive = true,
                EnvironmentVariable = "ACME_OUTPUT",
                AllowedValues = ["bin", "obj"],
                ConflictsWith = ["serial"],
                DependsOn = ["jobs"],
                SupportsNegation = true,
                Completion = new CompletionHint
                {
                    Kind = CompletionKind.Values,
                    Values = ["bin", "obj"],
                    Provider = "acme.provider",
                    FilePattern = "*.acme",
                },
                Since = "0.1.0",
            },
        ],
        Arguments =
        [
            new ArgumentDescriptor
            {
                Name = "files",
                Summary = "The files to compile",
                Description = "One or more source files.",
                ValueType = ValueTypeRef.Path,
                Arity = Arity.OneOrMore,
                ValueName = "FILE",
                DefaultValue = "src/App.acme",
                AllowedValues = ["src/App.acme"],
                Completion = new CompletionHint { Kind = CompletionKind.File },
                Since = "0.1.0",
                Secret = true,
                Effects = CommandEffect.FileRead,
            },
        ],
        Subcommands =
        [
            new CommandDescriptor
            {
                Id = new CommandId("acme.build.wasm"),
                Name = "wasm",
            },
        ],
        Examples =
        [
            new ExampleDescriptor
            {
                CommandLine = "acme build -o out src/App.acme",
                Description = "Build one file into out/",
            },
        ],
    };
}
