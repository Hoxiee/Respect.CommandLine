namespace Respect.CommandLine;

/// <summary>
/// The complete outcome of a captured command run: the structured envelope and the human text.
/// </summary>
/// <remarks>
/// <para>
/// Returned by the captured <c>ExecuteAsync</c> APIs, where a host wants to inspect what a
/// command produced without providing writers or parsing the JSON envelope out of a stream.
/// </para>
/// <para>
/// The envelope is the same document <c>--json</c> writes, including its fixed key set, redacted
/// data and diagnostics, follow-up commands, and status. <see cref="Text"/> is everything the run
/// wrote to the human lane — prose, error lines, and any explicit error output — with secrets
/// redacted. In a captured run the human lane is the standard-error side of a machine-readable
/// run, which is why handler prose appears there rather than duplicating the envelope.
/// </para>
/// </remarks>
public sealed record CommandExecutionResult
{
    /// <summary>Gets the process-style exit code the run produced.</summary>
    public required int ExitCode { get; init; }

    /// <summary>Gets the structured result document.</summary>
    public required OutputEnvelope Envelope { get; init; }

    /// <summary>Gets the human-facing text the run produced, with secrets redacted.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>Gets a value indicating whether the run succeeded.</summary>
    public bool IsSuccess => ExitCode == ExitCodes.Success;
}

/// <summary>
/// Optional host services for a captured command run.
/// </summary>
public sealed record CommandExecutionOptions
{
    /// <summary>Gets an optional progress reporter passed to <see cref="CommandContext.Progress"/>.</summary>
    public IProgressReporter? Progress { get; init; }
}
