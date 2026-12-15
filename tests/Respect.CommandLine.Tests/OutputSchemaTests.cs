using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Xunit;

namespace Respect.CommandLine.Tests;

public sealed partial class OutputSchemaTests
{
    public sealed record SchemaPayload
    {
        public required string Name { get; init; }

        [JsonPropertyName("total_count")]
        public int Count { get; init; }

        public List<string> Tags { get; init; } = [];

        public Guid Id { get; init; }

        public string? Note { get; init; }
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(SchemaPayload))]
    internal sealed partial class SchemaContext : JsonSerializerContext;

    [Fact]
    public void SchemaBuilderWalksSourceGeneratedMetadata()
    {
        var schema = JsonSchemaBuilder.FromTypeInfo(SchemaContext.Default.SchemaPayload);

        Assert.Equal("object", (string?)schema["type"]);
        var properties = schema["properties"]!.AsObject();
        Assert.Equal("string", (string?)properties["name"]!["type"]);
        Assert.Equal("integer", (string?)properties["total_count"]!["type"]);
        Assert.Equal("int32", (string?)properties["total_count"]!["format"]);
        Assert.Equal("array", (string?)properties["tags"]!["type"]);
        Assert.Equal("string", (string?)properties["tags"]!["items"]!["type"]);
        Assert.Equal("uuid", (string?)properties["id"]!["format"]);
        Assert.Equal("string", (string?)properties["note"]!["type"]);

        var required = schema["required"]!.AsArray().Select(node => (string?)node).ToArray();
        Assert.Contains("name", required);
        Assert.DoesNotContain("total_count", required);
    }

    [Fact]
    public void DescriptorBuilderSerializesAndValidatesOutputSchema()
    {
        var descriptor = CommandBuilder.Create("acme.result", "result")
            .Summary("Return a typed result.")
            .OutputSchema(SchemaContext.Default.SchemaPayload)
            .Build();

        Assert.NotNull(descriptor.OutputSchema);
        Assert.Contains("\"total_count\"", descriptor.OutputSchema, StringComparison.Ordinal);
        Assert.True(DescriptorValidator.Validate(descriptor).IsValid);

        var restored = CommandModelJson.Deserialize(CommandModelJson.Serialize(descriptor));
        Assert.Equal(descriptor, restored);
        Assert.Equal(descriptor.OutputSchema, restored.OutputSchema);
    }

    [Fact]
    public void DescriptorValidationRejectsMalformedOutputSchemas()
    {
        var notObject = CommandBuilder.Create("acme.one", "one").OutputSchema("[]").Build();
        Assert.False(DescriptorValidator.Validate(notObject).IsValid);

        var invalidJson = CommandBuilder.Create("acme.two", "two").OutputSchema("{not-json").Build();
        Assert.False(DescriptorValidator.Validate(invalidJson).IsValid);
    }

    [Fact]
    public async Task CapturedExecutionPassesProgressReporterToTheHandler()
    {
        var reporter = new RecordingProgressReporter();
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.run",
                command => command.Summary("Run with progress."),
                context =>
                {
                    context.Progress?.Report(0.5, 2, "half");
                    context.Progress?.Report(2, 2, "done");
                    context.Output.AddData("finished", true);
                    return 0;
                })
            .Build();

        var result = await application.ExecuteAsync(
            ["run"],
            new CommandExecutionOptions { Progress = reporter },
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Equal([(0.5, 2.0, "half"), (2.0, 2.0, "done")], reporter.Updates);
    }

    [Fact]
    public async Task CapturedExecutionLeavesProgressNullWithoutHostServices()
    {
        IProgressReporter? seen = new NullReporter();
        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.run",
                command => command.Summary("Check progress."),
                context =>
                {
                    seen = context.Progress;
                    return 0;
                })
            .Build();

        var result = await application.ExecuteAsync(["run"], TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Null(seen);
    }

    private sealed class RecordingProgressReporter : IProgressReporter
    {
        internal List<(double Progress, double? Total, string? Message)> Updates { get; } = [];

        public void Report(double progress, double? total = null, string? message = null)
            => Updates.Add((progress, total, message));
    }

    private sealed class NullReporter : IProgressReporter
    {
        public void Report(double progress, double? total = null, string? message = null)
        {
        }
    }
}
