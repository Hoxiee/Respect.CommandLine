using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// How a run ended, in the four states a caller can act on.
/// </summary>
public enum ExecutionStatus
{
    /// <summary>The command ran and succeeded.</summary>
    Success = 0,

    /// <summary>The command ran and reported a failure.</summary>
    Failure = 1,

    /// <summary>The command line was not understood; nothing ran.</summary>
    UsageError = 2,

    /// <summary>The run was interrupted before finishing.</summary>
    Cancelled = 3,
}

/// <summary>
/// The single JSON document a machine-readable run writes to standard output.
/// </summary>
/// <remarks>
/// <para>
/// This is a versioned wire contract under semver, not a rendering. Its shape is fixed: every
/// key is always present, <see langword="null"/> included. That deliberately departs from the
/// descriptor format, which omits absent members — a descriptor is read by something that knows
/// the model, while an envelope is read by <c>jq</c> expressions written blind, and a key that
/// vanishes when it is empty turns every such expression into a special case.
/// </para>
/// <para>
/// The envelope carries diagnostics rather than leaving them on standard error, because a
/// machine consumer that has to parse two streams to find out what went wrong will parse
/// neither. Human-facing text still goes to standard error in machine mode; standard output
/// carries exactly this document and nothing else.
/// </para>
/// </remarks>
public sealed record OutputEnvelope
{
    /// <summary>
    /// The version of this document's shape, which is not the plugin contract version.
    /// </summary>
    /// <remarks>
    /// Two separate numbers on purpose. The plugin ABI and this wire format change for unrelated
    /// reasons, and sharing one constant would mean that widening the plugin contract announced a
    /// breaking change to every <c>jq</c> expression in the world, and that a real change here was
    /// invisible unless the ABI happened to move too.
    /// </remarks>
    public const int CurrentVersion = 2;

    /// <summary>
    /// Gets the contract version this document conforms to. See <see cref="CurrentVersion"/>.
    /// </summary>
    public int ContractVersion { get; init; } = CurrentVersion;

    /// <summary>
    /// Gets the invoked command path, space separated, or <see langword="null"/> when no command
    /// was resolved.
    /// </summary>
    public string? Command { get; init; }

    /// <summary>
    /// Gets the resolved command's stable identifier, or <see langword="null"/> when no command
    /// was resolved.
    /// </summary>
    /// <remarks>
    /// <see cref="Command"/> is what the user typed and can be remapped by a host; this is what
    /// a script should key on.
    /// </remarks>
    public CommandId? CommandId { get; init; }

    /// <summary>Gets how the run ended.</summary>
    public required ExecutionStatus Status { get; init; }

    /// <summary>Gets the process exit code.</summary>
    /// <remarks>
    /// Present alongside <see cref="Status"/> on purpose: the status is the closed set a
    /// consumer switches on, the exit code is the number a handler chose and a shell saw.
    /// </remarks>
    public required int ExitCode { get; init; }

    /// <summary>Gets the command's structured result, or <see langword="null"/> when it produced none.</summary>
    public JsonNode? Data { get; init; }

    /// <summary>Gets follow-up commands suggested by the command.</summary>
    public ImmutableArray<NextCommand> NextCommands
    {
        get => _nextCommands;
        init => _nextCommands = value.IsDefault ? [] : value;
    }

    /// <summary>Gets every diagnostic the run produced, in the order they were reported.</summary>
    public ImmutableArray<Diagnostic> Diagnostics
    {
        get => _diagnostics;
        init => _diagnostics = value.IsDefault ? [] : value;
    }

    private readonly ImmutableArray<NextCommand> _nextCommands = [];
    private readonly ImmutableArray<Diagnostic> _diagnostics = [];

    /// <summary>
    /// Maps an exit code onto the status a consumer switches on.
    /// </summary>
    /// <param name="exitCode">The exit code.</param>
    /// <returns>The corresponding status.</returns>
    /// <remarks>
    /// Only the four documented codes are recognised; a handler's own code is a failure, because
    /// from outside the process any non-zero code the framework did not define means the work
    /// did not happen.
    /// </remarks>
    public static ExecutionStatus StatusFor(int exitCode) => exitCode switch
    {
        ExitCodes.Success => ExecutionStatus.Success,
        ExitCodes.UsageError => ExecutionStatus.UsageError,
        ExitCodes.Cancelled => ExecutionStatus.Cancelled,
        _ => ExecutionStatus.Failure,
    };

    /// <summary>
    /// Builds the JSON document.
    /// </summary>
    /// <returns>A new object graph; the caller owns it.</returns>
    public JsonObject ToJson()
    {
        var document = new JsonObject
        {
            ["contractVersion"] = JsonValue.Create(ContractVersion),
            ["command"] = Command is null ? null : JsonValue.Create(Command),
            ["commandId"] = CommandId is { } id ? JsonValue.Create(id.Value) : null,
            ["status"] = JsonValue.Create(Status.ToString()),
            ["exitCode"] = JsonValue.Create(ExitCode),

            // Cloned because a JsonNode has one parent: handing the caller's node to the document
            // would reparent theirs, and a handler is entitled to keep using what it built.
            ["data"] = Data?.DeepClone(),
            ["nextCommands"] = JsonSerializer.SerializeToNode(
                NextCommands, CommandModelJson.NextCommandListTypeInfo),
            ["diagnostics"] = JsonSerializer.SerializeToNode(
                Diagnostics, CommandModelJson.DiagnosticListTypeInfo),
        };

        return document;
    }

    /// <summary>
    /// Serializes the envelope.
    /// </summary>
    /// <param name="indented">Whether to indent; a single line by default, so that one run is one line.</param>
    /// <returns>The JSON text, without a trailing newline.</returns>
    public string ToJsonString(bool indented = false)
        => ToJson().ToJsonString(indented ? CommandModelJson.IndentedOptions : CommandModelJson.Options);
}
