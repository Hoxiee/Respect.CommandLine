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
    public void AnUnknownShellIsRefused()
    {
        Assert.Throws<ArgumentException>(() => CompletionScripts.Render("csh", "app"));
    }

    [Theory]
    [InlineData("app; rm -rf /")]
    [InlineData("app$(id)")]
    [InlineData("app name")]
    [InlineData("-app")]
    [InlineData("")]
    public void ANameThatWouldNeedEscapingIsRefusedRatherThanEscaped(string program)
    {
        // Escaping correctly for four interpreters at once is a harder problem than refusing the
        // handful of names that would need it.
        Assert.False(CompletionScripts.IsValidProgramName(program));
        Assert.Throws<ArgumentException>(() => CompletionScripts.Render("bash", program));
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

    private static string Path(string shell, Func<string, string?> environment)
        => CompletionScripts.InstallPath(shell, "app", environment)
            .Replace('\\', '/');

    private static Func<string, string?> Read(params (string Name, string Value)[] entries)
    {
        var map = entries.ToDictionary(entry => entry.Name, entry => entry.Value, StringComparer.Ordinal);

        return name => map.TryGetValue(name, out var value) ? value : null;
    }
}
