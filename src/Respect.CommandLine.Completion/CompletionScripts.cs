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
    /// What separates it is evidence: bash and zsh have been driven by hand and are covered by
    /// tests that run the shell, and these two have not been. Expect them to become ordinary once
    /// CI runs on a machine with the shell installed, not to be redesigned.
    /// </remarks>
    public static ImmutableArray<string> PreviewShells { get; } = ["fish", "powershell"];

    /// <summary>Gets a value indicating whether a shell's script ships as a preview.</summary>
    /// <param name="shell">A shell name.</param>
    /// <returns><see langword="true"/> when the script is one of <see cref="PreviewShells"/>.</returns>
    public static bool IsPreview(string? shell) => shell is not null && PreviewShells.Contains(shell);

    /// <summary>
    /// Gets a value indicating whether a program name can be written into a shell script.
    /// </summary>
    /// <param name="program">The name to check.</param>
    /// <returns><see langword="true"/> when <see cref="Render"/> will accept it.</returns>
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
    public static string Render(string shell, string program)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(program);

        if (!ShellNames.Contains(shell))
        {
            throw new ArgumentException($"Unknown shell '{shell}'.", nameof(shell));
        }

        // The name is interpolated into code that four different interpreters will run, so it is
        // checked rather than escaped. Escaping correctly for all four is a harder problem than
        // refusing the handful of names that would need it.
        if (!IsValidProgramName(program))
        {
            throw new ArgumentException(
                $"'{program}' cannot be written into a shell script. A program name may contain " +
                "letters, digits, dots, dashes, and underscores, and must start with a letter or digit.",
                nameof(program));
        }

        var assembly = typeof(CompletionScripts).Assembly;

        using var stream = assembly.GetManifestResourceStream(shell)
            ?? throw new InvalidOperationException($"The '{shell}' script is missing from {assembly.GetName().Name}.");

        using var reader = new StreamReader(stream);

        return reader.ReadToEnd()
            .Replace("%COMMAND%", program, StringComparison.Ordinal)
            .Replace("%FUNCTION%", Identifier(program), StringComparison.Ordinal);
    }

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
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(program);

        var read = environment ?? Environment.GetEnvironmentVariable;
        var home = read("HOME") is { Length: > 0 } unix
            ? unix
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // Per-user directories throughout: a CLI installing into /usr/share would need
        // privileges it should not ask for, and would leave a file behind that no uninstall
        // of the program knows about.
        var data = Directory(read("XDG_DATA_HOME"), home, ".local", "share");
        var config = Directory(read("XDG_CONFIG_HOME"), home, ".config");

        return shell switch
        {
            "bash" => Path.Combine(data, "bash-completion", "completions", program),
            "zsh" => Path.Combine(data, "zsh", "site-functions", "_" + program),
            "fish" => Path.Combine(config, "fish", "completions", program + ".fish"),
            "powershell" => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? Path.Combine(home, "Documents", "PowerShell", "Completions", program + ".ps1")
                : Path.Combine(config, "powershell", "completions", program + ".ps1"),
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

        var directory = Path.GetDirectoryName(path) ?? path;

        return shell switch
        {
            "zsh" => $"Add to ~/.zshrc, before compinit: fpath=({QuoteZsh(directory)} $fpath)",
            "powershell" => $"Add to your PowerShell profile: . {QuotePowerShell(path)}",
            _ => null,
        };
    }

    private static string QuoteZsh(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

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

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeProgramName();
}
