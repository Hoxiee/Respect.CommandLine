using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Respect.CommandLine;
using Respect.CommandLine.Migration;
using Xunit;

namespace Respect.CommandLine.Migration.Tests;

public sealed class MigrationToolTests
{
    [Fact]
    public void ScanMapsCoreSystemCommandLineConstructs()
    {
        using var temp = new TempDirectory();
        temp.Write(
            "Program.cs",
            """
            using System.CommandLine;
            using System.CommandLine.Parsing;

            var root = new RootCommand("app");
            var kind = new Option<string>("--kind", "-k")
            {
                Description = "Kind.",
                Arity = ArgumentArity.ExactlyOne,
                Recursive = true,
            };
            kind.AcceptOnlyFromAmong("fast", "safe");
            kind.AddAlias("-k");
            kind.AddCompletions(CompletionSources.File);
            kind.AllowMultipleArgumentsPerToken = true;
            var verbose = new Option<bool>("--verbose", "-v");
            var target = new Argument<string>("target") { Arity = ArgumentArity.ZeroOrOne };
            target.DefaultValueFactory = _ => "default";
            var command = new Command("run", "Run.");
            command.AddOption(kind);
            command.AddOption(verbose);
            command.AddArgument(target);
            command.AddCommand(new Command("sub"));
            command.AddValidator(_ => { });
            command.SetAction(parseResult =>
            {
                var value = parseResult.GetValue(kind);
                return 0;
            });
            root.AddCommand(command);
            root.TreatUnmatchedTokensAsErrors = false;
            root.SetAction(parseResult => 0);
            var args = CommandLineParser.SplitCommandLine("run --kind fast");
            var replaced = new ResponseFileTokenReplacer();
            var config = new InvocationConfiguration();
            var builder = new CommandLineBuilder(root);
            builder.UseHelp().UseParseErrorReporting();
            var parseResult = root.Parse(args);
            parseResult.Invoke(config);
            var directive = "[parse]";
            """);

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);
        var rules = report.Findings.Select(finding => finding.RuleId).Distinct(StringComparer.Ordinal).Order().ToArray();

        Assert.Equal(
            [
                "SCL001", "SCL002", "SCL003", "SCL004", "SCL005", "SCL006", "SCL007", "SCL008", "SCL009",
                "SCL010", "SCL011", "SCL012", "SCL013", "SCL014", "SCL015", "SCL016", "SCL017", "SCL018",
                "SCL019", "SCL020", "SCL021", "SCL022", "SCL023",
            ],
            rules);

        Assert.Equal(1, report.FilesScanned);
        Assert.Equal(1, report.FilesWithFindings);
        Assert.All(report.Findings, finding =>
        {
            Assert.Equal("Program.cs", finding.File);
            Assert.True(finding.Line > 0);
            Assert.True(finding.Column > 0);
            Assert.False(string.IsNullOrWhiteSpace(finding.SclApi));
            Assert.False(string.IsNullOrWhiteSpace(finding.RespectEquivalent));
            Assert.False(string.IsNullOrWhiteSpace(finding.Note));
        });

        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL005" && finding.Construct == "RootCommand.SetAction" && finding.Severity == MigrationSeverity.Blocker);
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL005" && finding.Construct == "SetAction" && finding.Severity == MigrationSeverity.Warning);
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL017" && finding.Severity == MigrationSeverity.Blocker);
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL003" && finding.Severity == MigrationSeverity.Info);
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL011" && finding.Construct == "GetValue");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL012" && finding.Construct == "Parse");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL012" && finding.Construct == "Invoke");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL010" && finding.Construct == "AddCompletions");
        Assert.DoesNotContain(report.Findings, finding => finding.RuleId == "SCL010" && finding.Construct == "CompletionSources");
        Assert.Equal(1, report.Findings.Count(finding => finding.RuleId == "SCL017"));
    }

    [Fact]
    public void ScanExcludesBuildDirectoriesAndNonCSharpFiles()
    {
        using var temp = new TempDirectory();
        temp.Write("src/App.cs", "using System.CommandLine; var option = new Option<string>(\"--name\");");
        temp.Write("bin/Generated.cs", "using System.CommandLine; var option = new Option<string>(\"--bin\");");
        temp.Write("obj/Generated.cs", "using System.CommandLine; var option = new Option<string>(\"--obj\");");
        temp.Write(".git/Generated.cs", "using System.CommandLine; var option = new Option<string>(\"--git\");");
        temp.Write("node_modules/Generated.cs", "using System.CommandLine; var option = new Option<string>(\"--node\");");
        temp.Write("src/notes.txt", "new Option<string>(\"--text\")");

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.Equal(1, report.FilesScanned);
        var finding = Assert.Single(report.Findings);
        Assert.Equal("src/App.cs", finding.File);
        Assert.Equal("SCL003", finding.RuleId);
    }

    [Fact]
    public void ScanHandlesSingleFilesMalformedSourceAndEmptyDirectories()
    {
        using var temp = new TempDirectory();
        var file = temp.Write("Single.cs", "using System.CommandLine; var cmd = new Command(\"run\");");
        temp.Write("broken.cs", "using System.CommandLine;\nclass {\nvar option = new Option<string>(\"--x\");\n}\n");
        var emptyDirectory = Path.Combine(temp.Path, "empty");
        Directory.CreateDirectory(emptyDirectory);

        var single = MigrationScanner.Scan(file, TestContext.Current.CancellationToken);
        Assert.Equal(file, single.Target);
        Assert.Equal(1, single.FilesScanned);
        Assert.Equal("Single.cs", Assert.Single(single.Findings).File);

        var malformed = MigrationScanner.Scan(Path.Combine(temp.Path, "broken.cs"), TestContext.Current.CancellationToken);
        Assert.Equal(1, malformed.FilesScanned);
        Assert.NotEmpty(malformed.Findings);

        var empty = MigrationScanner.Scan(emptyDirectory, TestContext.Current.CancellationToken);
        Assert.Equal(0, empty.FilesScanned);
        Assert.Empty(empty.Findings);

        Assert.Throws<FileNotFoundException>(
            () => MigrationScanner.Scan(Path.Combine(temp.Path, "does-not-exist"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ScanRecognizesImplicitAndFullyQualifiedDeclarations()
    {
        using var temp = new TempDirectory();
        temp.Write(
            "Program.cs",
            """
            System.CommandLine.RootCommand root = new("app");
            System.CommandLine.Option<string> option = new("--name");
            System.CommandLine.Argument<int> count = new("count");
            System.CommandLine.Command child = new("run");
            root.SetAction(parseResult => 0);
            """);

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL001" && finding.Construct == "RootCommand");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL002" && finding.Construct == "Command");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL003" && finding.Construct == "Option<T>");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL004" && finding.Construct == "Argument<T>");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL005" && finding.Construct == "RootCommand.SetAction" && finding.Severity == MigrationSeverity.Blocker);
    }

    [Fact]
    public void ScanAvoidsUnrelatedGetValueAndDuplicateCompletionSources()
    {
        using var temp = new TempDirectory();
        temp.Write(
            "Other.cs",
            """
            using System.CommandLine;
            var map = new Dictionary<string, string>();
            var value = map.GetValue("key");
            var option = new Option<string>("--name");
            option.AddCompletions(CompletionSources.File);
            """);

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(report.Findings, finding => finding.RuleId == "SCL011");
        Assert.Single(report.Findings, finding => finding.RuleId == "SCL010");
        Assert.DoesNotContain(report.Findings, finding => finding.RuleId == "SCL010" && finding.Construct == "CompletionSources");
    }

    [Fact]
    public void ScanDoesNotFlagFilesWithoutSystemCommandLineEvidence()
    {
        using var temp = new TempDirectory();
        temp.Write("Plain.cs", "var text = \"[parse]\"; Console.WriteLine(text);");

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.Equal(1, report.FilesScanned);
        Assert.Empty(report.Findings);
    }

    [Fact]
    public void FormatterProducesStableTextMarkdownAndJson()
    {
        var report = new MigrationReport(
            "src",
            2,
            ImmutableArray.Create(
                new MigrationFinding(
                    "SCL005",
                    "SetAction",
                    MigrationSeverity.Warning,
                    "src/Program.cs",
                    12,
                    5,
                    "command.SetAction(parseResult => ...)",
                    "Handler(id, handler)",
                    "Read context.Values."),
                new MigrationFinding(
                    "SCL017",
                    "Directive [parse]",
                    MigrationSeverity.Blocker,
                    "src/Program.cs",
                    20,
                    9,
                    "\"[parse]\"",
                    "--help --json",
                    "Directives are not executed.")),
            ImmutableArray<MigrationSkippedFile>.Empty);

        var text = MigrationReportFormatter.FormatText(report);
        Assert.Contains("Respect.CommandLine migration report", text, StringComparison.Ordinal);
        Assert.Contains("Findings: 2 (1 blockers, 1 warnings, 0 info)", text, StringComparison.Ordinal);
        Assert.Contains("src/Program.cs:12:5  [warning] SCL005 SetAction", text, StringComparison.Ordinal);
        Assert.Contains("  SCL: command.SetAction(parseResult => ...)", text, StringComparison.Ordinal);
        Assert.Contains("  Respect: Handler(id, handler)", text, StringComparison.Ordinal);
        Assert.EndsWith("Note: Directives are not executed.", text, StringComparison.Ordinal);

        var markdown = MigrationReportFormatter.FormatMarkdown(report);
        Assert.StartsWith("# Respect.CommandLine migration report", markdown, StringComparison.Ordinal);
        Assert.Contains("### `src/Program.cs:12:5` — `SCL005` SetAction (warning)", markdown, StringComparison.Ordinal);
        Assert.Contains("- **Respect.CommandLine:** Handler(id, handler)", markdown, StringComparison.Ordinal);

        var json = MigrationReportFormatter.FormatJson(report);
        var parsed = JsonNode.Parse(json)!.AsObject();
        Assert.Equal(1, (int?)parsed["version"]);
        Assert.Equal("src", (string?)parsed["target"]);
        Assert.Equal(2, (int?)parsed["filesScanned"]);
        Assert.Equal(1, (int?)parsed["filesWithFindings"]);
        Assert.Equal(1, (int?)parsed["counts"]!["blockers"]);
        Assert.Equal(1, (int?)parsed["counts"]!["warnings"]);
        Assert.Equal(0, (int?)parsed["counts"]!["infos"]);
        Assert.Equal(2, parsed["findings"]!.AsArray().Count);
        Assert.Equal("SCL005", (string?)parsed["findings"]![0]!["rule"]);
        Assert.Equal("Handler(id, handler)", (string?)parsed["findings"]![0]!["respectEquivalent"]);
        Assert.Empty(parsed["skippedFiles"]!.AsArray());

        Assert.Throws<ArgumentException>(() => MigrationReportFormatter.Format(report, "xml"));
    }

    [Fact]
    public void FormatterReportsNoFindingsCleanly()
    {
        var report = new MigrationReport(
            ".",
            3,
            ImmutableArray<MigrationFinding>.Empty,
            ImmutableArray<MigrationSkippedFile>.Empty);

        Assert.Contains("No System.CommandLine constructs found.", MigrationReportFormatter.FormatText(report), StringComparison.Ordinal);
        Assert.Contains("No System.CommandLine constructs found.", MigrationReportFormatter.FormatMarkdown(report), StringComparison.Ordinal);
        var json = JsonNode.Parse(MigrationReportFormatter.FormatJson(report))!.AsObject();
        Assert.Empty(json["findings"]!.AsArray());
        Assert.Equal(0, (int?)json["counts"]!["blockers"]);
    }

    [Fact]
    public async Task CliScanReportsCapturedDataAndHonorsFailOnAndOutput()
    {
        using var temp = new TempDirectory();
        temp.Write(
            "Program.cs",
            """
            using System.CommandLine;
            var command = new Command("run");
            command.SetAction(parseResult => 0);
            """);
        var application = MigrationCli.BuildApplication();

        var defaultRun = await application.ExecuteAsync(
            ["scan", temp.Path, "--format", "json"],
            TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, defaultRun.ExitCode);
        var data = defaultRun.Envelope.Data!.AsObject();
        Assert.Equal(1, (int?)data["filesScanned"]);
        Assert.Equal(1, (int?)data["counts"]!["warnings"]);
        Assert.NotEmpty(data["findings"]!.AsArray());

        var failOnWarnings = await application.ExecuteAsync(
            ["scan", temp.Path, "--fail-on", "warnings"],
            TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Failure, failOnWarnings.ExitCode);
        Assert.NotNull(failOnWarnings.Envelope.Data);

        var failOnBlockers = await application.ExecuteAsync(
            ["scan", temp.Path, "--fail-on", "blockers"],
            TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, failOnBlockers.ExitCode);

        var outputPath = Path.Combine(temp.Path, "reports", "migration.md");
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var outputRun = await application.ExecuteAsync(
            ["scan", temp.Path, "--format", "markdown", "--output", outputPath],
            TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, outputRun.ExitCode);
        Assert.True(File.Exists(outputPath));
        Assert.StartsWith("# Respect.CommandLine migration report", await File.ReadAllTextAsync(outputPath, TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliScanReportsMissingPathAndExposesOptions()
    {
        using var temp = new TempDirectory();
        var application = MigrationCli.BuildApplication();

        var missing = await application.ExecuteAsync(
            ["scan", Path.Combine(temp.Path, "missing")],
            TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Failure, missing.ExitCode);
        var diagnostic = Assert.Single(missing.Envelope.Diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidValue, diagnostic.Code);
        Assert.Equal("path", diagnostic.Target);
        Assert.Contains("Path not found", diagnostic.Message, StringComparison.Ordinal);

        var nonCs = await application.ExecuteAsync(
            ["scan", temp.Write("not-cs.txt", "text")],
            TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Failure, nonCs.ExitCode);
        Assert.Equal(DiagnosticCodes.InvalidValue, Assert.Single(nonCs.Envelope.Diagnostics).Code);

        var version = await application.ExecuteAsync(["--version"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, version.ExitCode);
        Assert.Contains(MigrationCli.ToolVersion(), version.Envelope.Data?.ToJsonString() ?? version.Text, StringComparison.Ordinal);

        var descriptor = application.Catalog.TryGetById(new CommandId("respect-migrate.scan"), out var scan);
        Assert.True(descriptor);
        Assert.NotNull(scan);
        Assert.Contains(scan.Descriptor.Options, option => option.Name == "format");
        Assert.Contains(scan.Descriptor.Options, option => option.Name == "output");
        Assert.Contains(scan.Descriptor.Options, option => option.Name == "force");
        Assert.Contains(scan.Descriptor.Options, option => option.Name == "fail-on");
    }

    [Fact]
    public void ScanSkipsSymlinkedFilesAndRejectsSymlinkTargets()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = new TempDirectory();
        var real = temp.Write("real.cs", "using System.CommandLine; var option = new Option<string>(\"--real\");");
        var link = Path.Combine(temp.Path, "link.cs");
        File.CreateSymbolicLink(link, real);

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.Equal(1, report.FilesScanned);
        Assert.Equal("real.cs", Assert.Single(report.Findings).File);
        var skipped = Assert.Single(report.SkippedFiles);
        Assert.Equal("link.cs", skipped.File);
        Assert.Contains("symbolic link", skipped.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<IOException>(() => MigrationScanner.Scan(link, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ScanSkipsOversizedFilesAndReportsSkippedEntries()
    {
        using var temp = new TempDirectory();
        temp.Write("Small.cs", "using System.CommandLine; var option = new Option<string>(\"--small\");");
        var largePath = temp.Write("Large.cs", string.Empty);
        using (var stream = new FileStream(largePath, FileMode.Truncate, FileAccess.Write))
        {
            stream.SetLength(MigrationScanner.MaxFileBytes + 1);
        }

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.Equal(1, report.FilesScanned);
        Assert.Equal("Small.cs", Assert.Single(report.Findings).File);
        var skipped = Assert.Single(report.SkippedFiles);
        Assert.Equal("Large.cs", skipped.File);
        Assert.Contains("exceeds", skipped.Reason, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<IOException>(
            () => MigrationScanner.Scan(largePath, TestContext.Current.CancellationToken));

        var text = MigrationReportFormatter.FormatText(report);
        Assert.Contains("Skipped files: 1", text, StringComparison.Ordinal);
        Assert.Contains("Skipped:\n  Large.cs", text, StringComparison.Ordinal);

        var markdown = MigrationReportFormatter.FormatMarkdown(report);
        Assert.Contains("## Skipped files", markdown, StringComparison.Ordinal);

        var json = JsonNode.Parse(MigrationReportFormatter.FormatJson(report))!.AsObject();
        Assert.Equal("Large.cs", (string?)json["skippedFiles"]![0]!["file"]);
    }

    [Fact]
    public void ScanSurvivesDeepMemberAccessChainsAndStripsControlCharacters()
    {
        using var temp = new TempDirectory();
        var chain = "root" + string.Concat(Enumerable.Repeat(".next", 4000));
        temp.Write(
            "Deep.cs",
            "using System.CommandLine;\n" +
            "var root = new RootCommand(\"app\");\n" +
            "root.SetAction(p => 0);\n" +
            "var parsed = " + chain + ".Parse(args);\n" +
            "var option = new Option<string>(\"" + '\u001b' + "]0;title" + '\u0007' + "\");\n");

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL001");
        Assert.All(report.Findings, finding => Assert.DoesNotContain('\u001b', finding.SclApi));

        var text = MigrationReportFormatter.FormatText(report);
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain('\u0007', text);
    }

    [Fact]
    public void FormatterSanitizesControlCharactersAndUsesSafeMarkdownCodeSpans()
    {
        var report = new MigrationReport(
            "src\nforged",
            1,
            ImmutableArray.Create(
                new MigrationFinding(
                    "SCL005",
                    "SetAction",
                    MigrationSeverity.Warning,
                    "evil\n.cs",
                    1,
                    1,
                    "a``b`c\u001b",
                    "Handler(id, handler)",
                    "Note\u0007")),
            ImmutableArray.Create(new MigrationSkippedFile("link\n.cs", "bad\u001b reason")));

        var text = MigrationReportFormatter.FormatText(report);
        Assert.Contains("Target: src forged", text, StringComparison.Ordinal);
        Assert.Contains("evil .cs:1:1  [warning] SCL005 SetAction", text, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain('\u0007', text);
        Assert.Contains("link .cs  bad reason", text, StringComparison.Ordinal);

        var markdown = MigrationReportFormatter.FormatMarkdown(report);
        Assert.Contains("```a``b`c```", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain('\u001b', markdown);
        Assert.DoesNotContain('\u0007', markdown);
        Assert.DoesNotContain("src\nforged", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliRefusesToOverwriteOrFollowSymlinkForOutputWithoutForce()
    {
        using var temp = new TempDirectory();
        var source = temp.Write("Program.cs", "using System.CommandLine; var command = new Command(\"run\");");
        var application = MigrationCli.BuildApplication();
        var outputPath = Path.Combine(temp.Path, "report.txt");
        await File.WriteAllTextAsync(outputPath, "keep me", TestContext.Current.CancellationToken);

        var refused = await application.ExecuteAsync(
            ["scan", source, "--output", outputPath],
            TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Failure, refused.ExitCode);
        Assert.Equal("keep me", await File.ReadAllTextAsync(outputPath, TestContext.Current.CancellationToken));
        var refusedDiagnostic = Assert.Single(refused.Envelope.Diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidValue, refusedDiagnostic.Code);
        Assert.Equal("output", refusedDiagnostic.Target);
        Assert.Contains("--force", refusedDiagnostic.Message, StringComparison.Ordinal);

        var forced = await application.ExecuteAsync(
            ["scan", source, "--output", outputPath, "--force"],
            TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, forced.ExitCode);
        Assert.StartsWith("Respect.CommandLine migration report", await File.ReadAllTextAsync(outputPath, TestContext.Current.CancellationToken), StringComparison.Ordinal);

        var directoryOutput = await application.ExecuteAsync(
            ["scan", source, "--output", temp.Path],
            TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Failure, directoryOutput.ExitCode);
        Assert.Contains("directory", Assert.Single(directoryOutput.Envelope.Diagnostics).Message, StringComparison.OrdinalIgnoreCase);

        if (!OperatingSystem.IsWindows())
        {
            var target = temp.Write("target.txt", "untouched");
            var link = Path.Combine(temp.Path, "report-link.txt");
            File.CreateSymbolicLink(link, target);

            var symlinkRefused = await application.ExecuteAsync(
                ["scan", source, "--output", link, "--force"],
                TestContext.Current.CancellationToken);
            Assert.Equal(ExitCodes.Failure, symlinkRefused.ExitCode);
            Assert.Contains("symbolic link", Assert.Single(symlinkRefused.Envelope.Diagnostics).Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("untouched", await File.ReadAllTextAsync(target, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public void ScanDetectsSystemCommandLine3CollectionApisAndChainedCalls()
    {
        using var temp = new TempDirectory();
        temp.Write(
            "Program.cs",
            """
            using System.CommandLine;
            using System.CommandLine.Parsing;
            var root = new RootCommand("app");
            var option = new Option<string>("--kind");
            var arg = new Argument<string>("target");
            var child = new Command("run");
            child.Options.Add(option);
            child.Arguments.Add(arg);
            child.Subcommands.Add(new Command("sub"));
            child.Add(option);
            root.Add(child);
            root.Subcommands.Add(child);
            var result = root.Parse(args);
            var value = result.GetValue(option);
            var nested = root.Parse(args).GetValue(option);
            return root.Parse(args).Invoke();
            """);

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL007" && finding.Construct == "Options.Add");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL007" && finding.Construct == "Arguments.Add");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL007" && finding.Construct == "AddOption");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL006" && finding.Construct == "Subcommands.Add");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL006" && finding.Construct == "AddCommand");
        Assert.True(report.Findings.Count(finding => finding.RuleId == "SCL011") >= 2);
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL012" && finding.Construct == "Parse");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL012" && finding.Construct == "Invoke");
    }

    [Fact]
    public void ScanInfersParseResultCommandAndLambdaParameters()
    {
        using var temp = new TempDirectory();
        temp.Write(
            "Program.cs",
            """
            using System.CommandLine;
            var root = new RootCommand("app");
            var option = new Option<string>("--x");
            var result = root.Parse(args);
            var a = result.GetValue(option);
            var b = result.Invoke();
            var cli = new Command("run");
            cli.Parse(args);
            var command = new Command("other");
            command.SetAction(pr => pr.GetValue(option));
            """);

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.Equal(2, report.Findings.Count(finding => finding.RuleId == "SCL011" && finding.Construct == "GetValue"));
        Assert.Equal(2, report.Findings.Count(finding => finding.RuleId == "SCL012" && finding.Construct == "Parse"));
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL012" && finding.Construct == "Invoke");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL005" && finding.Severity == MigrationSeverity.Warning);
    }

    [Fact]
    public void ScanDetects3xParserConfigurationBuilderAndProgrammaticDirectives()
    {
        using var temp = new TempDirectory();
        temp.Write(
            "Program.cs",
            """
            using System.CommandLine;
            using System.CommandLine.Builder;
            using System.CommandLine.Parsing;
            var root = new RootCommand("app");
            var configuration = new ParserConfiguration
            {
                EnablePosixBundling = false,
                ResponseFileTokenReplacer = null,
            };
            var builder = new CommandLineBuilder(root).UseDefaults().Build();
            root.Add(new DiagramDirective());
            root.Directives.Add(new EnvironmentVariablesDirective());
            var legacy = new ResponseFileTokenReplacer();
            var context = new InvocationContext();
            return await builder.InvokeAsync(args);
            """);

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL024" && finding.Construct == "ParserConfiguration");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL024" && finding.Construct == "EnablePosixBundling");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL014" && finding.Construct == "ResponseFileTokenReplacer");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL016" && finding.Construct == "UseDefaults");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL012" && finding.Construct == "InvokeAsync");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL017" && finding.Construct == "DiagramDirective");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL017" && finding.Construct == "EnvironmentVariablesDirective");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL015" && finding.Construct == "InvocationContext");
    }

    [Fact]
    public void ScanAvoidsRootFalsePositiveAndProseDirectiveFalsePositives()
    {
        using var temp = new TempDirectory();
        temp.Write(
            "Program.cs",
            """
            using System.CommandLine;
            var rootSubcommand = new Command("logs");
            rootSubcommand.SetAction(pr => 0);
            var description = "Configure with [env:APP_MODE] or run [parse].";
            var text = "Use [parse] to debug";
            var root = new RootCommand("app");
            root.SetAction(pr => 0);
            """);

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(report.Findings, finding => finding.RuleId == "SCL017");
        Assert.Contains(
            report.Findings,
            finding => finding.RuleId == "SCL005" && finding.Line == 3 && finding.Construct == "SetAction" && finding.Severity == MigrationSeverity.Warning);
        Assert.Contains(
            report.Findings,
            finding => finding.RuleId == "SCL005" && finding.Line == 7 && finding.Severity == MigrationSeverity.Blocker);
    }

    [Fact]
    public void ScanRecognizesFullyQualifiedStaticMembersAndLegacyGetters()
    {
        using var temp = new TempDirectory();
        temp.Write(
            "Program.cs",
            """
            using System.CommandLine;
            var arity = System.CommandLine.ArgumentArity.ExactlyOne;
            var sources = System.CommandLine.CompletionSources.File;
            var result = root.Parse(args);
            var a = result.GetValueForOption(option);
            var b = result.GetValueForArgument(argument);
            """);

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL019" && finding.Construct == "ArgumentArity");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL010" && finding.Construct == "CompletionSources");
        Assert.Equal(2, report.Findings.Count(finding => finding.RuleId == "SCL011"));
    }

    [Fact]
    public void ScanRecognizesTargetTypedCreationsAndBlockLambdaCompletions()
    {
        using var temp = new TempDirectory();
        temp.Write(
            "Program.cs",
            """
            using System.CommandLine;
            var options = new List<Option<string>> { new("--a") };
            Option<string>[] array = [new("--x")];
            static Option<string> MakeOption() => new("--x");
            static Command CreateCommand() { return new("run"); }
            command.AddOption(new("--y"));
            var option = new Option<string>("--z");
            option.AddCompletions(_ => { return CompletionSources.File; });
            option.CompletionSources.Add(ctx => []);
            """);

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.True(report.Findings.Count(finding => finding.RuleId == "SCL003") >= 5);
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL002" && finding.Construct == "Command");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL010" && finding.Construct == "AddCompletions");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL010" && finding.Construct == "CompletionSources.Add");
        Assert.DoesNotContain(report.Findings, finding => finding.RuleId == "SCL010" && finding.Construct == "CompletionSources");
    }

    [Fact]
    public void ScanIgnoresUnrelatedObjectsWithSystemCommandLineUsingAndNestedUsingsCount()
    {
        using var temp = new TempDirectory();
        temp.Write(
            "Config.cs",
            """
            using System.CommandLine;
            var c = new Config2
            {
                Recursive = true,
                Aliases = "a",
                DefaultValue = 3,
                TreatUnmatchedTokensAsErrors = false,
            };
            class Config2
            {
                public bool Recursive { get; set; }
                public string Aliases { get; set; } = "";
                public int DefaultValue { get; set; }
                public bool TreatUnmatchedTokensAsErrors { get; set; }
            }
            """);
        temp.Write(
            "Nested.cs",
            """
            namespace App
            {
                using System.CommandLine;
                class X
                {
                    void M()
                    {
                        var token = "[parse] [suggest]";
                        var interpolated = $"[parse]";
                    }
                }
            }
            """);

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(report.Findings, finding => finding.File == "Config.cs");
        Assert.Equal(3, report.Findings.Count(finding => finding.File == "Nested.cs" && finding.RuleId == "SCL017"));
    }

    [Fact]
    public void ScanReportsPropertyAssignmentsAndDoesNotDuplicateBuilderFindings()
    {
        using var temp = new TempDirectory();
        temp.Write(
            "Program.cs",
            """
            using System.CommandLine;
            using System.CommandLine.Builder;
            var root = new RootCommand("app");
            var option = new Option<bool>("--force") { Required = true, CustomParser = r => true };
            option.Recursive = true;
            var arg = new Argument<string>("rest") { CaptureRemainingTokens = true };
            CommandLineBuilder builder = new(new RootCommand("app"));
            var config = new ParserConfiguration { EnablePosixBundling = false, ResponseFileTokenReplacer = null };
            """);

        var report = MigrationScanner.Scan(temp.Path, TestContext.Current.CancellationToken);

        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL003" && finding.Construct == "Required");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL025" && finding.Construct == "CustomParser");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL018" && finding.Construct == "Recursive");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL022" && finding.Construct == "CaptureRemainingTokens");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL024" && finding.Construct == "EnablePosixBundling");
        Assert.Contains(report.Findings, finding => finding.RuleId == "SCL014" && finding.Construct == "ResponseFileTokenReplacer");
        Assert.Equal(1, report.Findings.Count(finding => finding.RuleId == "SCL016" && finding.Construct == "CommandLineBuilder"));
    }

    [Fact]
    public async Task CliProseOutputRawJsonCancellationAndInvalidFormat()
    {
        using var temp = new TempDirectory();
        temp.Write("Program.cs", "using System.CommandLine; var root = new RootCommand(\"app\"); root.SetAction(p => 0);");
        var standardOutput = new StringWriter();
        var standardError = new StringWriter();
        var application = MigrationCli.BuildApplication(new ApplicationOptions
        {
            Name = "respect-migrate",
            Version = "test",
            StandardOutput = standardOutput,
            StandardError = standardError,
            Terminal = TerminalCapabilities.Plain,
        });

        var raw = await application.RunAsync(["scan", temp.Path, "--format", "json"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, raw);
        var parsed = JsonNode.Parse(standardOutput.ToString())!.AsObject();
        Assert.Equal(1, (int?)parsed["filesScanned"]);
        Assert.Equal(string.Empty, standardError.ToString());

        standardOutput.GetStringBuilder().Clear();
        var reportPath = Path.Combine(temp.Path, "report.txt");
        var output = await application.RunAsync(
            ["scan", temp.Path, "--output", reportPath],
            TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, output);
        Assert.Contains("Wrote text report to", standardOutput.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(reportPath));

        standardOutput.GetStringBuilder().Clear();
        var blocked = await application.RunAsync(
            ["scan", temp.Path, "--fail-on", "blockers"],
            TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Failure, blocked);
        Assert.Contains("RootCommand.SetAction", standardOutput.ToString(), StringComparison.Ordinal);

        standardOutput.GetStringBuilder().Clear();
        standardError.GetStringBuilder().Clear();
        var invalidFormat = await application.RunAsync(
            ["scan", temp.Path, "--format", "xml"],
            TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.UsageError, invalidFormat);
        Assert.NotEqual(string.Empty, standardError.ToString());

        using var cancelledToken = new CancellationTokenSource();
        cancelledToken.Cancel();
        var cancelled = await application.ExecuteAsync(["scan", temp.Path], cancelledToken.Token);
        Assert.Equal(ExitCodes.Cancelled, cancelled.ExitCode);
        Assert.Contains(cancelled.Envelope.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.Cancelled);
    }

    private sealed class TempDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("respect-migrate-tests-").FullName;

        internal string Write(string relativePath, string content)
        {
            var path = System.IO.Path.Combine(Path, relativePath);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
