using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Resolves the host's help policy against a run's width and colour capability, per
/// <see cref="HelpOptions.Resolve"/>.
/// </summary>
public sealed class HelpOptionsTests
{
    [Fact]
    public void AutoFollowsTheRunsColourCapability()
    {
        Assert.Same(HelpTheme.Default, HelpOptions.Default.Resolve(80, supportsColor: true).Theme);
        Assert.Same(HelpTheme.None, HelpOptions.Default.Resolve(80, supportsColor: false).Theme);
    }

    [Fact]
    public void AlwaysColoursEvenWhenTheRunCannot()
    {
        var options = HelpOptions.Default with { ColorMode = HelpColorMode.Always };

        Assert.Same(HelpTheme.Default, options.Resolve(80, supportsColor: false).Theme);
    }

    [Fact]
    public void NeverStaysColourlessEvenWhenTheRunCan()
    {
        var options = HelpOptions.Default with { ColorMode = HelpColorMode.Never };

        Assert.Same(HelpTheme.None, options.Resolve(80, supportsColor: true).Theme);
    }

    [Fact]
    public void ResolveCarriesTheWidthAndTheHiddenSectionsThrough()
    {
        var options = HelpOptions.Default with
        {
            HiddenSections = [HelpSectionId.ExitStatus, HelpSectionId.SeeAlso],
        };

        var resolved = options.Resolve(48, supportsColor: false);

        Assert.Equal(48, resolved.Layout.Width);
        Assert.Equal(options.HiddenSections, resolved.HiddenSections);
    }

    [Fact]
    public void TheCompactPresetHidesTheReferenceSections()
    {
        Assert.Contains(HelpSectionId.ExitStatus, HelpOptions.Compact.HiddenSections);
        Assert.Contains(HelpSectionId.Environment, HelpOptions.Compact.HiddenSections);
        Assert.Contains(HelpSectionId.SeeAlso, HelpOptions.Compact.HiddenSections);
        Assert.Empty(HelpOptions.Default.HiddenSections);
    }
}
