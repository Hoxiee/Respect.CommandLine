namespace Respect.CommandLine;

/// <summary>
/// Receives progress updates from a handler while it runs.
/// </summary>
/// <remarks>
/// The host supplies a reporter when it can carry progress somewhere useful, such as an MCP
/// <c>notifications/progress</c> stream. Ordinary CLI runs may leave
/// <see cref="CommandContext.Progress"/> <see langword="null"/>; handlers should treat progress as
/// optional and must not depend on it for correctness.
/// </remarks>
public interface IProgressReporter
{
    /// <summary>Reports an update.</summary>
    /// <param name="progress">The current progress value.</param>
    /// <param name="total">The expected final value, or <see langword="null"/> when unknown.</param>
    /// <param name="message">An optional human-readable update.</param>
    void Report(double progress, double? total = null, string? message = null);
}
