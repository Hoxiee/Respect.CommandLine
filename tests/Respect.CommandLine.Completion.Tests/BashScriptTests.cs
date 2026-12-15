using System.Diagnostics;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Runs the generated bash script in bash.
/// </summary>
/// <remarks>
/// <para>
/// The engine is a pure function and tested as one; the script is where the answer meets a
/// shell, and no amount of reading it establishes what bash does with a candidate. Every case
/// below is one that reading got wrong: readline replaces the text after the last character in
/// <c>COMP_WORDBREAKS</c>, which by default holds <c>=</c> and <c>:</c>, so a candidate spelled
/// in full is inserted on top of what is already there — <c>--target=w</c> completed to
/// <c>--target=w--target=wasm</c> until the script started trimming.
/// </para>
/// <para>
/// The program the script calls is a stub that prints a canned answer, so this covers the script
/// and nothing else. Readline itself is not involved: what is asserted is
/// <c>COMPREPLY</c> — the candidates expressed relative to the fragment readline will replace,
/// which is exactly what was wrong.
/// </para>
/// </remarks>
public sealed class BashScriptTests
{
    private static readonly string? BashPath = FindBash();

    [Fact]
    public async Task AnOrdinaryWordGetsTheCandidateAsItStands()
    {
        var result = await CompleteAsync("build\tCompile the project.\nrepo\tManage repositories.\n:8\n", "stub bu");

        // The description is dropped: bash has nowhere to show one.
        Assert.Equal(["build", "repo"], result.Candidates);
    }

    [Fact]
    public async Task AValueAfterAnEqualsSignIsOfferedWithoutRespellingTheOption()
    {
        // The case that was broken. readline is about to replace "w", not "--target=w", so a
        // candidate of "--target=wasm" would have produced "--target=w--target=wasm".
        var result = await CompleteAsync("--target=wasm\n--target=wat\n:8\n", "stub build --target=w");

        Assert.Equal(["wasm", "wat"], result.Candidates);
    }

    [Fact]
    public async Task AWordEndingInAnEqualsSignLeavesTheWholeValueToBeInserted()
    {
        var result = await CompleteAsync("--target=wasm\n:8\n", "stub build --target=");

        Assert.Equal(["wasm"], result.Candidates);
    }

    [Fact]
    public async Task AColonIsTrimmedTheSameWayBecauseItIsAlsoABreakCharacter()
    {
        var result = await CompleteAsync("localhost:8080\nlocalhost:9090\n:8\n", "stub serve localhost:");

        Assert.Equal(["8080", "9090"], result.Candidates);
    }

    [Fact]
    public async Task ADashIsNotABreakCharacterSoAnOptionIsOfferedInFull()
    {
        var result = await CompleteAsync("--jobs\n--verbose\n:8\n", "stub build --");

        Assert.Equal(["--jobs", "--verbose"], result.Candidates);
    }

    [Fact]
    public async Task AFilePatternOffersMatchingFilesAndDirectoriesToDescendInto()
    {
        var result = await CompleteAsync(":9\t*.csproj\n", "stub build ", directory =>
        {
            File.WriteAllText(Path.Combine(directory, "App.csproj"), "");
            File.WriteAllText(Path.Combine(directory, "notes.md"), "");
            Directory.CreateDirectory(Path.Combine(directory, "src"));
        });

        Assert.Contains("App.csproj", result.Candidates);
        Assert.Contains("src", result.Candidates);
        Assert.DoesNotContain("notes.md", result.Candidates);
    }

    [Fact]
    public async Task ADirectoryAfterAnEqualsSignIsOfferedRelativeToTheValue()
    {
        // The other half of the same mistake: the path has to be looked up under "sub", not
        // under "--output=sub", and offered back without the part readline is keeping.
        var result = await CompleteAsync(":10\n", "stub build --output=sub", directory =>
        {
            Directory.CreateDirectory(Path.Combine(directory, "subdir"));
            Directory.CreateDirectory(Path.Combine(directory, "other"));
        });

        Assert.Equal(["subdir"], result.Candidates);
    }

    [Fact]
    public async Task AnAbbreviatedOptionInsertsOnlyTheValueAfterTheEquals()
    {
        var result = await CompleteAsync("--format=json\n:8\t\t--form=\n", "stub build --form=js");

        Assert.Equal(["json"], result.Candidates);
    }

    [Fact]
    public async Task AShortOptionHeadIsPutBackInFrontOfTheCandidate()
    {
        var result = await CompleteAsync(":1\t\t-o\n", "stub build -os", directory =>
            Directory.CreateDirectory(Path.Combine(directory, "src")));

        Assert.Contains("-osrc", result.Candidates);
    }

    [Fact]
    public async Task GlobMetacharactersInCandidatesAreEscapedRatherThanExpandedByBash()
    {
        var result = await CompleteAsync("a[1].txt\n:8\n", "stub a", directory =>
        {
            File.WriteAllText(Path.Combine(directory, "a[1].txt"), "");
            File.WriteAllText(Path.Combine(directory, "a1.txt"), "");
        });

        Assert.Contains(@"a\[1\].txt", result.Candidates);
    }

    [Fact]
    public async Task ShellMetacharactersInCommandCandidatesAreInert()
    {
        const string candidate = "rclx$(touch pwned)";
        var result = await CompleteAsync(":4\n", "stub rclx", directory =>
        {
            var path = Path.Combine(directory, candidate);
            File.WriteAllText(path, "");

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        });

        Assert.Contains(@"rclx\$\(touch\ pwned\)", result.Candidates);
        Assert.DoesNotContain(candidate, result.Candidates);
    }

    [Fact]
    public async Task ShellMetacharactersInCandidatesAreInert()
    {
        const string candidate = "x$(touch pwned)";
        var result = await CompleteAsync(candidate + "\n:8\n", "stub x");

        Assert.Equal([@"x\$\(touch\ pwned\)"], result.Candidates);
    }

    [Fact]
    public async Task AnOpeningQuoteIsClosedAroundTheCandidate()
    {
        var result = await CompleteAsync("build\tCompile.\n:8\n", "stub 'bu");

        Assert.Equal(["'build'"], result.Candidates);
    }

    [Fact]
    public async Task AnErrorTrailerOffersNothingAndSaysSo()
    {
        // Nothing at all, rather than bash's habit of falling back to filenames.
        var result = await CompleteAsync(":32\n", "stub nonsense ", directory =>
            File.WriteAllText(Path.Combine(directory, "App.csproj"), ""));

        Assert.Empty(result.Candidates);
        Assert.Equal(1, result.Status);
    }

    [Fact]
    public async Task AnAnswerWithoutATrailerIsRefusedRatherThanHalfUsed()
    {
        var result = await CompleteAsync("build\nrepo\n", "stub bu");

        Assert.Empty(result.Candidates);
        Assert.Equal(1, result.Status);
    }

    [Theory]
    [InlineData(null, "live")]
    [InlineData("printf 'cached\\n:8\\n'", "cached")]
    [InlineData("printf 'cached\\r\\n:8\\r\\n'", "cached")]
    [InlineData("printf 'cached\\n:8\\n'; exit 1", "live")]
    [InlineData("printf 'partial\\n'", "live")]
    [InlineData("printf 'cached\\n:foo\\n'", "live")]
    [InlineData("printf 'cached\\n:8x\\n'", "live")]
    [InlineData("printf ':debug\\n:8\\n'", ":debug")]
    public async Task AFrontendHitWinsAndAFailedOrPartialReplyFallsBack(string? stub, string expected)
    {
        var result = await CompleteAsync("live\n:8\n", "stub ", directory =>
        {
            if (stub is not null)
            {
                var path = Path.Combine(directory, "stub-complete");
                File.WriteAllText(path, "#!/bin/sh\n" + stub + "\n");
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }
        }, frontend: "stub-complete");

        Assert.Equal([expected], result.Candidates);
    }

    [Fact]
    public async Task ACachePathReachesTheFrontendVerbatim()
    {
        const string line = "stub ";
        var cache = Path.Combine(
            Path.GetTempPath(), "respect-cache-" + Guid.NewGuid().ToString("N"), "O'Brien dir", "cache.json");
        string? argsPath = null;

        var result = await CompleteAsync(
            "live\n:8\n",
            line,
            directory =>
            {
                argsPath = Path.Combine(directory, "frontend-args");
                var frontend = Path.Combine(directory, "stub-complete");
                File.WriteAllText(
                    frontend,
                    "#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$(dirname \"$0\")/frontend-args\"\nprintf 'cached\\n:8\\n'\n");
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(frontend, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            },
            frontend: "stub-complete",
            cachePath: cache,
            inspect: _ =>
            {
                var args = File.ReadAllLines(argsPath!);
                Assert.Equal(["--snapshot", cache, "--app", "stub", "--", line], args);
            });

        Assert.Equal(0, result.Status);
        Assert.Equal(["cached"], result.Candidates);
    }

    [Fact]
    public async Task AMalformedTrailerFromTheLiveProgramIsRefused()
    {
        var result = await CompleteAsync("build\n:foo\n", "stub bu");

        Assert.Empty(result.Candidates);
        Assert.Equal(1, result.Status);
    }

    [Theory]
    [InlineData("build\r\n:8\r\n", "build")]
    [InlineData("build\n:8\r\n", "build")]
    public async Task CarriageReturnsAreStrippedFromTheLiveAnswer(string answer, string expected)
    {
        var result = await CompleteAsync(answer, "stub bu");

        Assert.Equal([expected], result.Candidates);
    }

    private static async Task<(int Status, string[] Candidates)> CompleteAsync(
        string answer,
        string line,
        Action<string>? populate = null,
        string? frontend = null,
        string? cachePath = null,
        Action<string>? inspect = null)
    {
        Assert.SkipUnless(BashPath is not null, "bash is not installed.");

        var directory = Directory.CreateTempSubdirectory("rcl-bash-").FullName;

        try
        {
            // A stub rather than a built sample: what is under test is the script, so the
            // program it calls should do nothing but hand back an answer.
            var stub = Path.Combine(directory, "stub");
            await File.WriteAllTextAsync(
                stub,
                "#!/bin/sh\ncat \"$(dirname \"$0\")/answer\"\n",
                TestContext.Current.CancellationToken);
            // Guarded rather than suppressed: the whole fixture is skipped without bash, and
            // the only platform that has bash and no file modes is one this never reaches.
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    stub,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            await File.WriteAllTextAsync(
                Path.Combine(directory, "answer"), answer, TestContext.Current.CancellationToken);

            populate?.Invoke(directory);

            await File.WriteAllTextAsync(
                Path.Combine(directory, "completion.bash"),
                CompletionScripts.Render("bash", "stub", frontend, cachePath),
                TestContext.Current.CancellationToken);

            // COMP_WORDS is set the way readline would split this line, even though the script
            // reads the word off COMP_LINE: a script that went back to COMP_WORDS would then
            // still see what bash really passes.
            await File.WriteAllTextAsync(
                Path.Combine(directory, "drive.bash"),
                """
                source ./completion.bash
                COMP_LINE=$1
                COMP_POINT=${#COMP_LINE}
                IFS=$' \t\n'
                read -ra COMP_WORDS <<< "${COMP_LINE//[=:]/ & }"
                COMP_CWORD=$(( ${#COMP_WORDS[@]} - 1 ))
                [[ $COMP_LINE == *' ' ]] && COMP_WORDS+=("") && COMP_CWORD=${#COMP_WORDS[@]}
                COMPREPLY=()
                _respect_completion_stub
                printf 'status=%s\n' "$?"
                (( ${#COMPREPLY[@]} )) && printf 'item=%s\n' "${COMPREPLY[@]}"
                """,
                TestContext.Current.CancellationToken);

            var start = new ProcessStartInfo(BashPath!)
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            start.ArgumentList.Add("--noprofile");
            start.ArgumentList.Add("--norc");
            start.ArgumentList.Add("./drive.bash");
            start.ArgumentList.Add(line);
            start.Environment["PATH"] = directory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

            using var process = Process.Start(start)!;
            var stdout = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            inspect?.Invoke(directory);

            var status = 0;
            var candidates = new List<string>();

            foreach (var output in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (output.StartsWith("status=", StringComparison.Ordinal))
                {
                    status = int.Parse(output["status=".Length..], provider: null);
                }
                else if (output.StartsWith("item=", StringComparison.Ordinal))
                {
                    candidates.Add(output["item=".Length..]);
                }
            }

            return (status, [.. candidates]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string? FindBash()
    {
        // The fixture drives bash with POSIX process and file-mode assumptions; a Windows bash
        // (for example Git Bash) cannot execute the stub the way the script expects, so the
        // shell suite stays a Unix-host contract and reports skipped here.
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        if (Environment.GetEnvironmentVariable("BASH_PATH") is { Length: > 0 } configured
            && File.Exists(configured))
        {
            return configured;
        }

        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(path))
        {
            var name = OperatingSystem.IsWindows() ? "bash.exe" : "bash";
            foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return new[] { "/usr/bin/bash", "/bin/bash" }.FirstOrDefault(File.Exists);
    }
}
