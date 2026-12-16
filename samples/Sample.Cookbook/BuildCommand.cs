using System.Globalization;
using System.Text.Json.Serialization;
using Respect.CommandLine;

namespace Sample.Cookbook;

/// <summary>The structured <c>data</c> payload declared by the <c>build</c> command.</summary>
public sealed record BuildResult
{
    public required string Project { get; init; }

    public required string Configuration { get; init; }

    public int Jobs { get; init; }

    public string? Target { get; init; }

    public string? Output { get; init; }

    public bool Cache { get; init; }

    public int Verbosity { get; init; }
}

/// <summary>Source-generated metadata used for both the output schema and the captured payload.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BuildResult))]
internal sealed partial class CookbookJsonContext : JsonSerializerContext;

/// <summary>The descriptor, validator, and handler for <c>cookbook build</c>.</summary>
internal static class BuildCommand
{
    public const string Id = "cookbook.build";

    public static CommandDescriptor Create() => CommandBuilder.Create(Id, "build")
        .Summary("Report a build plan.")
        .Description("Demonstrates options, defaults, environment fallback, completion hints, a host validator, and a typed output schema.")
        .Option("configuration", option => option
            .Short('c')
            .Takes(ValueTypeRef.String)
            .AllowedValues("debug", "release")
            .Default("debug")
            .ValueName("NAME")
            .Summary("Build configuration."))
        .Option("jobs", option => option
            .Short('j')
            .Takes(ValueTypeRef.Int32)
            .FromEnvironment("COOKBOOK_JOBS")
            .Default(1)
            .ValueName("N")
            .Summary("Parallel jobs."))
        .Option("target", option => option
            .Short('t')
            .Takes(ValueTypeRef.String)
            .AllowedValues("wasm", "native", "bundle")
            .ValueName("TARGET")
            .Summary("Optional output target."))
        .Option("output", option => option
            .Short('o')
            .Takes(ValueTypeRef.Path)
            .CompletesDirectories()
            .ValueName("DIR")
            .Summary("Output directory."))
        .Option("cache", option => option
            .Negatable()
            .Summary("Use the build cache."))
        .Option("verbose", option => option
            .Short('v')
            .Repeatable()
            .Summary("Increase verbosity; repeat the flag for more detail."))
        .Option("token", option => option
            .Takes(ValueTypeRef.String)
            .Secret()
            .ValueName("TOKEN")
            .Summary("Optional secret value; redacted in prose, data, diagnostics, and envelopes."))
        .Argument("project", argument => argument
            .Required()
            .OfType(ValueTypeRef.Path)
            .CompletesFiles("*.csproj")
            .Summary("Project to build."))
        .OutputSchema(CookbookJsonContext.Default.BuildResult)
        .Example("cookbook build -c release -j 4 src/App.csproj")
        .Example("cookbook build --target wasm --no-cache src/App.csproj")
        .Build();

    public static void Validate(CommandValidationContext context)
    {
        var jobs = context.Values.GetValueOrDefault<int>("jobs");

        if (jobs > 64)
        {
            context.AddError("--jobs cannot exceed 64.", "jobs");
        }
    }
}

internal sealed class BuildHandler : ICommandHandler
{
    public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var project = context.Values.GetValueOrDefault<string>("project") ?? string.Empty;
        var configuration = context.Values.GetValueOrDefault<string>("configuration") ?? "debug";
        var jobs = context.Values.GetValueOrDefault<int>("jobs");
        var target = context.Values.GetValueOrDefault<string>("target");
        var output = context.Values.GetValueOrDefault<string>("output");
        var cache = context.Values.HasFlag("cache");
        var verbosity = context.Values.GetOccurrenceCount("verbose");

        context.Progress?.Report(1, 2, "planning build");

        var result = new BuildResult
        {
            Project = project,
            Configuration = configuration,
            Jobs = jobs,
            Target = target,
            Output = output,
            Cache = cache,
            Verbosity = verbosity,
        };

        var plan = string.Create(
            CultureInfo.InvariantCulture,
            $"Building {project} ({configuration}, {jobs} jobs){(target is null ? string.Empty : " for " + target)}.");

        context.Output.WriteLine(plan);
        context.Output.SetData(result, CookbookJsonContext.Default.BuildResult);
        context.Progress?.Report(2, 2, "ready");

        return ValueTask.FromResult(CommandResult.Success);
    }
}
