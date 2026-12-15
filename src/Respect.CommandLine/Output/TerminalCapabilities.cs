using System.Globalization;

namespace Respect.CommandLine;

/// <summary>
/// What the terminal on the other end of standard output can do.
/// </summary>
/// <remarks>
/// <para>
/// A record rather than a set of static lookups, so that everything downstream of it — help
/// width, colour, whether to draw progress — is a function of a value a test can construct.
/// <see cref="Detect()"/> is the single impure edge, named as such, in the same spirit as
/// <c>BindingOptions.EnvironmentVariableReader</c>.
/// </para>
/// </remarks>
public sealed record TerminalCapabilities
{
    /// <summary>The width assumed when nothing better is known.</summary>
    public const int DefaultWidth = 80;

    private int _width = DefaultWidth;

    /// <summary>
    /// Gets the usable width in columns. A non-positive value is replaced by
    /// <see cref="DefaultWidth"/>: a zero-width terminal is a detection failure, not a request
    /// to render nothing.
    /// </summary>
    public int Width
    {
        get => _width;
        init => _width = value <= 0 ? DefaultWidth : value;
    }

    /// <summary>Gets a value indicating whether ANSI styling may be emitted.</summary>
    public bool SupportsColor { get; init; }

    /// <summary>
    /// Gets a value indicating whether output is going to a terminal a person is watching.
    /// </summary>
    /// <remarks>
    /// The signal for whether progress, spinners, and prompts are appropriate. It is not the
    /// same question as <see cref="SupportsColor"/>, which a caller can force either way.
    /// </remarks>
    public bool IsInteractive { get; init; }

    /// <summary>
    /// Gets capabilities describing a plain 80-column pipe: no colour, not interactive.
    /// </summary>
    /// <remarks>The right default for tests, and for a host that renders into a buffer.</remarks>
    public static TerminalCapabilities Plain { get; } = new();

    /// <summary>
    /// Detects the capabilities of the current process's standard output.
    /// </summary>
    /// <returns>The detected capabilities.</returns>
    /// <remarks>
    /// The only member here that touches the environment. It never throws: a console that
    /// refuses to report its width yields <see cref="DefaultWidth"/>.
    /// </remarks>
    public static TerminalCapabilities Detect() => Detect(Environment.GetEnvironmentVariable);

    /// <summary>
    /// Detects capabilities while reading environment variables through the host's reader.
    /// </summary>
    /// <remarks>
    /// A host that injects an environment reader is isolating itself from the process
    /// environment everywhere else; colour and width decisions must come from the same view, not
    /// from ambient <c>NO_COLOR</c>/<c>CLICOLOR_FORCE</c>/<c>COLUMNS</c>.
    /// </remarks>
    internal static TerminalCapabilities Detect(Func<string, string?> environmentVariableReader)
    {
        ArgumentNullException.ThrowIfNull(environmentVariableReader);

        int? windowWidth = null;
        var redirected = true;

        try
        {
            redirected = Console.IsOutputRedirected;

            if (!redirected)
            {
                windowWidth = Console.WindowWidth;
            }
        }
        catch (IOException)
        {
            // No console attached. Detection failing is not an error worth surfacing.
        }
        catch (PlatformNotSupportedException)
        {
            // Likewise.
        }

        try
        {
            return Detect(environmentVariableReader, redirected, windowWidth);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A host-injected reader is an external callback. Falling back to a plain, uncoloured
            // terminal keeps a failing environment lookup from taking down the whole run.
            return new TerminalCapabilities
            {
                Width = windowWidth ?? DefaultWidth,
                SupportsColor = false,
                IsInteractive = !redirected,
            };
        }
    }

    /// <summary>
    /// Detects capabilities from explicitly supplied inputs.
    /// </summary>
    /// <param name="environmentVariableReader">Reads an environment variable by name.</param>
    /// <param name="isOutputRedirected">Whether standard output is redirected.</param>
    /// <param name="windowWidth">The console window width, when one is known.</param>
    /// <returns>The capabilities implied by those inputs.</returns>
    /// <remarks>
    /// <para>The rules, in order:</para>
    /// <list type="bullet">
    /// <item><description>
    /// <c>NO_COLOR</c> set to anything non-empty disables colour unconditionally
    /// (no-color.org), as does <c>TERM=dumb</c>.
    /// </description></item>
    /// <item><description>
    /// <c>CLICOLOR_FORCE</c> non-empty and not <c>0</c> enables colour even when redirected —
    /// the escape hatch for a CI log viewer that does render ANSI.
    /// </description></item>
    /// <item><description>
    /// Otherwise colour follows interactivity: a redirected stream gets none, because the most
    /// common consumer of a redirected stream is another program.
    /// </description></item>
    /// <item><description>
    /// Width comes from <c>COLUMNS</c> when it parses to a positive number, then from
    /// <paramref name="windowWidth"/>, then <see cref="DefaultWidth"/>. <c>COLUMNS</c> wins
    /// because a user who exports it is overriding on purpose.
    /// </description></item>
    /// </list>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="environmentVariableReader"/> is <see langword="null"/>.</exception>
    public static TerminalCapabilities Detect(
        Func<string, string?> environmentVariableReader,
        bool isOutputRedirected,
        int? windowWidth = null)
    {
        ArgumentNullException.ThrowIfNull(environmentVariableReader);

        var noColor = !string.IsNullOrEmpty(environmentVariableReader("NO_COLOR"));
        var dumb = string.Equals(environmentVariableReader("TERM"), "dumb", StringComparison.OrdinalIgnoreCase);
        var force = environmentVariableReader("CLICOLOR_FORCE");
        var forced = !string.IsNullOrEmpty(force) && force != "0";
        var interactive = !isOutputRedirected;

        var columns = environmentVariableReader("COLUMNS");
        var width = int.TryParse(columns, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : windowWidth ?? DefaultWidth;

        return new TerminalCapabilities
        {
            Width = width,
            SupportsColor = !noColor && !dumb && (forced || interactive),
            IsInteractive = interactive,
        };
    }
}
