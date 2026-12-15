using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers <see cref="CommandLineApplication"/> end to end: routing, parsing, binding, help,
/// version, environment fallbacks, POSIX mode, and how every exit path maps to a code.
/// </summary>
/// <remarks>
/// <para>
/// Each test builds a fresh registry (a <c>build</c>, a <c>clean</c>, and a <c>cache</c> group
/// whose only child <c>clear</c> is attached by <see cref="CommandContribution.ParentPath"/>) and
/// a fresh <see cref="ApplicationOptions"/> with StringWriter outputs and a dictionary-backed
/// environment reader, so nothing here touches the real console or the real environment. The
/// application's own handler registry registers the <c>build</c> delegate when a test needs a
/// running command.
/// </para>
/// </remarks>
public sealed class CommandLineApplicationTests
{
    private const string BuildId = "acme.build";

    // ---- Help, version, and routing --------------------------------------------------------

    [Fact]
    public async Task ABareInvocationShowsRootHelpAndExitsZero()
    {
        var (app, stdout, stderr, _) = BuildAcme();

        var exit = await app.RunAsync([], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());

        var help = stdout.ToString();
        Assert.Contains("build", help);
        Assert.Contains("cache", help);
    }

    [Fact]
    public async Task ValidOptionsWithoutACommandShowRootHelp()
    {
        var (app, stdout, stderr, _) = BuildAcme();

        var exit = await app.RunAsync(["--no-color"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        Assert.Contains("build", stdout.ToString());
    }

    [Fact]
    public async Task AValidSeparatorWithoutACommandShowsRootHelp()
    {
        var (app, stdout, stderr, _) = BuildAcme();

        var exit = await app.RunAsync(["--"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        Assert.Contains("build", stdout.ToString());
    }

    [Fact]
    public async Task JsonWithoutACommandProducesAHelpEnvelope()
    {
        var (app, stdout, stderr, _) = BuildAcme();

        var exit = await app.RunAsync(["--json"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());

        var json = JsonNode.Parse(stdout.ToString().Trim())?.AsObject();
        Assert.Equal("Success", (string?)json?["status"]);
        Assert.Null(json?["commandId"]);
        Assert.NotNull(json?["data"]);
    }

    [Fact]
    public async Task AnUnknownCommandReportsUsageOnStderrAndNothingOnStdout()
    {
        var (app, stdout, stderr, _) = BuildAcme();

        var exit = await app.RunAsync(["buld"], TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Equal("", stdout.ToString());

        var err = stderr.ToString();
        Assert.Contains("RCL1001", err);
        Assert.Contains("did you mean", err);
        Assert.Contains("build", err);
        Assert.Contains("\nUSAGE\n", err);
        Assert.DoesNotContain("Usage: ", err);
        Assert.Contains("Try 'acme --help' for more information.", err);
    }

    [Fact]
    public async Task AMissingOperandOrUnknownOptionFailsWithUsageOnStderr()
    {
        var (app, stdout, stderr, _) = BuildAcme();

        // Missing the required PROJECT operand.
        var missing = await app.RunAsync(["build", "-o", "out"], TestContext.Current.CancellationToken);

        Assert.Equal(2, missing);
        Assert.Equal("", stdout.ToString());
        Assert.Contains("\nUSAGE\n", stderr.ToString());

        // An option nobody declared.
        var unknown = await app.RunAsync(["build", "--nope"], TestContext.Current.CancellationToken);

        Assert.Equal(2, unknown);
        Assert.Equal("", stdout.ToString());
        Assert.Contains("RCL1002", stderr.ToString());
        Assert.Contains("\nUSAGE\n", stderr.ToString());
    }

    [Fact]
    public async Task AGroupsBareInvocationIsAUsageErrorWithRcl1013()
    {
        var (app, stdout, stderr, _) = BuildAcme();

        var exit = await app.RunAsync(["cache"], TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Contains("RCL1013", stderr.ToString());
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task ADeprecatedGroupWarnsWhenReachedThroughItsSubcommand()
    {
        var (app, stdout, stderr, _) = BuildAcme();
        app.Registry.Register(
        [
            CommandBuilder.Create("acme.old", "old").Deprecated("Use 'build' instead.")
                .ToContribution("acme"),
            CommandBuilder.Create("acme.old.sub", "sub").ToContribution("acme", "old"),
        ]);
        app.Handlers.Add(new CommandId("acme.old.sub"), _ => 0);

        var exit = await app.RunAsync(["old", "sub"], TestContext.Current.CancellationToken);

        // The route walked through `old', and the person typing is told about that group's
        // deprecation even though the command that ran was its child. The defect this replaced:
        // the router collected the warning and nobody reported it, so `app old sub' ran silently.
        Assert.Equal(0, exit);
        Assert.Contains("RCL3004", stderr.ToString());
        Assert.Contains("Use 'build' instead.", stderr.ToString());
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task ADeprecatedCommandWarnsExactlyOnce()
    {
        var (app, _, stderr, _) = BuildAcme();
        app.Registry.Register(
            CommandBuilder.Create("acme.old", "old").Deprecated("Use 'build' instead.")
                .ToContribution("acme"));
        app.Handlers.Add(new CommandId("acme.old"), _ => 0);

        var exit = await app.RunAsync(["old"], TestContext.Current.CancellationToken);

        // Once. The router is the single source of RCL3004 — it warns about the final command as
        // it walks past — and nothing else in the run repeats it.
        Assert.Equal(0, exit);
        Assert.Equal(1, Regex.Count(stderr.ToString(), "RCL3004"));
    }

    [Fact]
    public async Task AResolvedCommandWithNoHandlerFailsWithRcl3001AsExitOne()
    {
        var (app, stdout, stderr, _) = BuildAcme();

        var exit = await app.RunAsync(["cache", "clear"], TestContext.Current.CancellationToken);

        Assert.Equal(1, exit);
        Assert.Contains("RCL3001", stderr.ToString());
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task HelpForACommandWinsOverABrokenCommandLine()
    {
        var (app, stdout, stderr, _) = BuildAcme();

        var exit = await app.RunAsync(["build", "--help"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        Assert.Contains("acme build", stdout.ToString());
    }

    [Fact]
    public async Task HelpBeatsVersionWhenBothAreRequested()
    {
        var (app, stdout, _, _) = BuildAcme();

        var exit = await app.RunAsync(["--help", "--version"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);

        var help = stdout.ToString();
        Assert.Contains("build", help);
        Assert.DoesNotContain("1.2.3", help);
    }

    [Fact]
    public async Task VersionPrintsNameAndVersionAndExitsZero()
    {
        var (app, stdout, stderr, _) = BuildAcme();

        var exit = await app.RunAsync(["--version"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal("acme 1.2.3", stdout.ToString().Trim());
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task VersionStillReportsAnUnknownCommand()
    {
        var (app, stdout, stderr, _) = BuildAcme();

        var exit = await app.RunAsync(["--version", "buld"], TestContext.Current.CancellationToken);

        // The version request is granted — exit 0, the line on stdout — but the RCL1001 the
        // router produced for `buld' is reported alongside rather than swallowed. The defect
        // this replaced: the early return printed the version and dropped the diagnostic, so a
        // user who mistyped a command was told all is well.
        Assert.Equal(0, exit);
        Assert.Contains("acme 1.2.3", stdout.ToString());
        Assert.Contains("RCL1001", stderr.ToString());
        Assert.Contains("buld", stderr.ToString());
    }

    [Fact]
    public async Task VersionStillReportsAnUnknownCommandInTheJsonEnvelope()
    {
        var (app, stdout, _, _) = BuildAcme();

        var exit = await app.RunAsync(["--json", "--version", "buld"], TestContext.Current.CancellationToken);

        // A script asked for machine-readable output; the same honesty applies, and the
        // diagnostic arrives inside the envelope rather than as prose in front of it.
        Assert.Equal(0, exit);

        var json = JsonNode.Parse(stdout.ToString().Trim())?.AsObject();
        var diagnostic = Assert.Single(json?["diagnostics"]?.AsArray()!);

        Assert.Equal("RCL1001", (string?)diagnostic?["code"]);
        Assert.Equal("buld", (string?)diagnostic?["target"]);
    }

    [Fact]
    public async Task HelpForAGroupListsItsSubcommand()
    {
        var (app, stdout, _, _) = BuildAcme();

        var exit = await app.RunAsync(["cache", "--help"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Contains("clear", stdout.ToString());
    }

    // ---- A running command -----------------------------------------------------------------

    [Fact]
    public async Task ASuccessfulRunReturnsZeroAndExposesTheBoundValues()
    {
        var (app, _, _, _) = BuildAcme();
        string? seenOutput = null, seenProject = null;
        int? seenJobs = null;

        app.Handlers.Add(new CommandId(BuildId), context =>
        {
            seenOutput = context.Values.GetValue<string>("output");
            seenProject = context.Values.GetValue<string>("project");
            seenJobs = context.Values.GetValue<int>("jobs");
            return 0;
        });

        var exit = await app.RunAsync(["build", "-o", "out", "proj"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal("out", seenOutput);
        Assert.Equal("proj", seenProject);
        Assert.Equal(1, seenJobs);
    }

    [Fact]
    public async Task AHandlerReturningThreeMakesRunAsyncReturnThree()
    {
        var (app, _, _, _) = BuildAcme();
        app.Handlers.Add(new CommandId(BuildId), _ => 3);

        var exit = await app.RunAsync(["build", "-o", "out", "proj"], TestContext.Current.CancellationToken);

        Assert.Equal(3, exit);
    }

    // ---- Environment and POSIX -------------------------------------------------------------

    [Fact]
    public async Task TheEnvironmentSuppliesAbsentJobs()
    {
        var (app, _, _, env) = BuildAcme();
        env["ACME_JOBS"] = "4";
        int? seenJobs = null;
        app.Handlers.Add(new CommandId(BuildId), context =>
        {
            seenJobs = context.Values.GetValue<int>("jobs");
            return 0;
        });

        var exit = await app.RunAsync(["build", "-o", "out", "proj"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal(4, seenJobs);
    }

    [Fact]
    public async Task TheCommandLineBeatsTheEnvironment()
    {
        var (app, _, _, env) = BuildAcme();
        env["ACME_JOBS"] = "8";
        int? seenJobs = null;
        app.Handlers.Add(new CommandId(BuildId), context =>
        {
            seenJobs = context.Values.GetValue<int>("jobs");
            return 0;
        });

        var exit = await app.RunAsync(["build", "-o", "out", "proj", "-j2"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal(2, seenJobs);
    }

    [Fact]
    public async Task PosixlyCorrectMakesATrailingOptionAfterTheOperandAUnexpectedArgument()
    {
        // Read at construction, so the variable must be in place before the app is built.
        var (app, stdout, stderr, _) = BuildAcme(envSeed: new Dictionary<string, string?>
        {
            ["POSIXLY_CORRECT"] = "", // presence alone counts, matching glibc
        });

        var exit = await app.RunAsync(["build", "-o", "out", "proj", "-j4"], TestContext.Current.CancellationToken);

        Assert.Equal(2, exit);
        Assert.Equal("", stdout.ToString());
        Assert.Contains("RCL1007", stderr.ToString());
        Assert.Contains("\nUSAGE\n", stderr.ToString());
    }

    [Fact]
    public async Task WithoutPosixlyCorrectATrailingOptionParsesNormally()
    {
        var (app, _, _, _) = BuildAcme();
        int? seenJobs = null;
        app.Handlers.Add(new CommandId(BuildId), context =>
        {
            seenJobs = context.Values.GetValue<int>("jobs");
            return 0;
        });

        var exit = await app.RunAsync(["build", "-o", "out", "proj", "-j4"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal(4, seenJobs);
    }

    [Fact]
    public async Task HonorPosixlyCorrectFalseIgnoresTheVariable()
    {
        var (app, _, _, _) = BuildAcme(
            honorPosixlyCorrect: false,
            envSeed: new Dictionary<string, string?> { ["POSIXLY_CORRECT"] = "1" });
        int? seenJobs = null;
        app.Handlers.Add(new CommandId(BuildId), context =>
        {
            seenJobs = context.Values.GetValue<int>("jobs");
            return 0;
        });

        var exit = await app.RunAsync(["build", "-o", "out", "proj", "-j4"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal(4, seenJobs);
    }

    // ---- Failure paths ---------------------------------------------------------------------

    [Fact]
    public async Task AThrowingHandlerBecomesRcl3002AndExitOne()
    {
        var (app, _, stderr, _) = BuildAcme();
        app.Handlers.Add(new CommandId(BuildId), _ => throw new InvalidOperationException("boom"));

        var exit = await app.RunAsync(["build", "-o", "out", "proj"], TestContext.Current.CancellationToken);

        Assert.Equal(1, exit);
        Assert.Contains("RCL3002", stderr.ToString());
        Assert.Contains("boom", stderr.ToString());
    }

    [Fact]
    public async Task RethrowHandlerExceptionsPropagatesTheException()
    {
        var (app, _, _, _) = BuildAcme(rethrow: true);
        app.Handlers.Add(new CommandId(BuildId), _ => throw new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await app.RunAsync(["build", "-o", "out", "proj"], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ACancelledRunIsExit130WithRcl3003()
    {
        var (app, _, stderr, _) = BuildAcme();
        app.Handlers.Add(new CommandId(BuildId), _ => throw new OperationCanceledException());

        // Warm the catalog so the cancellation reaches the handler rather than the snapshot build.
        await app.Registry.GetCatalogAsync(CancellationToken.None);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var exit = await app.RunAsync(["build", "-o", "out", "proj"], cts.Token);

        Assert.Equal(130, exit);
        Assert.Contains("RCL3003", stderr.ToString());
    }

    [Fact]
    public async Task CancellationDuringTheCatalogBuildStillWritesTheJsonEnvelope()
    {
        var registry = new CommandRegistry();
        registry.RegisterSource(new StubProvider("slow")
        {
            Behaviour = async cancellationToken =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return [];
            },
        });

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            StandardOutput = stdout,
            StandardError = stderr,
            Terminal = TerminalCapabilities.Plain,
            HandleConsoleCancellation = false,
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        var exit = await app.RunAsync(["--json"], cts.Token);

        Assert.Equal(ExitCodes.Cancelled, exit);
        Assert.Equal("", stderr.ToString());

        var json = JsonNode.Parse(stdout.ToString().Trim())?.AsObject();
        Assert.Equal("Cancelled", (string?)json?["status"]);
        Assert.Contains(
            json?["diagnostics"]?.AsArray() ?? [],
            diagnostic => (string?)diagnostic?["code"] == DiagnosticCodes.Cancelled);
    }

    // ---- Catalog trouble -------------------------------------------------------------------

    [Fact]
    public async Task ABrokenProviderDoesNotStopVersionOrHelp()
    {
        var (app, stdout, stderr, _) = BuildAcme();
        app.Registry.RegisterSource(new StubProvider("broken-plugin")
        {
            Behaviour = _ => throw new InvalidOperationException("boom"),
        });

        // The defect this replaced: one plugin throwing from GetCommandsAsync took every
        // invocation of the program down with it — `--version' and `--help' included — as an
        // unhandled exception. Both of these have to work when nothing else does.
        Assert.Equal(0, await app.RunAsync(["--version"], TestContext.Current.CancellationToken));
        Assert.Equal(0, await app.RunAsync(["--help"], TestContext.Current.CancellationToken));

        Assert.Contains("acme 1.2.3", stdout.ToString());
        Assert.Contains("RCL2007", stderr.ToString());
        Assert.Contains("broken-plugin", stderr.ToString());
    }

    [Fact]
    public async Task ABrokenProviderStillLeavesTheHostsOwnCommandsRunnable()
    {
        var (app, _, stderr, _) = BuildAcme();
        app.Handlers.Add(new CommandId(BuildId), _ => 0);
        app.Registry.RegisterSource(new StubProvider("broken-plugin")
        {
            Behaviour = _ => throw new InvalidOperationException("boom"),
        });

        var exit = await app.RunAsync(["build", "-o", "out", "proj"], TestContext.Current.CancellationToken);

        // Reported, and then out of the way: the command the user asked for is not the plugin's
        // and does not care that the plugin is broken.
        Assert.Equal(0, exit);
        Assert.Contains("RCL2007", stderr.ToString());
    }

    [Fact]
    public async Task ABrokenProviderReachesTheJsonEnvelope()
    {
        var (app, stdout, _, _) = BuildAcme();
        app.Handlers.Add(new CommandId(BuildId), _ => 0);
        app.Registry.RegisterSource(new StubProvider("broken-plugin")
        {
            Behaviour = _ => throw new InvalidOperationException("boom"),
        });

        var exit = await app.RunAsync(
            ["--json", "build", "-o", "out", "proj"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);

        // A script asked for machine-readable output, so the failure arrives inside the envelope
        // rather than as a line of prose in front of it.
        var json = JsonNode.Parse(stdout.ToString().Trim())?.AsObject();
        var diagnostic = Assert.Single(json?["diagnostics"]?.AsArray()!);

        Assert.Equal("RCL2007", (string?)diagnostic?["code"]);
        Assert.Equal("broken-plugin", (string?)diagnostic?["target"]);
    }

    [Fact]
    public async Task ACatalogErrorDoesNotFailTheRunByDefault()
    {
        var (app, stdout, stderr, _) = BuildAcme(conflicts: ConflictPolicy.Fail);
        app.Registry.Register(CommandBuilder.Create("plugin.build", "build").ToContribution("plugin"));

        var exit = await app.RunAsync(["--version"], TestContext.Current.CancellationToken);

        // Reported but survivable, which is the default because a collision between two plugins
        // is not a reason to refuse a command line that touches neither.
        Assert.Equal(0, exit);
        Assert.Contains("RCL2003", stderr.ToString());
        Assert.Contains("acme 1.2.3", stdout.ToString());
    }

    [Fact]
    public async Task NoColorAppliesWhenCatalogErrorsStopTheRunBeforeRouting()
    {
        var (app, _, stderr, _) = BuildAcme(
            failOnCatalogErrors: true,
            initialDiagnostics: [Diagnostic.Error("ACME1001", "the plugin is broken")],
            terminal: new TerminalCapabilities { SupportsColor = true, IsInteractive = true });

        var exit = await app.RunAsync(["--no-color"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.ConfigurationError, exit);
        Assert.DoesNotContain("\u001b", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailOnCatalogErrorsStopsTheRunWithExitSeventyEight()
    {
        var (app, stdout, stderr, _) = BuildAcme(conflicts: ConflictPolicy.Fail, failOnCatalogErrors: true);
        app.Registry.Register(CommandBuilder.Create("plugin.build", "build").ToContribution("plugin"));

        var exit = await app.RunAsync(["--version"], TestContext.Current.CancellationToken);

        // EX_CONFIG, not a usage error: the command line was fine and rewriting it would not help.
        Assert.Equal(78, exit);
        Assert.Contains("RCL2003", stderr.ToString());

        // Nothing was routed, so not even --version was answered out of a catalog the host
        // has already called invalid.
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task FailOnCatalogErrorsChangesNothingWhenTheCatalogIsClean()
    {
        var (app, stdout, stderr, _) = BuildAcme(failOnCatalogErrors: true);
        app.Handlers.Add(new CommandId(BuildId), _ => 0);

        var exit = await app.RunAsync(["build", "-o", "out", "proj"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task FailOnCatalogErrorsStillWritesAWellFormedEnvelope()
    {
        var (app, stdout, _, _) = BuildAcme(conflicts: ConflictPolicy.Fail, failOnCatalogErrors: true);
        app.Registry.Register(CommandBuilder.Create("plugin.build", "build").ToContribution("plugin"));

        var exit = await app.RunAsync(["--json", "build"], TestContext.Current.CancellationToken);

        Assert.Equal(78, exit);

        // Refusing to start is still an answer, and a script that asked for JSON gets JSON.
        var json = JsonNode.Parse(stdout.ToString().Trim())?.AsObject();

        Assert.Equal("Failure", (string?)json?["status"]);
        Assert.Equal(78, (int?)json?["exitCode"]);
        Assert.Equal("RCL2003", (string?)Assert.Single(json?["diagnostics"]?.AsArray()!)?["code"]);
    }

    [Fact]
    public async Task InitialDiagnosticsAreReportedAheadOfTheRun()
    {
        var (app, stdout, stderr, _) = BuildAcme(initialDiagnostics:
        [
            Diagnostic.Warning("ACME1001", "Plugin 'legacy': it declares no plugin contract version.", "legacy"),
        ]);

        var exit = await app.RunAsync(["--version"], TestContext.Current.CancellationToken);

        // What the host learned before the run started is reported by the run, so it obeys the
        // same writer and the same colour decision as everything else.
        Assert.Equal(0, exit);
        Assert.Contains("ACME1001", stderr.ToString());
        Assert.Contains("legacy", stderr.ToString());
        Assert.Contains("acme 1.2.3", stdout.ToString());
    }

    [Fact]
    public async Task InitialDiagnosticsReachTheJsonEnvelope()
    {
        var (app, stdout, _, _) = BuildAcme(initialDiagnostics:
        [
            Diagnostic.Error("ACME1001", "Plugin 'legacy': contract version 99 is not supported.", "legacy"),
        ]);

        var exit = await app.RunAsync(["--json", "--version"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);

        var diagnostic = Assert.Single(
            JsonNode.Parse(stdout.ToString().Trim())?.AsObject()["diagnostics"]?.AsArray()!);

        Assert.Equal("ACME1001", (string?)diagnostic?["code"]);
    }

    [Fact]
    public async Task AnInitialErrorIsFatalWhenCatalogErrorsAre()
    {
        var (app, stdout, stderr, _) = BuildAcme(
            failOnCatalogErrors: true,
            initialDiagnostics: [Diagnostic.Error("ACME1001", "Plugin 'legacy': unreadable.", "legacy")]);

        var exit = await app.RunAsync(["--version"], TestContext.Current.CancellationToken);

        // A host that calls its own setup failure an error and asks for errors to be fatal
        // meant both; treating only the catalog's own errors that way would be arbitrary.
        Assert.Equal(78, exit);
        Assert.Contains("ACME1001", stderr.ToString());
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task NoInitialDiagnosticsIsTheDefaultAndChangesNothing()
    {
        var (app, stdout, stderr, _) = BuildAcme();
        app.Handlers.Add(new CommandId(BuildId), _ => 0);

        var exit = await app.RunAsync(["build", "-o", "out", "proj"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        Assert.Equal("", stdout.ToString());
    }

    // ---- Machine mode ----------------------------------------------------------------------

    [Fact]
    public async Task MachineModeWritesOneJsonEnvelopeAndDivertsHumanTextToStderr()
    {
        var (app, stdout, stderr, _) = BuildAcme();
        app.Handlers.Add(new CommandId(BuildId), context =>
        {
            context.Output.WriteLine("build ok");
            return 0;
        });

        var cases = new (string[] Args, int Exit, string Status)[]
        {
            (["--json", "build", "-o", "out", "proj"], 0, "Success"),
            (["--json", "buld"], 2, "UsageError"),
            (["--json", "cache"], 2, "UsageError"),
        };

        foreach (var (args, expectedExit, expectedStatus) in cases)
        {
            var outStart = stdout.GetStringBuilder().Length;
            var exit = await app.RunAsync(args, TestContext.Current.CancellationToken);
            var outText = stdout.GetStringBuilder().ToString(outStart, stdout.GetStringBuilder().Length - outStart);

            Assert.Equal(expectedExit, exit);

            var jsonText = outText.Trim();
            Assert.DoesNotContain('\n', jsonText);

            var json = JsonNode.Parse(jsonText)?.AsObject();
            Assert.Equal(expectedStatus, (string?)json?["status"]);
            Assert.Equal(expectedExit, (int?)json?["exitCode"]);
        }

        // Human text went to standard error; no diagnostic text is printed in machine mode.
        Assert.Contains("build ok", stderr.ToString());
        Assert.DoesNotContain("RCL", stderr.ToString());
    }

    // ---- The standard flags, as spelled -----------------------------------------------------

    [Fact]
    public async Task JsonWithAnAttachedValueIsNotTheJsonFlagButAUsageError()
    {
        var (app, stdout, _, _) = BuildAcme();
        app.Handlers.Add(new CommandId(BuildId), _ => 0);

        var exit = await app.RunAsync(
            ["--json=true", "build", "-o", "out", "proj"], TestContext.Current.CancellationToken);

        // `--json=true` is not the literal token the prescan looks for, so machine mode never
        // turned on; the parser then reads it as --json with an attached value, and --json is a
        // flag that takes none — RCL1012. The run fails loudly rather than silently producing
        // prose a script was not expecting.
        Assert.Equal(2, exit);
        Assert.Equal("", stdout.ToString());
    }

    [Fact]
    public async Task NoColorWithAnAttachedValueIsStillAUsageError()
    {
        var (app, _, stderr, _) = BuildAcme();
        app.Handlers.Add(new CommandId(BuildId), _ => 0);

        var exit = await app.RunAsync(
            ["build", "-o", "out", "proj", "--no-color=true"], TestContext.Current.CancellationToken);

        // Same rule as --json=true: the prescan wants the exact token, and the parser answers
        // the rest. `--no-color=true` on the command itself is RCL1012 for the same reason.
        Assert.Equal(2, exit);
        Assert.Contains("RCL1012", stderr.ToString());
    }

    [Fact]
    public async Task HelpInAnOptionsValuePositionStillAsksForHelp()
    {
        var (app, stdout, stderr, _) = BuildAcme();

        var exit = await app.RunAsync(["build", "-o", "--help"], TestContext.Current.CancellationToken);

        // The parser's own rule is that an option's value swallows whatever follows, however it
        // is spelled — `build -o --help` would bind output="--help". The prescan overrules it for
        // the four standard tokens: a person who typed `--help` there almost certainly wanted
        // help, and a directory literally named "--help" is not a thing to protect. The exit is
        // 0 and nothing ran.
        Assert.Equal(0, exit);
        Assert.Contains("acme build", stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task StandardOptionsLoseTheirFrameworkMeaningWhenInjectionIsDisabled()
    {
        foreach (var option in new[] { "--help", "--version", "--json", "--no-color" })
        {
            var (app, stdout, stderr, _) = BuildAcme(injectStandardOptions: false);
            app.Handlers.Add(new CommandId(BuildId), _ => 0);

            var exit = await app.RunAsync(
                [option, "build", "-o", "out", "proj"], TestContext.Current.CancellationToken);

            Assert.Equal(ExitCodes.UsageError, exit);
            Assert.Equal("", stdout.ToString());
            Assert.Contains(DiagnosticCodes.UnknownOption, stderr.ToString());
        }
    }

    [Fact]
    public async Task AHostDeclaredStandardNameKeepsItsOwnMeaning()
    {
        foreach (var name in new[] { "help", "version", "json", "no-color" })
        {
            var option = new OptionDescriptor
            {
                Name = name,
                Arity = Arity.ExactlyOne,
                ValueType = ValueTypeRef.String,
            };
            var (app, stdout, stderr, _) = BuildAcme(globalOptions: [option]);
            string? seen = null;
            app.Handlers.Add(new CommandId(BuildId), context =>
            {
                seen = context.Values.GetValue<string>(name);
                return 0;
            });

            var exit = await app.RunAsync(
                [$"--{name}", "host-value", "build", "-o", "out", "proj"],
                TestContext.Current.CancellationToken);

            Assert.Equal(ExitCodes.Success, exit);
            Assert.Equal("host-value", seen);
            Assert.Equal("", stdout.ToString());
            Assert.Equal("", stderr.ToString());
        }
    }

    [Fact]
    public async Task HostDeclaredHelpDoesNotKeepTheInjectedShortAlias()
    {
        var option = new OptionDescriptor
        {
            Name = "help",
            Arity = Arity.ExactlyOne,
            ValueType = ValueTypeRef.String,
        };
        var (app, stdout, stderr, _) = BuildAcme(globalOptions: [option]);
        app.Handlers.Add(new CommandId(BuildId), _ => 0);

        var exit = await app.RunAsync(
            ["-h", "host-value", "build", "-o", "out", "proj"],
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Equal("", stdout.ToString());
        Assert.Contains(DiagnosticCodes.UnknownCommand, stderr.ToString());
    }

    [Fact]
    public async Task AHostAliasOwnsAStandardLongSpelling()
    {
        var option = new OptionDescriptor
        {
            Name = "format",
            Aliases = ["json"],
            Arity = Arity.ExactlyOne,
            ValueType = ValueTypeRef.String,
        };
        var (app, stdout, stderr, _) = BuildAcme(globalOptions: [option]);
        string? seen = null;
        app.Handlers.Add(new CommandId(BuildId), context =>
        {
            seen = context.Values.GetValue<string>("format");
            return 0;
        });

        var exit = await app.RunAsync(
            ["--json", "host-value", "build", "-o", "out", "proj"],
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("host-value", seen);
        Assert.Equal("", stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task AHostShortNameOwnsTheInjectedHelpSpelling()
    {
        var option = new OptionDescriptor
        {
            Name = "header",
            Short = 'h',
            Arity = Arity.ExactlyOne,
            ValueType = ValueTypeRef.String,
        };
        var (app, stdout, stderr, _) = BuildAcme(globalOptions: [option]);
        string? seen = null;
        app.Handlers.Add(new CommandId(BuildId), context =>
        {
            seen = context.Values.GetValue<string>("header");
            return 0;
        });

        var exit = await app.RunAsync(
            ["-h", "host-value", "build", "-o", "out", "proj"],
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("host-value", seen);
        Assert.Equal("", stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task HelpDoesNotAdvertiseAShortFormOwnedByAnotherOption()
    {
        var option = new OptionDescriptor
        {
            Name = "header",
            Short = 'h',
            Arity = Arity.ExactlyOne,
            ValueType = ValueTypeRef.String,
        };
        var (app, stdout, _, _) = BuildAcme(globalOptions: [option]);

        var exit = await app.RunAsync(["--help"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("-h, --header", stdout.ToString());
        Assert.DoesNotContain("-h, --help", stdout.ToString());
    }

    [Fact]
    public async Task AHostGeneratedNegationOwnsNoColor()
    {
        var option = new OptionDescriptor { Name = "color", SupportsNegation = true };
        var (app, stdout, stderr, _) = BuildAcme(globalOptions: [option]);
        bool? seen = null;
        app.Handlers.Add(new CommandId(BuildId), context =>
        {
            seen = context.Values.GetValue<bool>("color");
            return 0;
        });

        var exit = await app.RunAsync(
            ["--no-color", "build", "-o", "out", "proj"],
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.False(seen);
        Assert.Equal("", stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    [Theory]
    [InlineData("json")]
    [InlineData("no-color")]
    public async Task ACommandLocalOptionOwnsAStandardSpelling(string name)
    {
        var local = new OptionDescriptor
        {
            Name = name,
            Arity = Arity.ExactlyOne,
            ValueType = ValueTypeRef.String,
        };
        var (app, stdout, stderr, _) = BuildAcme(buildOptions: [local]);
        string? seen = null;
        app.Handlers.Add(new CommandId(BuildId), context =>
        {
            seen = context.Values.GetValue<string>(name);
            return 0;
        });

        var exit = await app.RunAsync(
            ["build", $"--{name}", "host-value", "-o", "out", "proj"],
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("host-value", seen);
        Assert.Equal("", stdout.ToString());
        Assert.Contains(DiagnosticCodes.ShadowedGlobalOption, stderr.ToString());
    }

    [Fact]
    public async Task AnOptionOnlyInvocationIsNotBareHelpWhenInjectionIsDisabled()
    {
        var (app, stdout, stderr, _) = BuildAcme(injectStandardOptions: false);

        var exit = await app.RunAsync(["--help"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Equal("", stdout.ToString());
        Assert.Contains(DiagnosticCodes.UnknownOption, stderr.ToString());
        Assert.DoesNotContain("Try 'acme --help'", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task JsonAfterAnOptionConsumedTheSeparatorStillSelectsMachineOutput()
    {
        var (app, stdout, stderr, _) = BuildAcme();
        string? outputValue = null;
        app.Handlers.Add(new CommandId(BuildId), context =>
        {
            outputValue = context.Values.GetValue<string>("output");
            context.Output.AddData("output", outputValue);
            return 0;
        });

        var exit = await app.RunAsync(
            ["build", "proj", "--output", "--", "--json"], TestContext.Current.CancellationToken);

        // The prescan stops at the literal `--`, but the parser consumes it as --output's value
        // and then sees --json as a real option. Machine mode must follow the parse.
        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("--", outputValue);
        Assert.Equal("", stderr.ToString());
        var json = JsonNode.Parse(stdout.ToString());
        Assert.Equal("Success", (string?)json?["status"]);
        Assert.Equal("--", (string?)json?["data"]?["output"]);
    }

    [Fact]
    public async Task LateJsonAdoptsInitialDiagnosticsIntoTheEnvelope()
    {
        var registry = new CommandRegistry();
        var descriptor = CommandBuilder.Create("acme.work", "work")
            .Option("output", option => option.Takes(ValueTypeRef.String))
            .Build();
        registry.Register(new CommandContribution { Descriptor = descriptor, SourceId = "acme" });
        var stdout = new System.IO.StringWriter();
        var stderr = new System.IO.StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
            InitialDiagnostics = [Diagnostic.Warning(DiagnosticCodes.InvalidValue, "host warning")],
        });
        app.Handlers.Add(descriptor.Id, context =>
        {
            context.Output.AddData("output", context.Values.GetValue<string>("output"));
            return 0;
        });

        var exit = await app.RunAsync(
            ["work", "--output", "--", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(string.Empty, stderr.ToString());
        var json = JsonNode.Parse(stdout.ToString());
        Assert.NotNull(json);
        Assert.Equal("Success", (string?)json["status"]);
        Assert.Equal("--", (string?)json["data"]?["output"]);
        Assert.Contains(
            json["diagnostics"]!.AsArray(),
            diagnostic => (string?)diagnostic?["code"] == DiagnosticCodes.InvalidValue);
    }

    [Fact]
    public async Task LateJsonHelpRemainsMachineReadable()
    {
        var registry = new CommandRegistry();
        var descriptor = CommandBuilder.Create("acme.work", "work")
            .Option("output", option => option.Takes(ValueTypeRef.String))
            .Build();
        registry.Register(new CommandContribution { Descriptor = descriptor, SourceId = "acme" });
        var stdout = new System.IO.StringWriter();
        var stderr = new System.IO.StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
        });

        var exit = await app.RunAsync(
            ["work", "--help", "--output", "--", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(string.Empty, stderr.ToString());
        var json = JsonNode.Parse(stdout.ToString());
        Assert.NotNull(json);
        Assert.Equal("Success", (string?)json["status"]);
        Assert.NotNull(json["data"]?["command"]);
    }

    [Fact]
    public async Task CancellationAfterLateJsonWritesAnEnvelopeInsteadOfText()
    {
        var registry = new CommandRegistry();
        var descriptor = CommandBuilder.Create("acme.work", "work")
            .Option("output", option => option.Takes(ValueTypeRef.String))
            .Build();
        registry.Register(new CommandContribution { Descriptor = descriptor, SourceId = "acme" });
        var stdout = new System.IO.StringWriter();
        var stderr = new System.IO.StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
            InitialDiagnostics = [Diagnostic.Warning(DiagnosticCodes.InvalidValue, "host warning")],
            Invokers = [new CancelingInvoker()],
        });

        var exit = await app.RunAsync(
            ["work", "--output", "--", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Cancelled, exit);
        Assert.Equal(string.Empty, stderr.ToString());
        var json = JsonNode.Parse(stdout.ToString());
        Assert.NotNull(json);
        Assert.Equal(130, (int?)json["exitCode"]);
        Assert.Equal("work", (string?)json["command"]);
        Assert.Equal("acme.work", (string?)json["commandId"]);
        var diagnostics = json["diagnostics"]!.AsArray();
        Assert.Contains(diagnostics, diagnostic => (string?)diagnostic?["code"] == DiagnosticCodes.Cancelled);
        Assert.Contains(diagnostics, diagnostic => (string?)diagnostic?["code"] == DiagnosticCodes.InvalidValue);
    }

    [Fact]
    public async Task AThrowingEnvironmentReaderDoesNotEscapeRunAsync()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.ok", "ok").ToContribution("acme"));
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = new System.IO.StringWriter(),
            StandardError = new System.IO.StringWriter(),
            HandleConsoleCancellation = false,
            EnvironmentVariableReader = _ => throw new System.IO.IOException("env unavailable"),
        });
        app.Handlers.Add(new CommandId("acme.ok"), _ => 0);

        var exit = await app.RunAsync(["ok"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
    }

    [Fact]
    public async Task AWriterThatThrowsOnStandardOutputBecomesAFailedRun()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.write", "write").ToContribution("acme"));
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = new ThrowingTextWriter(),
            StandardError = new System.IO.StringWriter(),
            HandleConsoleCancellation = false,
        });
        app.Handlers.Add(new CommandId("acme.write"), context =>
        {
            context.Output.WriteLine("hello");
            return 0;
        });

        var exit = await app.RunAsync(["write"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Failure, exit);
    }

    // ---- Fixtures --------------------------------------------------------------------------

    private static (CommandLineApplication App, System.IO.StringWriter Stdout, System.IO.StringWriter Stderr, Dictionary<string, string?> Env)
        BuildAcme(
            bool rethrow = false,
            bool honorPosixlyCorrect = true,
            Dictionary<string, string?>? envSeed = null,
            ConflictPolicy conflicts = ConflictPolicy.PriorityThenQualify,
            bool failOnCatalogErrors = false,
            IReadOnlyList<Diagnostic>? initialDiagnostics = null,
            bool injectStandardOptions = true,
            IReadOnlyList<OptionDescriptor>? globalOptions = null,
            IReadOnlyList<OptionDescriptor>? buildOptions = null,
            TerminalCapabilities? terminal = null)
    {
        var registry = new CommandRegistry(new CommandRegistryOptions { ConflictPolicy = conflicts });

        // Registration must outlive this method: returned for the application's lifetime rather
        // than disposed on exit, which would strip the catalog before any invocation runs.
        registry.Register(
        [
            CommandBuilder.Create("acme.build", "build")
                .Option("output", option => option.Short('o').Takes(ValueTypeRef.Path).Required())
                .Option("jobs", option => option.Short('j').Takes(ValueTypeRef.Int32)
                    .FromEnvironment("ACME_JOBS").Default("1"))
                .Options(buildOptions is null ? [] : [.. buildOptions])
                .Argument("project", argument => argument.OfType(ValueTypeRef.String).Required())
                .ToContribution("acme"),
            CommandBuilder.Create("acme.clean", "clean").ToContribution("acme"),
            CommandBuilder.Create("acme.cache", "cache").ToContribution("acme"),
            CommandBuilder.Create("acme.cache.clear", "clear").ToContribution("acme", "cache"),
        ]);

        var stdout = new System.IO.StringWriter();
        var stderr = new System.IO.StringWriter();
        var env = envSeed is null
            ? new Dictionary<string, string?>(StringComparer.Ordinal)
            : new Dictionary<string, string?>(envSeed, StringComparer.Ordinal);

        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.2.3",
            Terminal = terminal ?? new TerminalCapabilities { Width = 80 },
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
            EnvironmentVariableReader = name => env.TryGetValue(name, out var value) ? value : null,
            RethrowHandlerExceptions = rethrow,
            HonorPosixlyCorrect = honorPosixlyCorrect,
            FailOnCatalogErrors = failOnCatalogErrors,
            InitialDiagnostics = initialDiagnostics is null ? [] : [.. initialDiagnostics],
            InjectStandardOptions = injectStandardOptions,
            Parser = new ParserOptions
            {
                GlobalOptions = globalOptions is null ? [] : [.. globalOptions],
            },
        });

        return (app, stdout, stderr, env);
    }

    private sealed class CancelingInvoker : ICommandInvoker
    {
        public bool CanInvoke(CommandId commandId, string invocationTarget) => true;

        public ValueTask<CommandResult> InvokeAsync(
            CommandContext context, CancellationToken cancellationToken)
            => ValueTask.FromException<CommandResult>(new OperationCanceledException(cancellationToken));
    }

    private sealed class ThrowingTextWriter : System.IO.TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override void Write(char value) => throw new System.IO.IOException("broken pipe");

        public override void Write(string? value) => throw new System.IO.IOException("broken pipe");

        public override void WriteLine(string? value) => throw new System.IO.IOException("broken pipe");

        public override void Flush() => throw new System.IO.IOException("broken pipe");
    }
}
