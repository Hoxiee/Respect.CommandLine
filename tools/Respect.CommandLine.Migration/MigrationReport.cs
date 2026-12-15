using System.Collections.Immutable;

namespace Respect.CommandLine.Migration;

internal enum MigrationSeverity
{
    Info,
    Warning,
    Blocker,
}

internal sealed record MigrationFinding(
    string RuleId,
    string Construct,
    MigrationSeverity Severity,
    string File,
    int Line,
    int Column,
    string SclApi,
    string RespectEquivalent,
    string Note);

internal sealed record MigrationSkippedFile(string File, string Reason);

internal sealed record MigrationReport(
    string Target,
    int FilesScanned,
    ImmutableArray<MigrationFinding> Findings,
    ImmutableArray<MigrationSkippedFile> SkippedFiles)
{
    internal int FilesWithFindings => Findings.Select(finding => finding.File).Distinct(StringComparer.Ordinal).Count();

    internal int BlockerCount => Findings.Count(finding => finding.Severity == MigrationSeverity.Blocker);

    internal int WarningCount => Findings.Count(finding => finding.Severity == MigrationSeverity.Warning);

    internal int InfoCount => Findings.Count(finding => finding.Severity == MigrationSeverity.Info);
}
