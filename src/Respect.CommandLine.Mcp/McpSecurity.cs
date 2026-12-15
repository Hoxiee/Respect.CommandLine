using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// Policy diagnostics produced by the MCP security layer before a handler runs.
/// </summary>
/// <remarks>
/// Core command diagnostics use <c>RCL1xxx</c> through <c>RCL3xxx</c>; the MCP package reserves
/// <c>RCL4xxx</c> for policy and transport-level refusals.
/// </remarks>
public static class McpDiagnosticCodes
{
    /// <summary>A tool was denied by the allowlist, denylist, or read-only mode.</summary>
    public const string PolicyDenied = "RCL4001";

    /// <summary>A destructive tool requires confirmation, but no confirmation mechanism is available.</summary>
    public const string ConfirmationRequired = "RCL4002";

    /// <summary>A destructive tool call was declined, cancelled, or its confirmation was invalid.</summary>
    public const string ConfirmationDenied = "RCL4003";

    /// <summary>A destructive tool confirmation expired or timed out.</summary>
    public const string ConfirmationExpired = "RCL4004";

    /// <summary>The configured audit sink failed, so the protected action was not executed.</summary>
    public const string AuditFailed = "RCL4005";
}

/// <summary>
/// Configures the MCP server's policy, confirmation, and audit behavior.
/// </summary>
public sealed record McpSecurityOptions
{
    /// <summary>
    /// Gets the allowed tool name patterns, or <see langword="null"/> to disable the allowlist.
    /// </summary>
    /// <remarks>
    /// An empty list is an allowlist that permits no tools. Patterns match the tool name (the
    /// command's stable <see cref="CommandId"/>) and support <c>*</c> for any sequence and <c>?</c>
    /// for one character. A value denies the tool.
    /// </remarks>
    public IReadOnlyList<string>? AllowedTools { get; init; }

    /// <summary>
    /// Gets the denied tool name patterns, or <see langword="null"/> for no denylist.
    /// </summary>
    /// <remarks>Denied patterns win over the allowlist.</remarks>
    public IReadOnlyList<string>? DeniedTools { get; init; }

    /// <summary>
    /// Gets a value indicating whether only tools declared read-only are exposed and invocable.
    /// </summary>
    /// <remarks>
    /// Read-only means <see cref="CommandExecutionMode.ReadOnly"/> with no <c>FileWrite</c> or
    /// <c>FileDelete</c> effect declared on the command or its parameters. This is declarative
    /// metadata: handlers must honor their own declarations.
    /// </remarks>
    public bool ReadOnlyMode { get; init; }

    /// <summary>Gets which tools require confirmation before their handler executes.</summary>
    public McpConfirmationPolicy Confirmation { get; init; } = McpConfirmationPolicy.Destructive;

    /// <summary>Gets how long a confirmation stays valid.</summary>
    /// <remarks>
    /// Applies to a host confirmation handler, a legacy client elicitation request, and the
    /// expiry of a modern <c>requestState</c> confirmation token.
    /// </remarks>
    public TimeSpan ConfirmationTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Gets an optional host confirmation handler. When set, it is used before client
    /// elicitation for every tool call that requires confirmation.
    /// </summary>
    public McpConfirmationHandler? ConfirmationHandler { get; init; }

    /// <summary>
    /// Gets an optional audit sink. Every policy decision, confirmation step, tool result, and
    /// resource read is written here. A failure to write an audit event before execution refuses
    /// the call.
    /// </summary>
    public IMcpAuditSink? AuditSink { get; init; }
}

/// <summary>Which tool calls require confirmation before execution.</summary>
public enum McpConfirmationPolicy
{
    /// <summary>No tool requires confirmation. Use only when the host enforces its own consent.</summary>
    None = 0,

    /// <summary>
    /// Tools carrying a destructive effect (<c>FileWrite</c> or <c>FileDelete</c>) and not declared
    /// read-only require confirmation. This matches the MCP <c>destructiveHint</c> projection.
    /// </summary>
    Destructive = 1,

    /// <summary>Every tool that is not declared read-only requires confirmation.</summary>
    AllNonReadOnly = 2,
}

/// <summary>The result a host confirmation handler returns.</summary>
public enum McpConfirmationDecision
{
    /// <summary>Refuse the tool call.</summary>
    Deny = 0,

    /// <summary>Allow the tool call to proceed.</summary>
    Allow = 1,
}

/// <summary>Describes a destructive tool call awaiting human confirmation.</summary>
public sealed record McpConfirmationRequest
{
    /// <summary>Gets the MCP tool name.</summary>
    public required string ToolName { get; init; }

    /// <summary>Gets the stable command identifier behind the tool.</summary>
    public required CommandId CommandId { get; init; }

    /// <summary>Gets the human-readable tool title.</summary>
    public required string Title { get; init; }

    /// <summary>Gets the tool description.</summary>
    public required string Description { get; init; }

    /// <summary>Gets the tool arguments with declared secrets and passthrough tokens redacted.</summary>
    public required JsonObject Arguments { get; init; }

    /// <summary>Gets the declared effects of the tool and its parameters.</summary>
    public CommandEffect Effects { get; init; }

    /// <summary>Gets a value indicating whether the tool has a destructive effect.</summary>
    public bool Destructive { get; init; }
}

/// <summary>Confirms a tool call before it executes.</summary>
/// <param name="request">The redacted tool call details.</param>
/// <param name="cancellationToken">Cancels the request or its confirmation timeout.</param>
/// <returns>The user's decision.</returns>
public delegate ValueTask<McpConfirmationDecision> McpConfirmationHandler(
    McpConfirmationRequest request,
    CancellationToken cancellationToken);

/// <summary>Kinds of events written to the MCP audit sink.</summary>
public enum McpAuditEventKind
{
    /// <summary>A policy rule refused a tool call.</summary>
    ToolCallDenied = 0,

    /// <summary>A confirmation was requested from a host handler or MCP client.</summary>
    ConfirmationRequested = 1,

    /// <summary>A confirmation was approved.</summary>
    ConfirmationApproved = 2,

    /// <summary>A confirmation was declined, timed out, expired, or unavailable.</summary>
    ConfirmationDenied = 3,

    /// <summary>A tool call executed and produced a result envelope.</summary>
    ToolCallCompleted = 4,

    /// <summary>A tool call failed before the handler could run, such as invalid arguments.</summary>
    ToolCallFailed = 5,

    /// <summary>A resource was read.</summary>
    ResourceRead = 6,
}

/// <summary>One audit record for an MCP policy decision or operation.</summary>
public sealed record McpAuditEvent
{
    /// <summary>Gets when the event was recorded in UTC.</summary>
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Gets the event kind.</summary>
    public required McpAuditEventKind Kind { get; init; }

    /// <summary>Gets the MCP tool name, when the event concerns a tool call.</summary>
    public string? ToolName { get; init; }

    /// <summary>Gets the stable command identifier, when known.</summary>
    public string? CommandId { get; init; }

    /// <summary>Gets the redacted tool arguments, when the event concerns a tool call.</summary>
    public JsonObject? Arguments { get; init; }

    /// <summary>Gets the resource URI, when the event concerns a resource read.</summary>
    public string? ResourceUri { get; init; }

    /// <summary>Gets a human-readable reason for a denial, failure, or confirmation decision.</summary>
    public string? Reason { get; init; }

    /// <summary>Gets the diagnostic code associated with the event, when any.</summary>
    public string? DiagnosticCode { get; init; }

    /// <summary>Gets the command exit code, when a handler executed.</summary>
    public int? ExitCode { get; init; }

    /// <summary>Gets the elapsed milliseconds, when an operation was measured.</summary>
    public long? DurationMs { get; init; }

    /// <summary>Gets whether an operation succeeded, when it has a binary outcome.</summary>
    public bool? Success { get; init; }

    /// <summary>Builds the JSON representation used by JSON Lines audit sinks.</summary>
    /// <returns>A fresh JSON object owned by the caller.</returns>
    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["timestamp"] = JsonValue.Create(
                Timestamp.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
            ["kind"] = JsonValue.Create(Kind.ToString()),
        };

        if (ToolName is not null)
        {
            json["toolName"] = JsonValue.Create(ToolName);
        }

        if (CommandId is not null)
        {
            json["commandId"] = JsonValue.Create(CommandId);
        }

        if (Arguments is not null)
        {
            json["arguments"] = Arguments.DeepClone();
        }

        if (ResourceUri is not null)
        {
            json["resourceUri"] = JsonValue.Create(ResourceUri);
        }

        if (Reason is not null)
        {
            json["reason"] = JsonValue.Create(Reason);
        }

        if (DiagnosticCode is not null)
        {
            json["diagnosticCode"] = JsonValue.Create(DiagnosticCode);
        }

        if (ExitCode is { } exitCode)
        {
            json["exitCode"] = JsonValue.Create(exitCode);
        }

        if (DurationMs is { } durationMs)
        {
            json["durationMs"] = JsonValue.Create(durationMs);
        }

        if (Success is { } success)
        {
            json["success"] = JsonValue.Create(success);
        }

        return json;
    }
}

/// <summary>Receives MCP audit events.</summary>
public interface IMcpAuditSink
{
    /// <summary>Records one event. Custom sinks must be safe for concurrent calls.</summary>
    /// <param name="entry">The event to record.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    /// <returns>A task that completes when the event is durable.</returns>
    ValueTask WriteAsync(McpAuditEvent entry, CancellationToken cancellationToken = default);
}

/// <summary>Writes audit events as one compact JSON object per line.</summary>
public sealed class McpJsonLinesAuditSink : IMcpAuditSink, IDisposable
{
    private readonly Stream _output;
    private readonly bool _leaveOpen;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _disposed;

    /// <summary>Creates a JSON Lines audit sink over a stream.</summary>
    /// <param name="output">The stream to write UTF-8 lines to.</param>
    /// <param name="leaveOpen">Whether disposing the sink leaves the stream open.</param>
    public McpJsonLinesAuditSink(Stream output, bool leaveOpen = true)
    {
        ArgumentNullException.ThrowIfNull(output);
        _output = output;
        _leaveOpen = leaveOpen;
    }

    /// <summary>Opens a file in append mode and creates a JSON Lines audit sink over it.</summary>
    /// <param name="path">The audit log path.</param>
    /// <returns>The sink; disposing it closes the file.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty or whitespace.</exception>
    public static McpJsonLinesAuditSink OpenFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var stream = File.Open(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        return new McpJsonLinesAuditSink(stream, leaveOpen: false);
    }

    /// <inheritdoc/>
    public async ValueTask WriteAsync(McpAuditEvent entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var line = entry.ToJson().ToJsonString(CommandModelJson.Options) + "\n";
        var bytes = Encoding.UTF8.GetBytes(line);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            await _output.WriteAsync(bytes.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (!_leaveOpen)
        {
            _output.Dispose();
        }

        _gate.Dispose();
    }
}

internal readonly record struct McpToolAccess(bool Allowed, string? Reason);

internal static class McpDiagnostic
{
    internal static Diagnostic Error(string code, string message, string? target)
    {
        var remedy = code switch
        {
            McpDiagnosticCodes.PolicyDenied =>
                "Use a tool permitted by the server's allowlist, denylist, and read-only policy.",
            McpDiagnosticCodes.ConfirmationRequired =>
                "Configure McpSecurityOptions.ConfirmationHandler or use a client that declares elicitation support.",
            McpDiagnosticCodes.ConfirmationDenied =>
                "Retry the tool call and approve the confirmation if the operation is still intended.",
            McpDiagnosticCodes.ConfirmationExpired =>
                "Retry the tool call to request a new confirmation.",
            McpDiagnosticCodes.AuditFailed =>
                "Fix the configured IMcpAuditSink and retry.",
            _ => null,
        };

        return Diagnostic.Error(code, message, target) with { Remedy = remedy };
    }
}

/// <summary>
/// Snapshots and evaluates the security policy for a server instance.
/// </summary>
internal sealed class McpSecurityPolicy
{
    private static readonly TimeSpan MaximumConfirmationTimeout = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly ImmutableArray<string> _allowed;
    private readonly bool _hasAllowlist;
    private readonly ImmutableArray<string> _denied;

    internal McpSecurityPolicy(McpSecurityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.ConfirmationTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.ConfirmationTimeout,
                "McpSecurityOptions.ConfirmationTimeout must be positive.");
        }

        if (options.ConfirmationTimeout > MaximumConfirmationTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.ConfirmationTimeout,
                $"McpSecurityOptions.ConfirmationTimeout must not exceed {MaximumConfirmationTimeout.TotalDays:F0} days.");
        }

        if (!Enum.IsDefined(options.Confirmation))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.Confirmation,
                "McpSecurityOptions.Confirmation is not a valid policy.");
        }

        _hasAllowlist = options.AllowedTools is not null;
        _allowed = SnapshotPatterns(options.AllowedTools, "AllowedTools");
        _denied = SnapshotPatterns(options.DeniedTools, "DeniedTools");

        ReadOnlyMode = options.ReadOnlyMode;
        Confirmation = options.Confirmation;
        ConfirmationTimeout = options.ConfirmationTimeout;
        ConfirmationHandler = options.ConfirmationHandler;
        AuditSink = options.AuditSink;
    }

    internal bool ReadOnlyMode { get; }

    internal McpConfirmationPolicy Confirmation { get; }

    internal TimeSpan ConfirmationTimeout { get; }

    internal McpConfirmationHandler? ConfirmationHandler { get; }

    internal IMcpAuditSink? AuditSink { get; }

    internal McpToolAccess Evaluate(McpTool tool)
    {
        var deniedBy = FindMatch(_denied, tool);

        if (deniedBy is not null)
        {
            return new McpToolAccess(
                false,
                $"Tool '{tool.Name}' is denied by pattern '{deniedBy}'.");
        }

        if (_hasAllowlist && FindMatch(_allowed, tool) is null)
        {
            return new McpToolAccess(false, $"Tool '{tool.Name}' is not in the allowlist.");
        }

        if (ReadOnlyMode && !tool.ReadOnly)
        {
            return new McpToolAccess(
                false,
                $"Tool '{tool.Name}' is not read-only; read-only mode only permits commands declared ReadOnly " +
                "with no FileWrite or FileDelete effects.");
        }

        return new McpToolAccess(true, null);
    }

    internal static bool IsDestructive(McpTool tool) => tool.Destructive;

    internal bool RequiresConfirmation(McpTool tool)
    {
        if (tool.ReadOnly)
        {
            return false;
        }

        return Confirmation switch
        {
            McpConfirmationPolicy.None => false,
            McpConfirmationPolicy.Destructive => IsDestructive(tool),
            McpConfirmationPolicy.AllNonReadOnly => true,
            _ => false,
        };
    }

    private static string? FindMatch(ImmutableArray<string> patterns, McpTool tool)
    {
        foreach (var pattern in patterns)
        {
            if (McpToolPattern.IsMatch(pattern, tool.Name)
                || McpToolPattern.IsMatch(pattern, tool.Command.Id.Value))
            {
                return pattern;
            }
        }

        return null;
    }

    private static ImmutableArray<string> SnapshotPatterns(IReadOnlyList<string>? patterns, string propertyName)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return [];
        }

        var snapshot = ImmutableArray.CreateBuilder<string>(patterns.Count);

        foreach (var pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                throw new ArgumentException(
                    $"McpSecurityOptions.{propertyName} must not contain null, empty, or whitespace patterns.",
                    propertyName);
            }

            snapshot.Add(pattern);
        }

        return snapshot.ToImmutable();
    }
}

internal static class McpToolPattern
{
    internal static bool IsMatch(string pattern, string value)
    {
        var p = 0;
        var v = 0;
        var star = -1;
        var starValue = 0;

        while (v < value.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == value[v]))
            {
                p++;
                v++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                starValue = v;
            }
            else if (star >= 0)
            {
                p = star + 1;
                v = ++starValue;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }
}
