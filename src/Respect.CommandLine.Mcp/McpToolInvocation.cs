using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

internal sealed class McpToolCallPlan
{
    internal McpToolCallPlan(IReadOnlyList<string>? arguments, ImmutableArray<Diagnostic> diagnostics)
    {
        Arguments = arguments;
        Diagnostics = diagnostics;
    }

    internal IReadOnlyList<string>? Arguments { get; }

    internal ImmutableArray<Diagnostic> Diagnostics { get; }

    internal bool IsSuccess => Arguments is not null && Diagnostics.IsEmpty;
}

/// <summary>
/// Turns a tool call's JSON arguments into a literal command line.
/// </summary>
/// <remarks>
/// The conversion itself lives in the core structured-invocation path so an embedded host and the
/// MCP projection cannot disagree about what one descriptor accepts or how it reports shape
/// errors. This class adds only the command path the router expects.
/// </remarks>
internal static class McpToolInvocation
{
    internal static McpToolCallPlan Plan(McpTool tool, JsonObject arguments, int maxSuggestions)
    {
        var schema = StructuredArgumentSchema.Create(
            tool.Options,
            tool.Arguments,
            tool.PassthroughName,
            tool.ParameterNames,
            maxSuggestions);
        var plan = StructuredArgumentConverter.Plan(schema, StructuredArgumentInput.FromObject(arguments));

        if (!plan.IsSuccess)
        {
            return new McpToolCallPlan(null, plan.Diagnostics);
        }

        var result = new List<string>(tool.Command.Path.Length + plan.Arguments!.Count);
        result.AddRange(tool.Command.Path);
        result.AddRange(plan.Arguments);

        return new McpToolCallPlan(result, []);
    }

    internal static CommandExecutionResult Failure(McpTool tool, ImmutableArray<Diagnostic> diagnostics)
        => Failure(tool, diagnostics, ExitCodes.UsageError);

    internal static CommandExecutionResult Failure(
        McpTool tool,
        ImmutableArray<Diagnostic> diagnostics,
        int exitCode)
    {
        var envelope = new OutputEnvelope
        {
            Command = tool.Command.Path.IsDefaultOrEmpty ? null : string.Join(' ', tool.Command.Path),
            CommandId = tool.Command.Id,
            Status = OutputEnvelope.StatusFor(exitCode),
            ExitCode = exitCode,
            Data = null,
            NextCommands = [],
            Diagnostics = diagnostics,
        };

        return new CommandExecutionResult
        {
            ExitCode = exitCode,
            Envelope = envelope,
            Text = string.Empty,
        };
    }

    internal static CommandExecutionResult PolicyFailure(McpTool tool, Diagnostic diagnostic)
        => Failure(tool, [diagnostic], ExitCodes.Failure);

    internal static JsonObject RedactArguments(McpTool tool, JsonObject arguments)
    {
        var redacted = new JsonObject();

        foreach (var pair in arguments)
        {
            if (!tool.Parameters.TryGetValue(pair.Key, out var parameter)
                || parameter.Kind == McpParameterKind.Passthrough
                || parameter.Option?.Secret == true
                || parameter.Argument?.Secret == true)
            {
                redacted[pair.Key] = JsonValue.Create(Redaction.Marker);
            }
            else
            {
                redacted[pair.Key] = pair.Value?.DeepClone();
            }
        }

        return redacted;
    }
}
