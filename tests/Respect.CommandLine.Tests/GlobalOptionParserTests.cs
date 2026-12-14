using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers the pre-routing scan used for options a host must read before it can compose a
/// catalog. The scanner shares the application parser's resolution and value rules.
/// </summary>
public sealed class GlobalOptionParserTests
{
    private static readonly ParserOptions Parser = ParserOptions.Default with
    {
        GlobalOptions =
        [
            new OptionDescriptor
            {
                Name = "root",
                Arity = Arity.ExactlyOne,
                ValueType = ValueTypeRef.String,
                Summary = "Root directory.",
            },
            new OptionDescriptor
            {
                Name = "profile",
                Arity = Arity.ExactlyOne,
                ValueType = ValueTypeRef.String,
                Summary = "Profile directory.",
            },
            new OptionDescriptor { Name = "verbose", Short = 'v', Summary = "Verbose." },
        ],
    };

    [Fact]
    public void ReadsGlobalOptionsBeforeAndAfterOperandsAndKeepsTheRest()
    {
        var result = GlobalOptionParser.Parse(
            ["--root", "data", "status", "--profile=dev", "-v", "--unknown", "x"],
            Parser);

        Assert.False(result.HasErrors);
        Assert.Empty(result.Diagnostics);
        Assert.Equal("data", Assert.Single(result.Options, option => option.Name == "root").Values.Single().Text);
        Assert.Equal("dev", Assert.Single(result.Options, option => option.Name == "profile").Values.Single().Text);
        Assert.Equal(1, Assert.Single(result.Options, option => option.Name == "verbose").Count);
        Assert.Equal(["status", "--unknown", "x"], result.Remaining.Select(token => token.Text));
        Assert.Equal([2, 5, 6], result.Remaining.Select(token => token.Index));
    }

    [Fact]
    public void StopsAtTheTerminatorAndLeavesTheTailVerbatim()
    {
        var result = GlobalOptionParser.Parse(
            ["status", "--", "--root", "data"],
            Parser);

        Assert.False(result.HasErrors);
        Assert.Empty(result.Options);
        Assert.Equal(["status", "--", "--root", "data"], result.Remaining.Select(token => token.Text));
    }

    [Fact]
    public void ReportsMalformedGlobalOptionsWithoutReportingUnknownCommandOptions()
    {
        var missing = GlobalOptionParser.Parse(["--root"], Parser);

        Assert.True(missing.HasErrors);
        Assert.Contains(missing.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.MissingOptionValue);
        Assert.Contains(missing.Options, option => option.Name == "root" && option.Count == 1);
        Assert.Empty(missing.Remaining);

        var unknown = GlobalOptionParser.Parse(["--program-specific", "value", "--profile", "dev"], Parser);

        Assert.False(unknown.HasErrors);
        Assert.Empty(unknown.Diagnostics);
        Assert.Equal("dev", Assert.Single(unknown.Options).Values.Single().Text);
        Assert.Equal(["--program-specific", "value"], unknown.Remaining.Select(token => token.Text));
    }

    [Fact]
    public void UsesTheHostsAbbreviationPolicy()
    {
        var abbreviated = GlobalOptionParser.Parse(["--ro", "data"], Parser);
        Assert.Equal("root", Assert.Single(abbreviated.Options).Name);

        var strict = GlobalOptionParser.Parse(
            ["--ro", "data"],
            Parser with { AllowAbbreviations = false });

        Assert.Empty(strict.Options);
        Assert.False(strict.HasErrors);
        Assert.Equal(["--ro", "data"], strict.Remaining.Select(token => token.Text));
    }

    [Fact]
    public void StrictRepeatsReportsTheSecondGlobalOccurrence()
    {
        var result = GlobalOptionParser.Parse(
            ["--root", "one", "--root", "two"],
            Parser with { StrictRepeats = true });

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.RepeatedOption);
        Assert.Equal(2, Assert.Single(result.Options).Count);
    }
}
