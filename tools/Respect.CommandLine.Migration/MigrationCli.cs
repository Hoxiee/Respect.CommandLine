using System.Reflection;

namespace Respect.CommandLine.Migration;

internal static class MigrationCli
{
    internal static StaticCommandLineApplication BuildApplication(ApplicationOptions? options = null)
    {
        var scan = CreateScanDescriptor();
        var builder = options is null
            ? StaticCommandLineApplication.Create(
                "respect-migrate",
                ToolVersion(),
                "Migration scanner for System.CommandLine projects.")
            : StaticCommandLineApplication.Create(options);

        return builder
            .Command(scan, new MigrationScanHandler())
            .Build();
    }

    internal static string ToolVersion()
    {
        var assembly = typeof(MigrationCli).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        if (!string.IsNullOrEmpty(informational))
        {
            var plus = informational.IndexOf('+', StringComparison.Ordinal);
            return plus < 0 ? informational : informational[..plus];
        }

        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }

    private static CommandDescriptor CreateScanDescriptor()
        => CommandBuilder.Create("respect-migrate.scan", "scan")
            .Summary("Scan C# sources for System.CommandLine constructs and map them to Respect equivalents.")
            .Description(
                "Parses C# syntax trees and reports every detected System.CommandLine declaration, action, " +
                "validation hook, completion hook, parser call, directive, and builder middleware with a " +
                "concrete Respect.CommandLine equivalent. The scan does not load or build the project.")
            .Argument(
                "path",
                argument => argument
                    .Optional()
                    .OfType(ValueTypeRef.Path)
                    .Default(".")
                    .ValueName("PATH")
                    .Summary("Directory or .cs file to scan. Defaults to the current directory."))
            .Option(
                "format",
                option => option
                    .Takes(ValueTypeRef.String)
                    .AllowedValues("text", "json", "markdown")
                    .Default("text")
                    .ValueName("FORMAT")
                    .Summary("Report format: text, json, or markdown."))
            .Option(
                "output",
                option => option
                    .Takes(ValueTypeRef.Path)
                    .ValueName("FILE")
                    .Summary("Write the report to FILE instead of standard output."))
            .Option(
                "force",
                option => option
                    .Summary("Overwrite an existing regular output file."))
            .Option(
                "fail-on",
                option => option
                    .Takes(ValueTypeRef.String)
                    .AllowedValues("never", "blockers", "warnings")
                    .Default("never")
                    .ValueName("LEVEL")
                    .Summary("Exit 1 when findings at this severity or higher are present: never, blockers, or warnings."))
            .Build();
}

internal sealed class MigrationScanHandler : ICommandHandler
{
    public ValueTask<CommandResult> ExecuteAsync(
        CommandContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        var targetPath = context.Values.GetValueOrDefault<string>("path") ?? ".";
        var format = context.Values.GetValueOrDefault<string>("format") ?? "text";
        var failOn = context.Values.GetValueOrDefault<string>("fail-on") ?? "never";
        var overwrite = context.Values.HasFlag("force");
        context.Values.TryGetValue<string>("output", out var outputPath);

        MigrationReport report;

        try
        {
            report = MigrationScanner.Scan(targetPath, cancellationToken);
        }
        catch (Exception exception) when (exception is FileNotFoundException
            or DirectoryNotFoundException
            or ArgumentException
            or IOException
            or UnauthorizedAccessException
            or NotSupportedException)
        {
            context.Output.WriteDiagnostic(Diagnostic.Error(
                DiagnosticCodes.InvalidValue,
                MigrationReportFormatter.SanitizeForDisplay(exception.Message),
                target: "path"));
            return ValueTask.FromResult(CommandResult.FromExitCode(ExitCodes.Failure));
        }

        var formatted = MigrationReportFormatter.Format(report, format);
        context.Output.SetData(MigrationReportFormatter.ToJsonNode(report));

        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            if (!MigrationOutputWriter.TryWrite(
                outputPath,
                formatted,
                overwrite,
                out var writeCode,
                out var writeError))
            {
                context.Output.WriteDiagnostic(Diagnostic.Error(
                    writeCode,
                    MigrationReportFormatter.SanitizeForDisplay(writeError),
                    target: "output"));
                return ValueTask.FromResult(CommandResult.FromExitCode(ExitCodes.Failure));
            }

            if (!context.Output.IsMachineReadable)
            {
                context.Output.WriteLine(
                    $"Wrote {MigrationReportFormatter.SanitizeForDisplay(format)} report to " +
                    $"{MigrationReportFormatter.SanitizeForDisplay(outputPath)}.");
            }
        }
        else if (!context.Output.IsMachineReadable)
        {
            context.Output.WriteLine(formatted);
        }

        var exitCode = failOn switch
        {
            "blockers" when report.BlockerCount > 0 => ExitCodes.Failure,
            "warnings" when report.BlockerCount > 0 || report.WarningCount > 0 => ExitCodes.Failure,
            _ => ExitCodes.Success,
        };

        return ValueTask.FromResult(CommandResult.FromExitCode(exitCode));
    }
}
