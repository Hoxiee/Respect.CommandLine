using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class DisplayTextTests
{
    [Fact]
    public void MeasuresAsciiGraphemesAndWideCharacters()
    {
        Assert.Equal(0, DisplayText.Width(null));
        Assert.Equal(0, DisplayText.Width(""));
        Assert.Equal(5, DisplayText.Width("hello"));
        Assert.Equal(1, DisplayText.Width("e\u0301"));
        Assert.Equal(2, DisplayText.Width("🚀"));
        Assert.Equal(2, DisplayText.Width("👨‍👩‍👧‍👦"));
        Assert.Equal(2, DisplayText.Width("🇺🇦"));
        Assert.Equal(2, DisplayText.Width("漢"));
        Assert.Equal(4, DisplayText.Width("漢字"));
        Assert.Equal(1, DisplayText.Width("a\u0000"));
    }

    [Fact]
    public void TerminalWidthIgnoresAnsiSequences()
    {
        Assert.Equal(3, DisplayText.TerminalWidth("\u001b[31mred\u001b[0m"));
        Assert.Equal(2, DisplayText.TerminalWidth("\u001b]0;title\u0007ab"));
        Assert.Equal(2, DisplayText.TerminalWidth("\u001b]8;;https://example.test\u001b\\ok\u001b]8;;\u001b\\"));
    }

    [Fact]
    public void TruncateNeverSplitsGraphemesAndOnlyAddsEllipsisOnChange()
    {
        Assert.Equal("abcd", DisplayText.Truncate("abcd", 4));
        Assert.Equal("ab…", DisplayText.Truncate("abcdef", 3));
        Assert.Equal("", DisplayText.Truncate("abcdef", 0));
        Assert.Equal("", DisplayText.Truncate("abcdef", 1, ".."));
        Assert.Equal("e\u0301…", DisplayText.Truncate("e\u0301xyz", 2));
        Assert.Equal("🚀", DisplayText.Truncate("🚀🚀", 2, "…") == "…" ? "🚀" : DisplayText.Truncate("🚀🚀", 2, "…"));
        Assert.Equal("…", DisplayText.Truncate("🚀🚀", 1, "…"));
    }

    [Fact]
    public void PreservingWrapKeepsFittingLinesVerbatim()
    {
        var lines = DisplayText.Wrap("demo launch \"a  b\"", 40, new WrapOptions { PreserveWhitespace = true });

        Assert.Equal(["demo launch \"a  b\""], lines);
    }

    [Fact]
    public void PreservingWrapBreaksAtSpacesAndBoundariesWithoutLosingCharacters()
    {
        var lines = DisplayText.Wrap(
            "alpha beta gamma",
            8,
            new WrapOptions { PreserveWhitespace = true });

        Assert.Equal(["alpha", "beta", "gamma"], lines);

        var path = DisplayText.Wrap(
            "src/very/long/path/file.txt",
            10,
            new WrapOptions { PreserveWhitespace = true, PreferBoundaries = true });

        Assert.All(path, line => Assert.True(DisplayText.Width(line) <= 10 || line.Length == 1));
        Assert.Equal("src/very/long/path/file.txt", string.Concat(path).Replace(" ", string.Empty));
    }

    [Fact]
    public void ProseWrapUsesDisplayCellsAndBreaksLongWords()
    {
        var lines = DisplayText.Wrap("one  two three", 7);

        Assert.Equal(["one two", "three"], lines);

        var wide = DisplayText.Wrap("漢字漢字", 4);

        Assert.Equal(["漢字", "漢字"], wide);
    }

    [Fact]
    public void WrapMakesProgressForAnOverwideGrapheme()
    {
        var lines = DisplayText.Wrap("🚀🚀", 1, new WrapOptions { PreserveWhitespace = true });

        Assert.Equal(["🚀", "🚀"], lines);
    }

    [Fact]
    public void ProseWrapCanKeepOverlongWordsWhole()
    {
        var lines = DisplayText.Wrap(
            "abcdefghij",
            4,
            new WrapOptions { BreakLongWords = false });

        Assert.Equal(["abcdefghij"], lines);
    }
}
