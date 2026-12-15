using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers script generation and where <c>--install</c> puts the result.
/// </summary>
public sealed class CompletionScriptsTests
{
    [Theory]
    [InlineData("bash")]
    [InlineData("zsh")]
    [InlineData("fish")]
    [InlineData("powershell")]
    public void EveryShellHasAScriptWithBothPlaceholdersFilled(string shell)
    {
        var script = CompletionScripts.Render(shell, "my-app");

        Assert.Contains("my-app", script, StringComparison.Ordinal);
        Assert.DoesNotContain("%COMMAND%", script, StringComparison.Ordinal);
        Assert.DoesNotContain("%FUNCTION%", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ADashInTheNameBecomesAnUnderscoreInIdentifiers()
    {
        // Three of the four shells cannot have a dash in a function name.
        var script = CompletionScripts.Render("bash", "my-app");

        Assert.Contains("_respect_completion_my_app", script, StringComparison.Ordinal);
        Assert.Contains("complete -F _respect_completion_my_app my-app", script, StringComparison.Ordinal);
    }

    [Fact]
    public void AFrontendCallCarriesTheApplicationAndCachePath()
    {
        var cache = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "My Dir", "cache.json");
        var script = CompletionScripts.Render("bash", "app", "app-complete", cache);

        Assert.Contains($"command app-complete --snapshot '{cache}' --app app -- \"$line\"", script, StringComparison.Ordinal);
        Assert.Contains("[[ $directive == [0-9]* && $directive != *[^0-9]* ]]", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ACachePathIsQuotedForTheShell()
    {
        var cache = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "O'Brien", "cache.json");
        var script = CompletionScripts.Render("zsh", "app", "app-complete", cache);

        Assert.Contains($"--snapshot '{cache.Replace("'", "'\\''", StringComparison.Ordinal)}'", script, StringComparison.Ordinal);
    }

    [Fact]
    public void APercentPlaceholderInTheCachePathIsNotRewritten()
    {
        var cache = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "%FUNCTION%", "cache.json");
        var script = CompletionScripts.Render("zsh", "app", "app-complete", cache);

        Assert.Contains($"--snapshot '{cache}'", script, StringComparison.Ordinal);
        Assert.DoesNotContain("_respect_completion_%FUNCTION%", script, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDefaultScriptDoesNotTryAFrontend()
    {
        var script = CompletionScripts.Render("bash", "app");

        Assert.DoesNotContain("--app app --", script, StringComparison.Ordinal);
        Assert.DoesNotContain("--snapshot", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ACachePathMustBeAbsoluteAndControlFree()
    {
        var root = System.IO.Path.GetTempPath();

        Assert.Throws<ArgumentException>(() => CompletionScripts.Render("bash", "app", "app-complete", "relative/cache.json"));
        Assert.Throws<ArgumentException>(() => CompletionScripts.Render("bash", "app", "app-complete", string.Empty));
        Assert.Throws<ArgumentException>(() => CompletionScripts.Render("bash", "app", "app-complete", System.IO.Path.Combine(root, "cache\n.json")));
        Assert.Throws<ArgumentException>(() => CompletionScripts.Render("bash", "app", "app-complete", System.IO.Path.Combine(root, "cache\r.json")));
        Assert.Throws<ArgumentException>(() => CompletionScripts.Render("bash", "app", "app-complete", System.IO.Path.Combine(root, "cache\t.json")));
        Assert.Throws<ArgumentException>(() => CompletionScripts.Render("bash", "app", "app-complete", System.IO.Path.Combine(root, "cache\0.json")));
        Assert.Throws<ArgumentException>(() => CompletionScripts.Render("bash", "app", "app-complete", System.IO.Path.Combine(root, "cache\u2018.json")));
        Assert.Throws<ArgumentException>(() => CompletionScripts.Render("bash", "app", "app-complete", System.IO.Path.Combine(root, "cache\u201d.json")));
    }

    [Fact]
    public void PowerShellQuotesCandidatesThroughTheSharedHelper()
    {
        var script = CompletionScripts.Render("powershell", "app");

        Assert.Contains("function __RespectCompletionQuote", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("__RespectCompletionQuote $value", script, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ACachePathNeedsAFrontend()
    {
        Assert.Throws<ArgumentException>(() => CompletionScripts.Render(
            "bash", "app", frontend: null, cachePath: System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cache.json")));
    }

    [Theory]
    [InlineData("bash")]
    [InlineData("zsh")]
    [InlineData("fish")]
    [InlineData("powershell")]
    public void EveryShellCanTryAFrontend(string shell)
    {
        var script = CompletionScripts.Render(shell, "app", "app-complete");

        Assert.Contains("app-complete --app app --", script, StringComparison.Ordinal);
        Assert.Contains("app completion complete --", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("app")]
    [InlineData("printf")]
    [InlineData("PRINTF")]
    [InlineData("test")]
    [InlineData("command")]
    [InlineData("eval")]
    [InlineData("print")]
    [InlineData("zstyle")]
    public void AFrontendMustBeADistinctExternalName(string frontend)
    {
        Assert.Throws<ArgumentException>(() => CompletionScripts.Render("bash", "app", frontend));
    }

    [Fact]
    public void AnExecutableOnPathIsRecognised()
    {
        var name = OperatingSystem.IsWindows() ? "cmd" : "sh";

        Assert.True(CompletionScripts.IsExecutableOnPath(name));
        Assert.False(CompletionScripts.IsExecutableOnPath("respect-no-such-frontend-" + Guid.NewGuid().ToString("N")));
        Assert.False(CompletionScripts.IsExecutableOnPath("../app"));
    }

    [Fact]
    public void AnUnknownShellIsRefused()
    {
        Assert.Throws<ArgumentException>(() => CompletionScripts.Render("csh", "app"));
    }

    /// <summary>
    /// The program name is interpolated into shell source, so anything that would end a word, a
    /// string, or a command in any of the four shells must never reach a script.
    /// </summary>
    /// <param name="program">The name.</param>
    /// <remarks>
    /// Escaping correctly for four interpreters at once is a harder problem than refusing the
    /// handful of names that would need it, and the allow-list is what makes the refusal total:
    /// these cases document the shapes, they do not enumerate them. Every shell is checked, not
    /// just bash, because the substitution is shared and a per-shell exemption would be a hole in
    /// exactly one script.
    /// </remarks>
    [Theory]
    [InlineData("app; rm -rf /")]
    [InlineData("app$(id)")]
    [InlineData("app`id`")]
    [InlineData("app${IFS}x")]
    [InlineData("app$IFS")]
    [InlineData("app|tee /tmp/x")]
    [InlineData("app&&id")]
    [InlineData("app\nid")]
    [InlineData("app\rid")]
    [InlineData("app'id'")]
    [InlineData("app\"id\"")]
    [InlineData("app\\id")]
    [InlineData("app name")]
    [InlineData("app\tname")]
    [InlineData("app#comment")]
    [InlineData("app>out")]
    [InlineData("app*")]
    [InlineData("../app")]
    [InlineData("/usr/bin/app")]
    [InlineData("-app")]
    [InlineData(".app")]
    [InlineData("_app")]
    [InlineData("app\0null")]
    [InlineData("app\n")]
    [InlineData("app\r\n")]
    [InlineData("app\u2028sep")]
    [InlineData("")]
    [InlineData(" ")]
    public void ANameThatWouldNeedEscapingIsRefusedRatherThanEscaped(string program)
    {
        Assert.False(CompletionScripts.IsValidProgramName(program));

        foreach (var shell in CompletionScripts.ShellNames)
        {
            Assert.Throws<ArgumentException>(() => CompletionScripts.Render(shell, program));
        }
    }

    [Fact]
    public void AnAcceptedNameAppearsInTheScriptWithNothingAroundItToInterpret()
    {
        // The other half of the guarantee: what does get through carries no shell metacharacter, so
        // a reader of a generated script never has to reason about quoting to know it is inert.
        // PowerShell needs no identifier of its own, hence the name alone there.
        foreach (var shell in CompletionScripts.ShellNames)
        {
            var script = CompletionScripts.Render(shell, "my_app.tool-2");

            Assert.Contains("my_app.tool-2", script, StringComparison.Ordinal);

            if (shell != "powershell")
            {
                Assert.Contains("respect_completion_my_app_tool_2", script, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("app")]
    [InlineData("my-app")]
    [InlineData("my_app.tool")]
    [InlineData("app2")]
    public void AnOrdinaryNameIsAccepted(string program)
    {
        Assert.True(CompletionScripts.IsValidProgramName(program));
    }

    [Fact]
    public void TheInstallPathsFollowXdgWhenItIsSet()
    {
        var environment = Read(("HOME", "/home/u"), ("XDG_DATA_HOME", "/d"), ("XDG_CONFIG_HOME", "/c"));

        Assert.Equal("/d/bash-completion/completions/app", Path("bash", environment));
        Assert.Equal("/d/zsh/site-functions/_app", Path("zsh", environment));
        Assert.Equal("/c/fish/completions/app.fish", Path("fish", environment));
    }

    [Fact]
    public void TheInstallPathsFallBackToTheHomeDirectory()
    {
        // A relative XDG value is not a valid one, and honouring it would put the file somewhere
        // that depends on which directory the user happened to be in.
        var environment = Read(("HOME", "/home/u"), ("XDG_DATA_HOME", "relative"));

        Assert.Equal("/home/u/.local/share/bash-completion/completions/app", Path("bash", environment));
        Assert.Equal("/home/u/.config/fish/completions/app.fish", Path("fish", environment));
    }

    [Fact]
    public void TheInstallPathIsAlwaysUnderTheUsersOwnDirectories()
    {
        // Installing into /usr/share would need privileges a CLI should not ask for, and would
        // leave a file behind that no uninstall of the program knows about.
        var environment = Read(("HOME", "/home/u"));

        foreach (var shell in CompletionScripts.ShellNames)
        {
            Assert.StartsWith("/home/u", Path(shell, environment), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OnlyTheShellsThatScanNothingAskTheUserToDoSomething()
    {
        // bash and fish read their completion directories unaided; zsh reads only what is on
        // fpath, and PowerShell reads nothing at all. Saying so beats writing a file that silently
        // does nothing.
        Assert.Null(CompletionScripts.PostInstallNote("bash", "/d/bash-completion/completions/app"));
        Assert.Null(CompletionScripts.PostInstallNote("fish", "/c/fish/completions/app.fish"));
        Assert.Contains("fpath", CompletionScripts.PostInstallNote("zsh", "/d/zsh/site-functions/_app")!,
            StringComparison.Ordinal);
        Assert.Contains("profile", CompletionScripts.PostInstallNote("powershell", "/c/p/app.ps1")!,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TheInstallNoteQuotesPathsThatContainShellSyntax()
    {
        var zsh = CompletionScripts.PostInstallNote("zsh", "/home/My Dir/O'Brien/zsh/_app");
        var powershell = CompletionScripts.PostInstallNote("powershell", "/home/My Dir/O'Brien/app.ps1");

        Assert.Contains("fpath=('/home/My Dir/O'\\''Brien/zsh' $fpath)", zsh, StringComparison.Ordinal);
        Assert.Contains(". '/home/My Dir/O''Brien/app.ps1'", powershell, StringComparison.Ordinal);
    }

    private static string Path(string shell, Func<string, string?> environment)
        => CompletionScripts.InstallPath(shell, "app", environment)
            .Replace('\\', '/');

    private static Func<string, string?> Read(params (string Name, string Value)[] entries)
    {
        var map = entries.ToDictionary(entry => entry.Name, entry => entry.Value, StringComparer.Ordinal);

        return name => map.TryGetValue(name, out var value) ? value : null;
    }
}
