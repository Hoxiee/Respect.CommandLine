using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers the <c>completion</c> command as a user and as a shell script meet it.
/// </summary>
/// <remarks>
/// These go through <see cref="CommandLineApplication.RunAsync"/> rather than calling handlers, so
/// they also stand as the proof that the framework's own public extension points were enough to add
/// a feature of this size. If <c>AddCompletion</c> needed anything a plugin cannot have, it would
/// fail here.
/// </remarks>
public sealed class CompletionCommandsTests
{
    [Fact]
    public async Task EachShellGetsAScriptOnStandardOutput()
    {
        foreach (var shell in CompletionScripts.ShellNames)
        {
            var (app, stdout, stderr) = Build();

            var exit = await app.RunAsync(["completion", shell], Token);
            var script = stdout.ToString();

            Assert.Equal(0, exit);
            Assert.Contains("app", script, StringComparison.Ordinal);
            Assert.DoesNotContain("%COMMAND%", script, StringComparison.Ordinal);
            Assert.DoesNotContain("%FUNCTION%", script, StringComparison.Ordinal);

            // A preview shell would warn on stderr so that the script on stdout stays usable
            // verbatim. Every shipped shell is stable and says nothing at all.
            if (CompletionScripts.IsPreview(shell))
            {
                Assert.Contains(DiagnosticCodes.Preview, stderr.ToString(), StringComparison.Ordinal);
            }
            else
            {
                Assert.Equal("", stderr.ToString());
            }
        }
    }

    [Theory]
    [InlineData("bash")]
    [InlineData("zsh")]
    [InlineData("fish")]
    [InlineData("powershell")]
    public async Task AFrontendIsWiredIntoEveryShell(string shell)
    {
        var (app, stdout, stderr) = Build();
        Assert.Equal(0, await app.RunAsync(["completion", shell, "--frontend", "app-complete"], Token));
        Assert.Contains("app-complete --app app --", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("app completion complete --", stdout.ToString(), StringComparison.Ordinal);
        if (CompletionScripts.IsPreview(shell))
        {
            Assert.Contains(DiagnosticCodes.Preview, stderr.ToString(), StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(stderr.ToString());
        }
    }

    [Theory]
    [InlineData("bash")]
    [InlineData("zsh")]
    [InlineData("fish")]
    [InlineData("powershell")]
    public async Task ACachePathIsPassedToTheFrontend(string shell)
    {
        var cache = Path.Combine(Path.GetTempPath(), "respect cache.json");
        var (app, stdout, stderr) = Build();

        Assert.Equal(0, await app.RunAsync(
            ["completion", shell, "--frontend", "app-complete", "--cache", cache], Token));

        // Fish single quotes only unescape a backslash and an escaped quote, so the path doubles it.
        var quoted = shell == "fish"
            ? cache.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("'", "\\'", StringComparison.Ordinal)
            : cache;
        Assert.Contains($"--snapshot '{quoted}'", stdout.ToString(), StringComparison.Ordinal);
        if (CompletionScripts.IsPreview(shell))
        {
            Assert.Contains(DiagnosticCodes.Preview, stderr.ToString(), StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(stderr.ToString());
        }
    }

    [Fact]
    public async Task ACachePathNeedsAFrontend()
    {
        var (app, stdout, stderr) = Build();

        Assert.Equal(ExitCodes.UsageError, await app.RunAsync(
            ["completion", "bash", "--cache", Path.Combine(Path.GetTempPath(), "cache.json")], Token));

        Assert.Empty(stdout.ToString());
        Assert.Contains(DiagnosticCodes.InvalidValue, stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACachePathMustBeAbsolute()
    {
        var (app, stdout, stderr) = Build();

        Assert.Equal(ExitCodes.UsageError, await app.RunAsync(
            ["completion", "bash", "--frontend", "app-complete", "--cache", "relative/cache.json"], Token));

        Assert.Empty(stdout.ToString());
        Assert.Contains(DiagnosticCodes.InvalidValue, stderr.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("app")]
    [InlineData("app; other")]
    [InlineData("printf")]
    [InlineData("command")]
    public async Task AFrontendMustBeADistinctExecutableName(string frontend)
    {
        var (app, stdout, stderr) = Build();
        Assert.Equal(ExitCodes.UsageError, await app.RunAsync(["completion", "bash", "--frontend", frontend], Token));
        Assert.Empty(stdout.ToString());
        Assert.Contains(DiagnosticCodes.InvalidValue, stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EveryShellShipsStableAndCarriesNoPreviewWarning()
    {
        Assert.Empty(CompletionScripts.PreviewShells);

        foreach (var shell in CompletionScripts.ShellNames)
        {
            var (app, stdout, stderr) = Build();

            var exit = await app.RunAsync(["completion", shell, "--help"], Token);

            Assert.Equal(0, exit);
            Assert.DoesNotContain("preview", stdout.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(string.Empty, stderr.ToString());
            Assert.Null(await Metadata(shell));
        }

        // The code remains reserved for a future preview even while no shell uses it.
        Assert.Equal("RCL3005", DiagnosticCodes.Preview);

        static async Task<string?> Metadata(string shell)
        {
            var (app, stdout, _) = Build();

            _ = await app.RunAsync(["completion", shell, "--help", "--json"], Token);

            return JsonNode.Parse(stdout.ToString())?["data"]?["command"]?["metadata"]?["stability"]
                ?.GetValue<string>();
        }
    }

    [Fact]
    public async Task NoScriptNamesACommandOfItsOwn()
    {
        // The whole point of the design: a plugin's command completes without the script being
        // regenerated, which is only true if the script does not know what the commands are.
        foreach (var shell in CompletionScripts.ShellNames)
        {
            var (app, stdout, _) = Build();

            await app.RunAsync(["completion", shell], Token);

            var script = stdout.ToString();

            Assert.DoesNotContain("account", script, StringComparison.Ordinal);
            Assert.DoesNotContain("--format", script, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task CompletingALineWritesTheWireFormat()
    {
        var (app, stdout, stderr) = Build();

        var exit = await app.RunAsync(["completion", "complete", "--", "app acc"], Token);

        Assert.Equal(0, exit);
        Assert.Equal("", stderr.ToString());
        Assert.Equal("account\tManage accounts.\n:8\n", stdout.ToString());
    }

    [Fact]
    public async Task CompletionUsesTheEffectiveParserWithInjectedStandardOptions()
    {
        var (app, stdout, _) = Build();

        await app.RunAsync(["completion", "complete", "--", "app --j"], Token);

        var offered = CompletionProtocol.Read(stdout.ToString()).Items.Select(item => item.Value);
        Assert.Contains("--json", offered);
    }

    [Fact]
    public async Task CompletingRespectsThePosition()
    {
        var (app, stdout, _) = Build();

        // The cursor is inside `account', so the word being completed is `acc' and the rest of the
        // line is not yet typed as far as completion is concerned.
        await app.RunAsync(["completion", "complete", "--position", "7", "app account add"], Token);

        Assert.Equal("account\tManage accounts.\n:8\n", stdout.ToString());
    }

    [Fact]
    public async Task ALineThatNamesNothingReportsTheErrorInTheTrailerAndStillExitsZero()
    {
        // Whether a completion succeeded is carried by the trailer. A non-zero exit would make a
        // shell think the program is broken rather than the line unfinished.
        var (app, stdout, _) = Build();

        var exit = await app.RunAsync(["completion", "complete", "--", "app frobnicate "], Token);

        Assert.Equal(0, exit);
        Assert.Equal(":32\n", stdout.ToString());
    }

    [Fact]
    public async Task TheSameAnswerIsAvailableAsJson()
    {
        // One handler, two audiences: the prose lane is what the scripts read, and --json is what a
        // GUI palette or a test wants. Neither needs the other to be special-cased.
        var (app, stdout, _) = Build();

        await app.RunAsync(["completion", "complete", "--json", "--", "app "], Token);

        var envelope = JsonNode.Parse(stdout.ToString())!;
        var data = envelope["data"]!;
        var items = data["items"]!.AsArray();

        Assert.Equal(8, data["directives"]!.GetValue<int>());
        Assert.Equal("account", items[0]!["value"]!.GetValue<string>());
        Assert.Equal("command", items[0]!["kind"]!.GetValue<string>());
    }

    [Fact]
    public async Task EveryDocumentedKeyIsThereEvenWhenItHasNothingToSay()
    {
        // `app ` is the commonest completion there is, and it routes to nothing and globs nothing.
        // A key that vanishes in that case makes the consumer branch on presence instead of on
        // value, which is the one thing the envelope contract promises it will not have to do.
        var (app, stdout, _) = Build();

        await app.RunAsync(["completion", "complete", "--json", "--", "app "], Token);

        var data = JsonNode.Parse(stdout.ToString())!["data"]!.AsObject();

        Assert.True(data.ContainsKey("filePattern"));
        Assert.Null(data["filePattern"]);
        Assert.Equal(string.Empty, data["insertionPrefix"]!.GetValue<string>());
        Assert.Empty(data["command"]!.AsArray());
    }

    [Fact]
    public async Task ThePathIsFilledInOnceTheLineReachesACommand()
    {
        var (app, stdout, _) = Build();

        await app.RunAsync(["completion", "complete", "--json", "--", "app account "], Token);

        var path = JsonNode.Parse(stdout.ToString())!["data"]!["command"]!.AsArray();

        Assert.Equal(["account"], path.Select(segment => segment!.GetValue<string>()));
    }

    [Fact]
    public async Task ACommandRegisteredAfterTheScriptWasGeneratedStillCompletes()
    {
        // This is the requirement the whole design exists for: the catalog is read afresh on every
        // keypress, so a plugin that loaded a second ago is included without anything being
        // regenerated or restarted.
        var (app, stdout, _) = Build();

        await app.RunAsync(["completion", "complete", "--", "app plug"], Token);

        var before = stdout.ToString();

        Assert.Equal(":8\n", before);

        // The same application, not a restarted one: no script regenerated, no process replaced.
        app.Registry.Register(CommandBuilder.Create("plugin.plugged", "plugged")
            .Summary("Arrived at run time.")
            .ToContribution("plugin"));

        await app.RunAsync(["completion", "complete", "--", "app plug"], Token);

        Assert.Equal("plugged\tArrived at run time.\n:8\n", stdout.ToString()[before.Length..]);
    }

    [Fact]
    public async Task CompletionCompletesItself()
    {
        var (app, stdout, _) = Build();

        await app.RunAsync(["completion", "complete", "--", "app completion "], Token);

        var offered = CompletionProtocol.Read(stdout.ToString()).Items.Select(item => item.Value);

        Assert.Equal(["bash", "zsh", "fish", "powershell"], offered);
    }

    [Fact]
    public async Task TheCommandTheShellCallsIsNotInTheMenu()
    {
        // `complete' is addressed to a shell. A user reading `completion --help' is deciding which
        // shell to install for, and a command they will never type is noise in that list.
        var (app, stdout, _) = Build();

        await app.RunAsync(["completion", "--help"], Token);

        var help = stdout.ToString();

        Assert.Contains("bash", help, StringComparison.Ordinal);

        // Matched line by line: the word appears in the group's own prose, which is where it
        // belongs. What must not appear is a row offering it as something to run.
        Assert.DoesNotContain(
            help.Split('\n'),
            line => line.StartsWith("  complete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CompletionOnItsOwnIsAUsageError()
    {
        var (app, stdout, stderr) = Build();

        var exit = await app.RunAsync(["completion"], Token);

        Assert.Equal(2, exit);
        Assert.Equal("", stdout.ToString());
        Assert.Contains("RCL1013", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCapChosenAtRegistrationLimitsWhatTheShellSees()
    {
        var registry = new CommandRegistry();

        registry.Register(CommandBuilder.Create("host.build", "build")
            .Option("branch", option => option.Takes(ValueTypeRef.String).CompletesWith("branches"))
            .ToContribution("host"));

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, Options(stdout, stderr));

        app.AddCompletion([new BranchesProvider()], maxItems: 2);

        await app.RunAsync(["completion", "complete", "--", "app build --branch "], Token);

        var offered = CompletionProtocol.Read(stdout.ToString()).Items;
        Assert.Equal(2, offered.Length);
    }

    [Fact]
    public async Task InstallWarnsWhenTheFrontendIsNotOnPath()
    {
        var root = Directory.CreateTempSubdirectory("respect-install-").FullName;
        var previous = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", root);

        try
        {
            var (app, stdout, stderr) = Build();
            var frontend = "respect-missing-frontend-" + Guid.NewGuid().ToString("N");

            Assert.Equal(0, await app.RunAsync(
                ["completion", "bash", "--frontend", frontend, "--install"], Token));

            Assert.Contains("Wrote", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains(frontend, stderr.ToString(), StringComparison.Ordinal);
            Assert.Contains(DiagnosticCodes.InvalidValue, stderr.ToString(), StringComparison.Ordinal);

            var path = CompletionScripts.InstallPath("bash", "app");
            Assert.True(File.Exists(path));
            Assert.Contains(frontend, await File.ReadAllTextAsync(path, Token), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", previous);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AnOversizedLineReturnsTheFallbackTrailer()
    {
        var (app, stdout, stderr) = Build();
        var line = "app " + new string('x', 70_000);

        var exit = await app.RunAsync(["completion", "complete", "--", line], Token);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(":32\n", stdout.ToString());
        Assert.Equal(string.Empty, stderr.ToString());
    }

    [Fact]
    public async Task InstallReplacesTheScriptAtomicallyWithoutLeavingTemporaryFiles()
    {
        var root = Directory.CreateTempSubdirectory("respect-install-").FullName;
        var previous = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", root);

        try
        {
            var (first, _, _) = Build();
            Assert.Equal(0, await first.RunAsync(["completion", "bash", "--install"], Token));
            var path = CompletionScripts.InstallPath("bash", "app");
            var firstText = await File.ReadAllTextAsync(path, Token);

            var (second, _, _) = Build();
            Assert.Equal(0, await second.RunAsync(["completion", "bash", "--install"], Token));

            Assert.Equal(firstText, await File.ReadAllTextAsync(path, Token));
            var directory = Path.GetDirectoryName(path)!;
            Assert.Equal([path], Directory.GetFiles(directory));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", previous);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InstallRefusesASymlinkedIntermediateDirectory()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Symbolic links need privileges on Windows.");

        var root = Directory.CreateTempSubdirectory("respect-install-").FullName;
        var outside = Directory.CreateTempSubdirectory("respect-install-outside-").FullName;
        var previous = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", root);

        try
        {
            string link = Path.Combine(root, "bash-completion");
            Directory.CreateSymbolicLink(link, outside);

            var (app, stdout, stderr) = Build();
            var exit = await app.RunAsync(["completion", "bash", "--install"], Token);

            Assert.Equal(ExitCodes.Failure, exit);
            Assert.Contains(DiagnosticCodes.HandlerFailed, stderr.ToString(), StringComparison.Ordinal);
            Assert.Empty(stdout.ToString());
            Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
            Assert.Single(Directory.EnumerateFileSystemEntries(root));
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", previous);
            Directory.Delete(root, recursive: true);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task InstallWritesAReadableScriptOnUnix()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("respect-install-").FullName;
        var previous = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", root);

        try
        {
            var (app, _, _) = Build();
            Assert.Equal(0, await app.RunAsync(["completion", "bash", "--install"], Token));

            var path = CompletionScripts.InstallPath("bash", "app");
            const UnixFileMode expected =
                UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            const UnixFileMode mask =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

            Assert.Equal(expected, File.GetUnixFileMode(path) & mask);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", previous);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ANameNoShellCouldQuoteIsRefusedAtStartup()
    {
        // Raised when completion is added rather than when a script is asked for, so the problem is
        // visible at startup instead of during somebody's keypress.
        var app = new CommandLineApplication(new CommandRegistry(), new ApplicationOptions
        {
            Name = "app; rm -rf /",
        });

        Assert.Throws<InvalidOperationException>(() => app.AddCompletion());
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static (CommandLineApplication App, StringWriter Out, StringWriter Error) Build()
    {
        var registry = new CommandRegistry();

        registry.Register(
        [
            CommandBuilder.Create("host.account", "account")
                .Summary("Manage accounts.")
                .Subcommand("host.account.add", "add", add => add.Summary("Add an account."))
                .ToContribution("host"),
        ]);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, Options(stdout, stderr));

        app.AddCompletion();

        return (app, stdout, stderr);
    }

    private static ApplicationOptions Options(TextWriter stdout, TextWriter stderr)
        => new()
        {
            Name = "app",
            Version = "1.0.0",
            Terminal = new TerminalCapabilities { Width = 80 },
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
        };

    private sealed class BranchesProvider : ICompletionProvider
    {
        private static readonly ImmutableArray<CompletionItem> Items =
        [
            CompletionItem.For("main"),
            CompletionItem.For("release"),
            CompletionItem.For("nightly"),
        ];

        public string Name => "branches";

        public ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
            CompletionContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(Items);
    }
}
