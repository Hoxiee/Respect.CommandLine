using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Respect.CommandLine;

/// <summary>
/// The shell scripts, and where each shell expects to find one.
/// </summary>
/// <remarks>
/// Every script is a fixed text with the program name substituted in. None of them contains a
/// command, option, or value name, which is what lets a plugin add a command at run time and have
/// it complete without anybody regenerating a file. The cost is one process launch per keypress,
/// which is the same bargain git, kubectl, and gh already make.
/// </remarks>
public static partial class CompletionScripts
{
    /// <summary>Gets the shells a script can be generated for.</summary>
    public static ImmutableArray<string> ShellNames { get; } = ["bash", "zsh", "fish", "powershell"];

    /// <summary>Gets the shells whose script ships as a preview.</summary>
    /// <remarks>
    /// A preview script is produced by the same engine as the others and speaks the same protocol.
    /// Every shipped shell is exercised against its real implementation, so the list is empty; the
    /// property stays because hosts may already read it, and a future preview can be added here
    /// without changing the public surface.
    /// </remarks>
    public static ImmutableArray<string> PreviewShells { get; } = [];

    /// <summary>Gets a value indicating whether a shell's script ships as a preview.</summary>
    /// <param name="shell">A shell name.</param>
    /// <returns><see langword="true"/> when the script is one of <see cref="PreviewShells"/>.</returns>
    public static bool IsPreview(string? shell) => shell is not null && PreviewShells.Contains(shell);

    /// <summary>
    /// Gets a value indicating whether a program name can be written into a shell script.
    /// </summary>
    /// <param name="program">The name to check.</param>
    /// <returns><see langword="true"/> when <see cref="Render(string, string)"/> will accept it.</returns>
    /// <remarks>
    /// Exposed so that a host can find out at startup rather than during a keypress, which is
    /// where the failure would otherwise surface.
    /// </remarks>
    public static bool IsValidProgramName(string? program)
        => program is not null && SafeProgramName().IsMatch(program);

    /// <summary>
    /// Renders the script for a shell.
    /// </summary>
    /// <param name="shell">One of <see cref="ShellNames"/>.</param>
    /// <param name="program">The name the program is invoked by.</param>
    /// <returns>The script text.</returns>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// The shell is not one of <see cref="ShellNames"/>, or the program name is not something that
    /// can be safely written into a shell script.
    /// </exception>
    public static string Render(string shell, string program) => Render(shell, program, frontend: null);

    /// <summary>Renders a shell script that tries a completion frontend before the application.</summary>
    /// <param name="shell">One of <see cref="ShellNames"/>.</param>
    /// <param name="program">The name the application is invoked by.</param>
    /// <param name="frontend">
    /// The name of a trusted executable on PATH, or <see langword="null"/> to call the application
    /// directly.
    /// </param>
    /// <param name="cachePath">The snapshot path passed to the frontend, or <see langword="null"/>.</param>
    /// <returns>The script text.</returns>
    /// <remarks>
    /// The frontend receives <c>--app NAME [--snapshot PATH] -- LINE</c> and writes the ordinary
    /// completion protocol on success. A nonzero exit, an invalid trailer or an empty response
    /// discards its output and retries through the application.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// The shell or program name is invalid, a frontend is requested for a shell that cannot use
    /// one, or a cache path is relative or contains a control character.
    /// </exception>
    public static string Render(string shell, string program, string? frontend, string? cachePath = null)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(program);

        if (!ShellNames.Contains(shell))
        {
            throw new ArgumentException($"Unknown shell '{shell}'.", nameof(shell));
        }

        // The names are interpolated into code that four different interpreters will run, so they
        // are checked rather than escaped. Escaping correctly for all four is a harder problem than
        // refusing the handful of names that would need it.
        if (!IsValidProgramName(program))
        {
            throw new ArgumentException(
                $"'{program}' cannot be written into a shell script. A program name may contain " +
                "letters, digits, dots, dashes, and underscores, and must start with a letter or digit.",
                nameof(program));
        }

        if (frontend is not null && (!SupportsFrontend(shell) || !IsValidFrontend(program, frontend)))
        {
            throw new ArgumentException(
                "Expected a distinct executable name on PATH, other than a shell builtin.",
                nameof(frontend));
        }

        if (cachePath is not null && (frontend is null || !IsValidCachePath(cachePath)))
        {
            throw new ArgumentException(
                "Expected an absolute cache path without control characters and a frontend to receive it.",
                nameof(cachePath));
        }

        var live = shell == "powershell"
            ? $"{program} completion complete -- $text 2>$null"
            : $"{program} completion complete -- \"$line\" 2>/dev/null";
        var complete = live;

        if (frontend is not null)
        {
            var cache = cachePath is null
                ? string.Empty
                : shell switch
                {
                    "powershell" => $" --snapshot {QuotePowerShell(cachePath)}",
                    "fish" => $" --snapshot {QuoteFish(cachePath)}",
                    _ => $" --snapshot {QuoteZsh(cachePath)}",
                };

            if (shell == "powershell")
            {
                // `%COMPLETE%` is inserted after `@(&`; a script block is the one expression that
                // works there and keeps the cache call and live fallback in one command pipeline.
                var call = $"& {frontend}{cache} --app {program} -- $text";
                complete =
                    "{ $cached = @(" + call + " 2>$null); "
                    + "if ($LASTEXITCODE -eq 0 -and $cached.Count -gt 0 "
                    + "-and ($cached[-1].TrimEnd([char]13) -match '^:[0-9]+(\\t.*)?$')) { $cached } "
                    + "else { @(& " + live + ") } }";
            }
            else if (shell == "fish")
            {
                var call = $"command {frontend}{cache} --app {program} -- \"$line\"";
                complete =
                    "begin; set -l reply (" + call + " 2>/dev/null); "
                    + "if test $status -eq 0; and test (count $reply) -gt 0; "
                    + "and string match -q -r '^:[0-9]+(\\t.*)?$' -- (string replace -r '\\r$' '' -- $reply[-1]); "
                    + "for __respect_line in $reply; "
                    + "printf '%s\\n' (string replace -r '\\r$' '' -- $__respect_line); end; "
                    + $"else {live}; end; end";
            }
            else
            {
                var call = $"command {frontend}{cache} --app {program} -- \"$line\"";

                // The whole response is captured before the trailer is trusted, so a crash cannot
                // prepend half a reply to the live answer. A directive is numeric or the fallback runs.
                complete =
                    $"if reply=$({call} 2>/dev/null) && trailer=${{reply##*$'\\n'}} && trailer=${{trailer%$'\\r'}}"
                    + $" && [[ $trailer == :* ]] && directive=${{trailer#:}} && directive=${{directive%%$'\\t'*}}"
                    + $" && [[ $directive == [0-9]* && $directive != *[^0-9]* ]]; "
                    + $"then printf '%s\\n' \"$reply\"; else {live}; fi";
            }
        }
        var assembly = typeof(CompletionScripts).Assembly;

        using var stream = assembly.GetManifestResourceStream(shell)
            ?? throw new InvalidOperationException($"The '{shell}' script is missing from {assembly.GetName().Name}.");

        using var reader = new StreamReader(stream);

        return reader.ReadToEnd()
            .Replace("%COMMAND%", program, StringComparison.Ordinal)
            .Replace("%FUNCTION%", Identifier(program), StringComparison.Ordinal)
            .Replace("%COMPLETE%", complete, StringComparison.Ordinal);
    }

    internal static bool SupportsFrontend(string shell) => ShellNames.Contains(shell);

    internal static bool IsValidFrontend(string program, string frontend)
        => IsValidProgramName(frontend)
            && !ReservedShellNames.Contains(frontend)
            && !string.Equals(program, frontend, StringComparison.OrdinalIgnoreCase);

    internal static bool IsValidCachePath(string path)
        => path.Length is > 0 and <= 4096
            && Path.IsPathFullyQualified(path)
            && !path.Any(static character =>
                char.IsControl(character)
                || character is '\u2018' or '\u2019' or '\u201A' or '\u201B'
                    or '\u201C' or '\u201D' or '\u201E' or '\u201F');

    /// <summary>Gets whether a bare name resolves to an executable file on <c>PATH</c>.</summary>
    /// <param name="name">An executable name, without a directory separator.</param>
    /// <returns>Whether the shell's own <c>PATH</c> lookup would find an executable.</returns>
    /// <remarks>
    /// For checking a configured frontend when a script is installed, before every keypress pays
    /// for the lookup. The shell resolves the name again at keypress time, so this is a warning
    /// rather than a guarantee.
    /// </remarks>
    public static bool IsExecutableOnPath(string name)
    {
        if (!IsValidProgramName(name))
        {
            return false;
        }

        var path = Environment.GetEnvironmentVariable("PATH");

        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        string[] extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT;.COM")
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [""];

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (Executable(Path.Combine(directory, name)))
            {
                return true;
            }

            foreach (var extension in extensions)
            {
                if (extension.Length > 0 && Executable(Path.Combine(directory, name + extension)))
                {
                    return true;
                }
            }
        }

        return false;

        static bool Executable(string candidate)
        {
            if (!File.Exists(candidate))
            {
                return false;
            }

            if (OperatingSystem.IsWindows())
            {
                return true;
            }

            try
            {
                if ((File.GetAttributes(candidate) & FileAttributes.Directory) != 0)
                {
                    return false;
                }

                var mode = File.GetUnixFileMode(candidate);
                return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // An unreadable PATH entry is not the one the shell will use.
                return false;
            }
        }
    }

    // `command NAME` still runs shell builtins, so a frontend named `printf` would never be the
    // executable the user installed.
    private static readonly FrozenSet<string> ReservedShellNames = new[]
    {
        "alias", "bg", "bind", "break", "builtin", "caller", "case", "cd", "command", "compgen",
        "complete", "compopt", "continue", "coproc", "declare", "dirs", "disown", "do", "done",
        "echo", "elif", "else", "enable", "esac", "eval", "exec", "exit", "export", "false", "fc",
        "fg", "fi", "for", "function", "getopts", "hash", "help", "history", "if", "in", "jobs",
        "kill", "let", "local", "logout", "mapfile", "popd", "printf", "pushd", "pwd", "read",
        "readarray", "readonly", "return", "select", "set", "shift", "shopt", "source", "suspend",
        "test", "then", "time", "times", "trap", "true", "type", "typeset", "ulimit", "umask",
        "unalias", "unset", "until", "wait", "while",

        // zsh builtins. `command NAME` still reaches these, so the name is not a frontend.
        "autoload", "compdef", "compinit", "echotc", "echoti", "emulate", "float", "functions",
        "integer", "limit", "print", "rehash", "sched", "setopt", "unfunction", "unhash",
        "unlimit", "unsetopt", "vared", "whence", "where", "which", "zcompile", "zformat",
        "zle", "zmodload", "zparseopts", "zprof", "zpty", "zregexparse", "zsocket", "zstyle",
        "ztcp",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets the file a shell loads completions from.
    /// </summary>
    /// <param name="shell">One of <see cref="ShellNames"/>.</param>
    /// <param name="program">The name the program is invoked by.</param>
    /// <param name="environment">
    /// How to read environment variables, or <see langword="null"/> for the process environment.
    /// Injected so that the paths can be tested without a home directory being involved.
    /// </param>
    /// <returns>An absolute path.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="shell"/> or <paramref name="program"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="shell"/> is not a known shell.</exception>
    public static string InstallPath(string shell, string program, Func<string, string?>? environment = null)
    {
        var (root, relative) = InstallLocation(shell, program, environment);
        return Path.Combine([root, .. relative.Split('/')]);
    }

    internal static (string Root, string Relative) InstallLocation(
        string shell,
        string program,
        Func<string, string?>? environment = null)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(program);

        if (!IsValidProgramName(program))
        {
            throw new ArgumentException(
                $"'{program}' cannot be used as a completion script name. A program name may contain " +
                "letters, digits, dots, dashes, and underscores, and must start with a letter or digit.",
                nameof(program));
        }

        var read = environment ?? Environment.GetEnvironmentVariable;
        var home = read("HOME") is { Length: > 0 } unix && Path.IsPathRooted(unix)
            ? unix
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (string.IsNullOrEmpty(home) || !Path.IsPathRooted(home))
        {
            throw new InvalidOperationException(
                "Could not determine a rooted home directory for completion installation.");
        }

        // Per-user directories throughout: a CLI installing into /usr/share would need
        // privileges it should not ask for, and would leave a file behind that no uninstall
        // of the program knows about.
        var data = Directory(read("XDG_DATA_HOME"), home, ".local", "share");
        var config = Directory(read("XDG_CONFIG_HOME"), home, ".config");

        return shell switch
        {
            "bash" => (data, "bash-completion/completions/" + program),
            "zsh" => (data, "zsh/site-functions/_" + program),
            "fish" => (config, "fish/completions/" + program + ".fish"),
            "powershell" => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? (home, "Documents/PowerShell/Completions/" + program + ".ps1")
                : (config, "powershell/completions/" + program + ".ps1"),
            _ => throw new ArgumentException($"Unknown shell '{shell}'.", nameof(shell)),
        };

        static string Directory(string? xdg, string home, params string[] fallback)
            => xdg is { Length: > 0 } value && Path.IsPathRooted(value)
                ? value
                : Path.Combine([home, .. fallback]);
    }

    /// <summary>
    /// Gets what still has to be done by hand after the file is written, or
    /// <see langword="null"/> when the shell will find it unaided.
    /// </summary>
    /// <param name="shell">One of <see cref="ShellNames"/>.</param>
    /// <param name="path">The path the script was written to.</param>
    /// <returns>A line to show the user, or <see langword="null"/>.</returns>
    /// <remarks>
    /// bash and fish scan their completion directories; zsh scans only what is on <c>fpath</c>,
    /// and PowerShell scans nothing at all. Saying so is better than writing a file that silently
    /// does nothing, which is the failure people spend an afternoon on.
    /// </remarks>
    public static string? PostInstallNote(string shell, string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        // The note is read by a POSIX-oriented shell even when the launcher runs on Windows, so
        // the directory keeps forward slashes instead of taking the host's separator.
        var normalized = path.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        var directory = slash > 0 ? normalized[..slash] : normalized;

        return shell switch
        {
            "zsh" => $"Add to ~/.zshrc, before compinit: fpath=({QuoteZsh(directory)} $fpath)",
            "powershell" => $"Add to your PowerShell profile: . {QuotePowerShell(path)}",
            _ => null,
        };
    }

    private static string QuoteZsh(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string QuoteFish(string text)
        => "'" + text.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("'", "\\'", StringComparison.Ordinal) + "'";

    private static string QuotePowerShell(string text) => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>Turns a program name into something all four shells accept as an identifier.</summary>
    private static string Identifier(string program)
    {
        var characters = program.ToCharArray();

        for (var i = 0; i < characters.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(characters[i]))
            {
                characters[i] = '_';
            }
        }

        return new string(characters);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeProgramName();
}
