using System.Diagnostics;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Runs the generated zsh function outside a real completion context, with the completion builtins
/// stubbed. The branch under test is the frontend gate and trailer parsing; the interactive shell
/// plumbing is covered by <c>zsh -n</c> in CI.
/// </summary>
public sealed class ZshScriptTests
{
    private static readonly string? ZshPath = new[] { "/usr/bin/zsh", "/bin/zsh" }.FirstOrDefault(File.Exists);

    [Theory]
    [InlineData("printf 'cached\\n:8\\n'", "cached")]
    [InlineData("printf 'cached\\r\\n:8\\r\\n'", "cached")]
    [InlineData("printf 'cached\\n:foo\\n'", "live")]
    [InlineData("printf 'cached\\n:8x\\n'", "live")]
    public async Task TheFrontendBranchBehavesLikeBash(string frontend, string expected)
    {
        Assert.SkipUnless(ZshPath is not null, "zsh is not installed.");

        var directory = Directory.CreateTempSubdirectory("rcl-zsh-").FullName;

        try
        {
            await WriteExecutableAsync(Path.Combine(directory, "stub"), "#!/bin/sh\nprintf 'live\\n:8\\n'\n", Token);
            await WriteExecutableAsync(Path.Combine(directory, "stub-complete"), "#!/bin/sh\n" + frontend + "\n", Token);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "completion.zsh"),
                CompletionScripts.Render("zsh", "stub", "stub-complete"),
                Token);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "drive.zsh"),
                """
                compdef() { :; }
                compadd() { print -r -- "compadd:$*"; }
                compset() { :; }
                _files() { :; }
                _command_names() { :; }
                _path_files() { :; }
                source ./completion.zsh
                BUFFER=$1
                CURSOR=${#BUFFER}
                _respect_completion_stub
                print -r -- "status=$?"
                """,
                Token);

            var start = new ProcessStartInfo(ZshPath!)
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-f");
            start.ArgumentList.Add("./drive.zsh");
            start.ArgumentList.Add("stub ");
            start.Environment["PATH"] = directory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

            using var process = Process.Start(start)!;
            var stdout = await process.StandardOutput.ReadToEndAsync(Token);
            var stderr = await process.StandardError.ReadToEndAsync(Token);
            await process.WaitForExitAsync(Token);

            Assert.True(process.ExitCode == 0, stderr);
            Assert.Contains("status=0", stdout, StringComparison.Ordinal);
            Assert.Contains(expected, stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("\r", stdout, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AFileNamePatternWithZshQualifiersFallsBackToPlainFiles()
    {
        Assert.SkipUnless(ZshPath is not null, "zsh is not installed.");

        var directory = Directory.CreateTempSubdirectory("rcl-zsh-pattern-").FullName;

        try
        {
            await WriteExecutableAsync(
                Path.Combine(directory, "stub"),
                "#!/bin/sh\nprintf ':1\\t*.cs(e:touch pwned)\\n'\n",
                Token);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "completion.zsh"),
                CompletionScripts.Render("zsh", "stub", frontend: null),
                Token);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "drive.zsh"),
                """
                compdef() { :; }
                compadd() { :; }
                compset() { :; }
                _files() { print -r -- 'files-called'; }
                _command_names() { :; }
                _path_files() { print -r -- "path-files:$*"; }
                source ./completion.zsh
                BUFFER=$1
                CURSOR=${#BUFFER}
                _respect_completion_stub
                """,
                Token);

            var start = new ProcessStartInfo(ZshPath!)
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-f");
            start.ArgumentList.Add("./drive.zsh");
            start.ArgumentList.Add("stub build ");
            start.Environment["PATH"] = directory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

            using var process = Process.Start(start)!;
            var stdout = await process.StandardOutput.ReadToEndAsync(Token);
            var stderr = await process.StandardError.ReadToEndAsync(Token);
            await process.WaitForExitAsync(Token);

            Assert.True(process.ExitCode == 0, stderr);
            Assert.Contains("files-called", stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("path-files:", stdout, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ACachePathReachesTheFrontendVerbatim()
    {
        Assert.SkipUnless(ZshPath is not null, "zsh is not installed.");

        var directory = Directory.CreateTempSubdirectory("rcl-zsh-cache-").FullName;

        try
        {
            var cache = Path.Combine(directory, "O'Brien dir", "cache.json");
            var argsPath = Path.Combine(directory, "frontend-args");
            await WriteExecutableAsync(Path.Combine(directory, "stub"), "#!/bin/sh\nprintf 'live\\n:8\\n'\n", Token);
            await WriteExecutableAsync(
                Path.Combine(directory, "stub-complete"),
                "#!/bin/sh\nprintf '%s\\n' \"$@\" > \"$(dirname \"$0\")/frontend-args\"\nprintf 'cached\\n:8\\n'\n",
                Token);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "completion.zsh"),
                CompletionScripts.Render("zsh", "stub", "stub-complete", cache),
                Token);
            await File.WriteAllTextAsync(
                Path.Combine(directory, "drive.zsh"),
                """
                compdef() { :; }
                compadd() { print -r -- "compadd:$*"; }
                compset() { :; }
                _files() { :; }
                _command_names() { :; }
                _path_files() { :; }
                source ./completion.zsh
                BUFFER=$1
                CURSOR=${#BUFFER}
                _respect_completion_stub
                print -r -- "status=$?"
                """,
                Token);

            var start = new ProcessStartInfo(ZshPath!)
            {
                WorkingDirectory = directory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add("-f");
            start.ArgumentList.Add("./drive.zsh");
            start.ArgumentList.Add("stub ");
            start.Environment["PATH"] = directory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

            using var process = Process.Start(start)!;
            var stdout = await process.StandardOutput.ReadToEndAsync(Token);
            var stderr = await process.StandardError.ReadToEndAsync(Token);
            await process.WaitForExitAsync(Token);

            Assert.True(process.ExitCode == 0, stderr);
            Assert.Contains("status=0", stdout, StringComparison.Ordinal);
            Assert.Equal(["--snapshot", cache, "--app", "stub", "--", "stub "], await File.ReadAllLinesAsync(argsPath, Token));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task WriteExecutableAsync(string path, string content, CancellationToken cancellationToken = default)
    {
        await File.WriteAllTextAsync(path, content, cancellationToken);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
