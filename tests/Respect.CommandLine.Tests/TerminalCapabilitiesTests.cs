using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers the pure overload of <see cref="TerminalCapabilities.Detect(Func{string,string?},bool,System.Nullable{int})"/>:
/// how colour and width are decided from explicit inputs, never touching the real console or
/// environment.
/// </summary>
/// <remarks>
/// <para>
/// The rules under test are the no-color.org and terminfo conventions: <c>NO_COLOR</c> set to
/// anything non-empty, or <c>TERM=dumb</c>, disables colour unconditionally;
/// <c>CLICOLOR_FORCE</c> (non-empty and not <c>0</c>) enables colour even into a redirect; and
/// with nothing forcing either way, colour follows interactivity. Width comes from <c>COLUMNS</c>
/// first, then the supplied window width, then <see cref="TerminalCapabilities.DefaultWidth"/>.
/// </para>
/// </remarks>
public sealed class TerminalCapabilitiesTests
{
    // ---- Colour ----------------------------------------------------------------------------

    [Fact]
    public void ANonEmptyNoColorDisablesColour()
    {
        var capabilities = Detect(false, env: ("NO_COLOR", "1"));

        Assert.False(capabilities.SupportsColor);
        Assert.True(capabilities.IsInteractive);
    }

    [Fact]
    public void AnEmptyNoColorLeavesColourAlone()
    {
        // NO_COLOR= means "unset", in the same spirit as an emptied environment fallback elsewhere
        // in the framework: only a non-empty value signals intent.
        Assert.True(Detect(false, env: ("NO_COLOR", "")).SupportsColor);
    }

    [Fact]
    public void ADumbTermDisablesColour()
    {
        Assert.False(Detect(false, env: ("TERM", "dumb")).SupportsColor);
    }

    [Fact]
    public void ClicolorForceEnablesColourEvenWhenRedirected()
    {
        // The escape hatch for a CI log viewer that does render ANSI: the stream is not
        // interactive, but the consumer asked.
        var capabilities = Detect(true, env: ("CLICOLOR_FORCE", "1"));

        Assert.True(capabilities.SupportsColor);
        Assert.False(capabilities.IsInteractive);
    }

    [Fact]
    public void ClicolorForceOfZeroDoesNotForceColour()
    {
        Assert.False(Detect(true, env: ("CLICOLOR_FORCE", "0")).SupportsColor);
    }

    [Fact]
    public void AnInteractiveStreamWithNoForcingGetsColour()
    {
        Assert.True(Detect(false).SupportsColor);
    }

    [Fact]
    public void ARedirectedStreamWithNoForcingGetsNoColour()
    {
        Assert.False(Detect(true).SupportsColor);
    }

    // ---- Width -----------------------------------------------------------------------------

    [Fact]
    public void ColumnsBeatsTheWindowWidth()
    {
        // A user who exports COLUMNS is overriding on purpose; the window is merely observed.
        Assert.Equal(100, Detect(false, 60, ("COLUMNS", "100")).Width);
    }

    [Fact]
    public void TheWindowWidthIsUsedWhenColumnsIsAbsent()
    {
        Assert.Equal(60, Detect(false, 60).Width);
    }

    [Fact]
    public void DefaultWidthIsUsedWhenNothingIsKnown()
    {
        Assert.Equal(TerminalCapabilities.DefaultWidth, Detect(false).Width);
        Assert.Equal(80, Detect(false).Width);
    }

    [Fact]
    public void JunkOrNonPositiveColumnsFallsThrough()
    {
        // "abc" does not parse; "0" and "-5" parse but are not usable widths.
        Assert.Equal(60, Detect(false, 60, ("COLUMNS", "abc")).Width);
        Assert.Equal(60, Detect(false, 60, ("COLUMNS", "0")).Width);
        Assert.Equal(60, Detect(false, 60, ("COLUMNS", "-5")).Width);
    }

    // ---- The record itself ----------------------------------------------------------------

    [Fact]
    public void WidthInitClampsANonPositiveValue()
    {
        // A zero-width terminal is a detection failure, not a request to render nothing.
        Assert.Equal(80, new TerminalCapabilities { Width = 0 }.Width);
        Assert.Equal(80, new TerminalCapabilities { Width = -3 }.Width);
        Assert.Equal(50, new TerminalCapabilities { Width = 50 }.Width);
    }

    [Fact]
    public void PlainHasNoColourAndDefaultWidth()
    {
        Assert.False(TerminalCapabilities.Plain.SupportsColor);
        Assert.False(TerminalCapabilities.Plain.IsInteractive);
        Assert.Equal(80, TerminalCapabilities.Plain.Width);
    }

    // ---- Fixtures --------------------------------------------------------------------------

    private static TerminalCapabilities Detect(
        bool redirected,
        int? windowWidth = null,
        params (string Name, string? Value)[] env)
    {
        var map = env.ToDictionary(entry => entry.Name, entry => entry.Value, StringComparer.Ordinal);
        return TerminalCapabilities.Detect(
            name => map.TryGetValue(name, out var value) ? value : null,
            redirected,
            windowWidth);
    }
}
