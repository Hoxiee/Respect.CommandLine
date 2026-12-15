using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Runs the generated PowerShell script in a real PowerShell session.
/// </summary>
/// <remarks>
/// The program the script calls is a session function returning canned protocol lines, so these
/// tests exercise the generated script without needing a built sample on <c>PATH</c>. They cover
/// quoting, directive handling, path completion, the frontend gate, and the native completer's
/// integration with <see cref="System.Management.Automation.CommandCompletion"/>.
/// </remarks>
public sealed class PowerShellScriptTests
{
    private static readonly string? PwshPath = FindPwsh();

    [Fact]
    public async Task AnOrdinaryCandidateCarriesItsDescription()
    {
        var matches = await CompleteAsync(
            "build\tCompile the project.\nrepo\tManage repositories.\n:8\n",
            "stub bu",
            inspect: _ => { });

        Assert.Equal(["build", "repo"], matches.Select(match => match.Text));
        Assert.Equal(["build", "repo"], matches.Select(match => match.List));
        Assert.Equal("Compile the project.", matches[0].Tip);
        Assert.Equal("ParameterValue", matches[0].Type);
    }

    [Fact]
    public async Task ShellMetacharactersAreQuotedAndNeverExecuted()
    {
        var matches = await CompleteAsync(
            "x$(touch pwned)\n:8\n",
            "stub x",
            inspect: directory => Assert.False(File.Exists(Path.Combine(directory, "pwned"))));

        var match = Assert.Single(matches);
        Assert.Equal("'x$(touch pwned)'", match.Text);
        Assert.Equal("x$(touch pwned)", match.List);
    }

    [Fact]
    public async Task SplattingAndStopParsingCandidatesAreQuoted()
    {
        var matches = await CompleteAsync("@args\n--%\n:8\n", "stub x");

        Assert.Contains(matches, match => match.Text == "'@args'");
        Assert.Contains(matches, match => match.Text == "'--%'");
    }

    [Fact]
    public async Task SingleQuotesAreDoubledInsideAQuotedCandidate()
    {
        var matches = await CompleteAsync("O'Brien\n:8\n", "stub O");

        var match = Assert.Single(matches);
        Assert.Equal("'O''Brien'", match.Text);
        Assert.Equal("O'Brien", match.List);
    }

    [Fact]
    public async Task SmartQuotesAreRefused()
    {
        var matches = await CompleteAsync("bad\u2018candidate\n:8\n", "stub b");

        Assert.Empty(matches);
    }

    [Fact]
    public async Task TheQuotingHelperRejectsSmartQuotesAndDoublesSingleQuotes()
    {
        Assert.SkipUnless(PwshPath is not null, "PowerShell (pwsh) is not installed.");

        var directory = Directory.CreateTempSubdirectory("rcl-pwsh-helper-").FullName;
        var token = TestContext.Current.CancellationToken;

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(directory, "completion.ps1"),
                CompletionScripts.Render("powershell", "stub"),
                token);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "helper.ps1"),
                """
                $ErrorActionPreference = 'Stop'
                . (Join-Path $PSScriptRoot 'completion.ps1')
                $smart = __RespectCompletionQuote (([string][char]0x2018) + 'x')
                $result = [ordered]@{
                    smart = ($null -eq $smart)
                    plain = (__RespectCompletionQuote 'safe-name')
                    single = (__RespectCompletionQuote "O'Brien")
                    spaced = (__RespectCompletionQuote 'My Dir')
                    backslash = (__RespectCompletionQuote 'src\file')
                    splat = (__RespectCompletionQuote '@args')
                    stop = (__RespectCompletionQuote '--%')
                }
                [System.IO.File]::WriteAllText(
                    (Join-Path $PSScriptRoot 'helper.json'),
                    ($result | ConvertTo-Json -Compress))
                """,
                token);

            var start = new ProcessStartInfo(PwshPath!)
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-NoLogo");
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-File");
            start.ArgumentList.Add("helper.ps1");

            using var process = Process.Start(start)!;
            var stderr = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            Assert.True(process.ExitCode == 0, $"pwsh exited {process.ExitCode}.\n{await stderr}");

            var result = JsonNode.Parse(
                await File.ReadAllTextAsync(Path.Combine(directory, "helper.json"), token))!;
            Assert.True(result["smart"]!.GetValue<bool>());
            Assert.Equal("safe-name", result["plain"]!.GetValue<string>());
            Assert.Equal("'O''Brien'", result["single"]!.GetValue<string>());
            Assert.Equal("'My Dir'", result["spaced"]!.GetValue<string>());
            Assert.Equal(@"src\file", result["backslash"]!.GetValue<string>());
            Assert.Equal("'@args'", result["splat"]!.GetValue<string>());
            Assert.Equal("'--%'", result["stop"]!.GetValue<string>());
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task AValueAfterAnEqualsSignKeepsTheWholeToken()
    {
        var matches = await CompleteAsync("--target=wasm\n:8\n", "stub build --target=w");

        var match = Assert.Single(matches);
        Assert.Equal("--target=wasm", match.Text);
    }

    [Fact]
    public async Task AFilePatternOffersMatchingFilesAndDirectoriesToDescend()
    {
        var matches = await CompleteAsync(
            ":9\t*.csproj\n",
            "stub build ",
            directory =>
            {
                File.WriteAllText(Path.Combine(directory, "App.csproj"), "");
                File.WriteAllText(Path.Combine(directory, "notes.md"), "");
                Directory.CreateDirectory(Path.Combine(directory, "src"));
            });
        var texts = matches.Select(match => match.Text).ToArray();

        Assert.Contains("App.csproj", texts);
        Assert.Contains("src" + Path.DirectorySeparatorChar, texts);
        Assert.DoesNotContain("notes.md", texts);
    }

    [Fact]
    public async Task ADirectoryWithSpacesIsQuoted()
    {
        var matches = await CompleteAsync(
            ":9\n",
            "stub build ",
            directory => Directory.CreateDirectory(Path.Combine(directory, "My Dir")));
        var texts = matches.Select(match => match.Text).ToArray();

        Assert.Contains($"'My Dir{Path.DirectorySeparatorChar}'", texts);
    }

    [Fact]
    public async Task AShortOptionHeadIsPutBackInFrontOfTheCandidate()
    {
        var matches = await CompleteAsync(
            ":1\t\t-o\n",
            "stub build -os",
            directory => Directory.CreateDirectory(Path.Combine(directory, "src")));

        Assert.Contains(
            "-osrc" + Path.DirectorySeparatorChar,
            matches.Select(match => match.Text));
    }

    [Fact]
    public async Task AnErrorTrailerOffersNothing()
    {
        var matches = await CompleteAsync("build\n:32\n", "stub bu", directory =>
            File.WriteAllText(Path.Combine(directory, "App.csproj"), ""));

        Assert.Empty(matches);
    }

    [Fact]
    public async Task AnAnswerWithoutATrailerIsRefused()
    {
        var matches = await CompleteAsync("build\nrepo\n", "stub bu");

        Assert.Empty(matches);
    }

    [Theory]
    [InlineData(null, 0, "live")]
    [InlineData("cached\n:8\n", 0, "cached")]
    [InlineData("cached\n:8\n", 1, "live")]
    [InlineData("partial\n", 0, "live")]
    [InlineData("cached\n:foo\n", 0, "live")]
    public async Task AFrontendHitWinsAndAFailedOrMalformedReplyFallsBack(
        string? frontendAnswer,
        int frontendExit,
        string expected)
    {
        var matches = await CompleteAsync(
            "live\n:8\n",
            "stub ",
            frontend: "stub-complete",
            frontendAnswer: frontendAnswer,
            frontendExit: frontendExit);

        Assert.Equal([expected], matches.Select(match => match.Text));
    }

    [Fact]
    public async Task ACachePathReachesTheFrontendVerbatim()
    {
        const string line = "stub ";
        var cache = Path.Combine(
            Path.GetTempPath(), "respect-cache-" + Guid.NewGuid().ToString("N"), "O'Brien dir", "cache.json");
        string? captured = null;

        var matches = await CompleteAsync(
            "live\n:8\n",
            line,
            frontend: "stub-complete",
            frontendAnswer: "cached\n:8\n",
            cachePath: cache,
            inspect: directory =>
            {
                captured = File.ReadAllText(Path.Combine(directory, "frontend-args.txt"));
                Assert.False(File.Exists(Path.Combine(directory, "stub-args.txt")));
            });

        Assert.Equal(["cached"], matches.Select(match => match.Text));
        Assert.Contains(cache, captured!, StringComparison.Ordinal);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                ["--snapshot", cache, "--app", "stub", "--", line],
                captured!.TrimEnd('\n').Split('\n'));
        }
    }

    private static async Task<List<CompletionMatch>> CompleteAsync(
        string answer,
        string line,
        Action<string>? populate = null,
        string? frontend = null,
        string? frontendAnswer = null,
        int frontendExit = 0,
        string? cachePath = null,
        Action<string>? inspect = null)
    {
        Assert.SkipUnless(PwshPath is not null, "PowerShell (pwsh) is not installed.");

        var directory = Directory.CreateTempSubdirectory("rcl-pwsh-").FullName;
        var token = TestContext.Current.CancellationToken;

        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "answer"), answer, token);

            if (frontendAnswer is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(directory, "frontend-answer"), frontendAnswer, token);
            }

            await File.WriteAllTextAsync(
                Path.Combine(directory, "frontend-exit.txt"),
                frontendExit.ToString(),
                token);

            // The scripts call a real executable, not a session function: PowerShell treats a
            // function's single-dash parameters through its own binder, which would bypass the
            // native completer for lines like `stub build -os`.
            await WriteStubAsync(directory, "stub", token);
            await WriteStubAsync(directory, "stub-complete", token);

            await File.WriteAllTextAsync(
                Path.Combine(directory, "completion.ps1"),
                CompletionScripts.Render("powershell", "stub", frontend, cachePath),
                token);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "drive.ps1"),
                DriveScript,
                token);
            var lineFile = Path.Combine(directory, "line.txt");
            await File.WriteAllTextAsync(lineFile, line, token);

            populate?.Invoke(directory);

            var start = new ProcessStartInfo(PwshPath!)
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            start.ArgumentList.Add("-NoLogo");
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-File");
            start.ArgumentList.Add("drive.ps1");
            start.ArgumentList.Add(lineFile);
            start.Environment[OperatingSystem.IsWindows() ? "Path" : "PATH"] =
                directory + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? string.Empty);

            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync(token);
            var stderr = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);

            Assert.True(
                process.ExitCode == 0,
                $"pwsh exited {process.ExitCode}.\nstdout:\n{await stdout}\nstderr:\n{await stderr}");

            var parsed = JsonNode.Parse(
                await File.ReadAllTextAsync(Path.Combine(directory, "result.json"), token))!;
            var matches = new List<CompletionMatch>();

            foreach (var item in parsed["items"]!.AsArray())
            {
                matches.Add(new CompletionMatch(
                    item!["text"]!.GetValue<string>(),
                    item["list"]!.GetValue<string>(),
                    item["tip"]!.GetValue<string>(),
                    item["type"]!.GetValue<string>()));
            }

            Assert.Equal(parsed["count"]!.GetValue<int>(), matches.Count);
            inspect?.Invoke(directory);
            return matches;
        }
        finally
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
                // A failed test should keep its original exception; cleanup is best-effort.
            }
        }
    }

    private static async Task WriteStubAsync(string directory, string name, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            var frontend = name.EndsWith("-complete", StringComparison.Ordinal);
            var capture = frontend ? "frontend-args.txt" : "stub-args.txt";
            var answer = frontend ? "frontend-answer" : "answer";
            var exitFile = frontend ? "frontend-exit.txt" : "stub-exit.txt";
            var script = $"""
                @echo off
                setlocal
                set "DIR=%~dp0"
                echo(%* > "%DIR%{capture}"
                if exist "%DIR%{answer}" type "%DIR%{answer}"
                set "CODE=0"
                if exist "%DIR%{exitFile}" set /p CODE=<"%DIR%{exitFile}"
                exit /b %CODE%
                """;
            await File.WriteAllTextAsync(
                Path.Combine(directory, name + ".cmd"),
                script.Replace("\n", "\r\n", StringComparison.Ordinal),
                cancellationToken);
            return;
        }

        var unix = """
            #!/bin/sh
            dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
            name=$(basename -- "$0")
            case "$name" in
              *-complete)
                printf '%s\n' "$@" > "$dir/frontend-args.txt"
                answer="$dir/frontend-answer"
                exitfile="$dir/frontend-exit.txt"
                ;;
              *)
                printf '%s\n' "$@" > "$dir/stub-args.txt"
                answer="$dir/answer"
                exitfile="$dir/stub-exit.txt"
                ;;
            esac
            [ ! -f "$answer" ] || cat "$answer"
            [ ! -f "$exitfile" ] || exit "$(cat "$exitfile")"
            exit 0
            """;
        var path = Path.Combine(directory, name);
        await File.WriteAllTextAsync(path, unix, cancellationToken);
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string? FindPwsh()
    {
        var path = Environment.GetEnvironmentVariable("PATH");

        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in OperatingSystem.IsWindows() ? new[] { "pwsh.exe", "pwsh" } : new[] { "pwsh" })
            {
                var candidate = Path.Combine(entry, name);

                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private sealed record CompletionMatch(string Text, string List, string Tip, string Type);

    private const string DriveScript = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
        . (Join-Path $PSScriptRoot 'completion.ps1')

        $line = [System.IO.File]::ReadAllText($args[0])
        $result = [System.Management.Automation.CommandCompletion]::CompleteInput($line, $line.Length, $null)
        $items = @()
        foreach ($match in $result.CompletionMatches) {
            $items += [ordered]@{
                text = [string]$match.CompletionText
                list = [string]$match.ListItemText
                tip = [string]$match.ToolTip
                type = [string]$match.ResultType
            }
        }
        $payload = [ordered]@{ count = $items.Count; items = @($items) }
        [System.IO.File]::WriteAllText((Join-Path $PSScriptRoot 'result.json'), ($payload | ConvertTo-Json -Depth 5 -Compress))
        """;
}
