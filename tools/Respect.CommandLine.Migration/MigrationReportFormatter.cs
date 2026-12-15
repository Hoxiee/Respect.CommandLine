using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine.Migration;

internal static class MigrationReportFormatter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    internal static string Format(MigrationReport report, string format) => format switch
    {
        "text" => FormatText(report),
        "json" => FormatJson(report),
        "markdown" => FormatMarkdown(report),
        _ => throw new ArgumentException(
            $"Unknown report format '{format}'. Expected text, json, or markdown.",
            nameof(format)),
    };

    internal static JsonObject ToJsonNode(MigrationReport report)
    {
        var findings = new JsonArray();

        foreach (var finding in report.Findings)
        {
            findings.Add(new JsonObject
            {
                ["rule"] = finding.RuleId,
                ["construct"] = finding.Construct,
                ["severity"] = SeverityText(finding.Severity),
                ["file"] = finding.File,
                ["line"] = finding.Line,
                ["column"] = finding.Column,
                ["sclApi"] = finding.SclApi,
                ["respectEquivalent"] = finding.RespectEquivalent,
                ["note"] = finding.Note,
            });
        }

        var skipped = new JsonArray();

        foreach (var skippedFile in report.SkippedFiles)
        {
            skipped.Add(new JsonObject
            {
                ["file"] = skippedFile.File,
                ["reason"] = skippedFile.Reason,
            });
        }

        return new JsonObject
        {
            ["version"] = 1,
            ["target"] = report.Target,
            ["filesScanned"] = report.FilesScanned,
            ["filesWithFindings"] = report.FilesWithFindings,
            ["counts"] = new JsonObject
            {
                ["blockers"] = report.BlockerCount,
                ["warnings"] = report.WarningCount,
                ["infos"] = report.InfoCount,
            },
            ["findings"] = findings,
            ["skippedFiles"] = skipped,
        };
    }

    internal static string FormatJson(MigrationReport report)
        => ToJsonNode(report).ToJsonString(JsonOptions);

    internal static string FormatText(MigrationReport report)
    {
        var builder = new StringBuilder();
        builder.Append("Respect.CommandLine migration report\n");
        builder.Append("Target: ").Append(SanitizeForDisplay(report.Target)).Append('\n');
        builder.Append("Files scanned: ").Append(report.FilesScanned)
            .Append(" (with findings: ").Append(report.FilesWithFindings).Append(")\n");
        builder.Append("Findings: ").Append(report.Findings.Length)
            .Append(" (").Append(report.BlockerCount).Append(" blockers, ")
            .Append(report.WarningCount).Append(" warnings, ")
            .Append(report.InfoCount).Append(" info)\n");

        if (!report.SkippedFiles.IsEmpty)
        {
            builder.Append("Skipped files: ").Append(report.SkippedFiles.Length).Append('\n');
        }

        if (report.Findings.IsEmpty)
        {
            builder.Append('\n').Append("No System.CommandLine constructs found.\n");
            AppendTextSkipped(builder, report);
            return builder.ToString().TrimEnd('\n');
        }

        foreach (var finding in report.Findings)
        {
            builder.Append('\n');
            builder.Append(SanitizeForDisplay(finding.File)).Append(':').Append(finding.Line).Append(':').Append(finding.Column)
                .Append("  [").Append(SeverityText(finding.Severity)).Append("] ")
                .Append(SanitizeForDisplay(finding.RuleId)).Append(' ')
                .Append(SanitizeForDisplay(finding.Construct)).Append('\n');
            builder.Append("  SCL: ").Append(SanitizeForDisplay(finding.SclApi)).Append('\n');
            builder.Append("  Respect: ").Append(SanitizeForDisplay(finding.RespectEquivalent)).Append('\n');
            builder.Append("  Note: ").Append(SanitizeForDisplay(finding.Note)).Append('\n');
        }

        AppendTextSkipped(builder, report);
        return builder.ToString().TrimEnd('\n');
    }

    internal static string FormatMarkdown(MigrationReport report)
    {
        var builder = new StringBuilder();
        builder.Append("# Respect.CommandLine migration report\n\n");
        builder.Append("- **Target:** ").Append(MarkdownCode(report.Target)).Append('\n');
        builder.Append("- **Files scanned:** ").Append(report.FilesScanned)
            .Append(" (with findings: ").Append(report.FilesWithFindings).Append(")\n");
        builder.Append("- **Findings:** ").Append(report.Findings.Length)
            .Append(" (").Append(report.BlockerCount).Append(" blockers, ")
            .Append(report.WarningCount).Append(" warnings, ")
            .Append(report.InfoCount).Append(" info)\n");

        if (!report.SkippedFiles.IsEmpty)
        {
            builder.Append("- **Skipped files:** ").Append(report.SkippedFiles.Length).Append('\n');
        }

        if (report.Findings.IsEmpty)
        {
            builder.Append("\nNo System.CommandLine constructs found.\n");
            AppendMarkdownSkipped(builder, report);
            return builder.ToString().TrimEnd('\n');
        }

        builder.Append("\n## Findings\n");

        foreach (var finding in report.Findings)
        {
            var location = MarkdownCode($"{finding.File}:{finding.Line}:{finding.Column}");
            builder.Append("\n### ").Append(location).Append(" — ")
                .Append(MarkdownCode(finding.RuleId)).Append(' ')
                .Append(SanitizeForDisplay(finding.Construct))
                .Append(" (").Append(SeverityText(finding.Severity)).Append(")\n\n");
            builder.Append("- **System.CommandLine:** ").Append(MarkdownCode(finding.SclApi)).Append('\n');
            builder.Append("- **Respect.CommandLine:** ").Append(SanitizeForDisplay(finding.RespectEquivalent)).Append('\n');
            builder.Append("- **Note:** ").Append(SanitizeForDisplay(finding.Note)).Append('\n');
        }

        AppendMarkdownSkipped(builder, report);
        return builder.ToString().TrimEnd('\n');
    }

    internal static string SanitizeForDisplay(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;

        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character) || IsUnsafeDisplayCharacter(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                if (builder.Length > 0 && builder[^1] != ' ')
                {
                    builder.Append(' ');
                }

                pendingSpace = false;
            }

            builder.Append(character);
        }

        return builder.ToString().Trim();
    }

    private static void AppendTextSkipped(StringBuilder builder, MigrationReport report)
    {
        if (report.SkippedFiles.IsEmpty)
        {
            return;
        }

        builder.Append("\nSkipped:\n");

        foreach (var skipped in report.SkippedFiles)
        {
            builder.Append("  ").Append(SanitizeForDisplay(skipped.File))
                .Append("  ").Append(SanitizeForDisplay(skipped.Reason)).Append('\n');
        }
    }

    private static void AppendMarkdownSkipped(StringBuilder builder, MigrationReport report)
    {
        if (report.SkippedFiles.IsEmpty)
        {
            return;
        }

        builder.Append("\n## Skipped files\n");

        foreach (var skipped in report.SkippedFiles)
        {
            builder.Append("\n- ").Append(MarkdownCode(skipped.File)).Append(" — ")
                .Append(SanitizeForDisplay(skipped.Reason));
        }

        builder.Append('\n');
    }

    private static string MarkdownCode(string? text)
    {
        var sanitized = SanitizeForDisplay(text);

        if (sanitized.Length == 0)
        {
            return "` `";
        }

        var fenceLength = 1;

        while (sanitized.Contains(new string('`', fenceLength), StringComparison.Ordinal))
        {
            fenceLength++;
        }

        var fence = new string('`', fenceLength);
        var needsPadding = sanitized[0] is '`' or ' ' || sanitized[^1] is '`' or ' ';

        return needsPadding
            ? $"{fence} {sanitized} {fence}"
            : string.Concat(fence, sanitized, fence);
    }

    private static bool IsUnsafeDisplayCharacter(char character)
        => char.IsControl(character)
            || character is '\u2028' or '\u2029'
            or '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E'
            or '\u2066' or '\u2067' or '\u2068' or '\u2069';

    private static string SeverityText(MigrationSeverity severity) => severity switch
    {
        MigrationSeverity.Blocker => "blocker",
        MigrationSeverity.Warning => "warning",
        _ => "info",
    };
}
