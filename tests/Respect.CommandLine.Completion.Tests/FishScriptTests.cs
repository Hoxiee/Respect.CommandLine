using System.Diagnostics;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Runs the generated fish script in fish.
/// </summary>
/// <remarks>
/// The fish script is exercised through <c>complete -C</c>, which runs the real completion
/// function against a line without an interactive terminal. The program the script calls is a
/// stub printing a canned answer, so the test covers the script's own quoting, trailer parsing,
/// option-head preservation, path handling, and frontend gate.
/// </remarks>
public sealed class FishScriptTests
{
    private static readonly string? FishPath = FindFish();

    [Fact]
    public async Task AnOrdinaryWordGetsCandidatesWithTheirDescriptions()
    {
        var result = await CompleteAsync(
            "build\tCompile the project.\nrepo\tManage repositories.\n:8\n",
            "stub ");

        Assert.Equal(0, result.Status);
        Assert.Equal(["build\tCompile the project.", "repo\tManage repositories."], result.Candidates);
    }

    [Fact]
    public async Task AValueAfterAnEqualsSignKeepsTheOptionSpelling()
    {
        var result = await CompleteAsync("--target=wasm\n--target=wat\n:8\n", "stub build --target=w");

        Assert.Equal(["--target=wasm", "--target=wat"], result.Candidates);
    }

    [Fact]
    public async Task AnAbbreviatedOptionKeepsTheTypedHead()
    {
        var result = await CompleteAsync("--format=json\n:8\t\t--form=\n", "stub build --form=js");

        Assert.Equal(["--form=json"], result.Candidates);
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
        Assert.Contains(result.Candidates, candidate => candidate.StartsWith("src/", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Candidates, candidate => candidate.StartsWith("notes.md", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADirectoryAfterAnEqualsSignIsOfferedRelativeToTheValue()
    {
        var result = await CompleteAsync(":10\n", "stub build --output=sub/", directory =>
        {
            Directory.CreateDirectory(Path.Combine(directory, "sub", "subdir"));
            Directory.CreateDirectory(Path.Combine(directory, "sub", "other"));
        });

        Assert.Equal(
            ["--output=sub/other/", "--output=sub/subdir/"],
            result.Candidates.Select(candidate => candidate.Split('\t')[0]));
    }

    [Fact]
    public async Task AnErrorTrailerOffersNothing()
    {
        var result = await CompleteAsync(":32\n", "stub nonsense ", directory =>
            File.WriteAllText(Path.Combine(directory, "App.csproj"), ""));

        Assert.Empty(result.Candidates);
    }

    [Fact]
    public async Task AnAnswerWithoutATrailerIsRefusedRatherThanHalfUsed()
    {
        var result = await CompleteAsync("build\nrepo\n", "stub bu");

        Assert.Empty(result.Candidates);
    }

    [Theory]
    [InlineData("build\n:foo\n")]
    [InlineData("build\n:8x\n")]
    public async Task AMalformedTrailerFromTheLiveProgramIsRefused(string answer)
    {
        var result = await CompleteAsync(answer, "stub bu");

        Assert.Empty(result.Candidates);
    }

    [Theory]
    [InlineData(null, "live")]
    [InlineData("printf 'cached\\n:8\\n'", "cached")]
    [InlineData("printf 'cached\\r\\n:8\\r\\n'", "cached")]
    [InlineData("printf 'cached\\n:8\\n'; exit 1", "live")]
    [InlineData("printf 'partial\\n'", "live")]
    [InlineData("printf 'cached\\n:foo\\n'", "live")]
    [InlineData("printf 'cached\\n:8x\\n'", "live")]
    public async Task AFrontendHitWinsAndAFailedOrPartialReplyFallsBack(string? stub, string expected)
    {
        var result = await CompleteAsync("live\n:8\n", "stub ", directory =>
        {
            if (stub is not null)
            {
                WriteStub(Path.Combine(directory, "stub-complete"), "#!/bin/sh\n" + stub + "\n");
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

        var result = await CompleteAsync(
            "live\n:8\n",
            line,
            directory =>
            {
                WriteStub(
                    Path.Combine(directory, "stub-complete"),
                    "#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$(dirname \"$0\")/frontend-args\"\nprintf 'cached\\n:8\\n'\n");
            },
            frontend: "stub-complete",
            cachePath: cache,
            inspect: directory =>
            {
                var args = File.ReadAllLines(Path.Combine(directory, "frontend-args"));
                Assert.Equal(["--snapshot", cache, "--app", "stub", "--", line], args);
            });

        Assert.Equal(0, result.Status);
        Assert.Equal(["cached"], result.Candidates);
    }

    private static async Task<(int Status, string[] Candidates)> CompleteAsync(
        string answer,
        string line,
        Action<string>? populate = null,
        string? frontend = null,
        string? cachePath = null,
        Action<string>? inspect = null)
    {
        Assert.SkipUnless(FishPath is not null, "fish is not installed.");

        var directory = Directory.CreateTempSubdirectory("rcl-fish-").FullName;
        var cancellationToken = TestContext.Current.CancellationToken;

        try
        {
            // A stub rather than a built sample: what is under test is the script, so the
            // program it calls should do nothing but hand back an answer.
            WriteStub(Path.Combine(directory, "stub"), "#!/bin/sh\ncat \"$(dirname \"$0\")/answer\"\n");
            await File.WriteAllTextAsync(Path.Combine(directory, "answer"), answer, cancellationToken);

            populate?.Invoke(directory);

            var script = Path.Combine(directory, "completion.fish");
            await File.WriteAllTextAsync(
                script,
                CompletionScripts.Render("fish", "stub", frontend, cachePath),
                cancellationToken);

            var start = new ProcessStartInfo(FishPath!)
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("--no-config");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("source $argv[1]; complete -C $argv[2]");
            start.ArgumentList.Add(script);
            start.ArgumentList.Add(line);
            start.Environment["PATH"] = directory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

            using var process = Process.Start(start)!;
            var stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = await process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            inspect?.Invoke(directory);

            Assert.True(process.ExitCode == 0, stderr);

            var candidates = stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(candidate => candidate.TrimEnd('\r'))
                .ToArray();

            return (process.ExitCode, candidates);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void WriteStub(string path, string content)
    {
        File.WriteAllText(path, content);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static string? FindFish()
    {
        // The fixture writes POSIX shell stubs and relies on Unix file modes; keep the shell
        // suite a Unix-host contract and report skipped on Windows.
        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        if (Environment.GetEnvironmentVariable("FISH_PATH") is { Length: > 0 } configured
            && File.Exists(configured))
        {
            return configured;
        }

        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(path))
        {
            foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(directory, "fish");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return new[] { "/usr/bin/fish", "/bin/fish" }.FirstOrDefault(File.Exists);
    }
}
