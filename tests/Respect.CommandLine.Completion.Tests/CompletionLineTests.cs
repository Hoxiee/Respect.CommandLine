using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers how a raw command line is cut into words.
/// </summary>
/// <remarks>
/// The line arrives raw rather than pre-split because bash splits on <c>COMP_WORDBREAKS</c>, which
/// contains <c>=</c> and <c>:</c> by default and would turn <c>--output=dir</c> into three words
/// and <c>host:port</c> into three more. Doing the splitting here is what makes all four shells
/// agree about what the user typed.
/// </remarks>
public sealed class CompletionLineTests
{
    [Fact]
    public void WordsAreSeparatedByWhitespace()
    {
        Assert.Equal(["app", "build", "wasm"], CompletionLine.Split("app build wasm").Words);
    }

    [Fact]
    public void RunsOfWhitespaceAreOneSeparator()
    {
        Assert.Equal(["app", "build"], CompletionLine.Split("app   \t build").Words);
    }

    [Fact]
    public void ATrailingSpaceLeavesAnEmptyWordUnderTheCursor()
    {
        // The empty word is what "the cursor is after a space" looks like, and it is a meaningful
        // state rather than a blank to be trimmed away: it is the difference between completing
        // `build' and completing what comes after it.
        Assert.Equal(["app", "build", ""], CompletionLine.Split("app build ").Words);
    }

    [Fact]
    public void AnEmptyLineIsOneEmptyWord()
    {
        Assert.Equal([""], CompletionLine.Split("").Words);
    }

    [Fact]
    public void AnAttachedValueStaysOneWord()
    {
        // This is the case bash gets wrong on its own.
        Assert.Equal(["app", "--output=dir"], CompletionLine.Split("app --output=dir").Words);
        Assert.Equal(["app", "host:port"], CompletionLine.Split("app host:port").Words);
    }

    [Fact]
    public void SingleQuotesAreLiteral()
    {
        Assert.Equal(["app", "two words"], CompletionLine.Split("app 'two words'").Words);
        Assert.Equal(["app", @"a\b"], CompletionLine.Split(@"app 'a\b'").Words);
    }

    [Fact]
    public void DoubleQuotesHonourBackslashEscapes()
    {
        Assert.Equal(["app", "two words"], CompletionLine.Split(@"app ""two words""").Words);
        Assert.Equal(["app", @"a""b"], CompletionLine.Split(@"app ""a\""b""").Words);
    }

    [Fact]
    public void ABackslashOutsideQuotesEscapesTheNextCharacter()
    {
        Assert.Equal(["app", "two words"], CompletionLine.Split(@"app two\ words").Words);
    }

    [Fact]
    public void AnUnterminatedQuoteIsReportedRatherThanRefused()
    {
        // A quote the user has not closed yet is the normal state of a line being typed, not an
        // error: the shell is asking what goes inside it.
        var line = CompletionLine.Split("app 'half");

        Assert.Equal(["app", "half"], line.Words);
        Assert.True(line.IsQuoted);
        Assert.Equal('\'', line.QuoteCharacter);
    }

    [Fact]
    public void AClosedQuoteLeavesNothingOpen()
    {
        Assert.False(CompletionLine.Split("app 'whole'").IsQuoted);
    }

    [Fact]
    public void ThePositionCutsTheLine()
    {
        Assert.Equal(["app", "bu"], CompletionLine.Split("app build wasm", 6).Words);
    }

    [Fact]
    public void APositionOutsideTheLineIsClamped()
    {
        Assert.Equal(["app"], CompletionLine.Split("app", 99).Words);
        Assert.Equal([""], CompletionLine.Split("app", -1).Words);
    }

    [Fact]
    public void ThePositionDefaultsToTheEnd()
    {
        Assert.Equal(CompletionLine.Split("app build").Words, CompletionLine.Split("app build", null).Words);
    }
}
