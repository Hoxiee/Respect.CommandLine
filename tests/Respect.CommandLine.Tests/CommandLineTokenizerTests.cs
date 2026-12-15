using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class CommandLineTokenizerTests
{
    [Fact]
    public void EmptyLinesAndWhitespaceProduceNoArguments()
    {
        Assert.Empty(CommandLineTokenizer.Tokenize("").Tokens);
        Assert.Empty(CommandLineTokenizer.Tokenize(" \t\r\n ").Tokens);
    }

    [Fact]
    public void QuotesWhitespaceAndEscapesSplitLikeAPortableShell()
    {
        Assert.Equal(
            ["a", "b c", "d", "--opt=a b", "x y", "", "ab cd"],
            CommandLineTokenizer.Split("""a "b c" 'd' --opt="a b" "x y" "" a"b c"d"""));

        Assert.Equal(
            ["--opt=hello world", "C:\\temp\\file", @"a\b", "a b", "a\"b", @"a\b"],
            CommandLineTokenizer.Split(
                "--opt=\"hello world\" C:\\temp\\file a\\\\b a\\ b \"a\\\"b\" \"a\\\\b\""));
    }

    [Fact]
    public void QuotesDoNotExpandVariablesOrGlobs()
    {
        // The command line is data, not a script: `$HOME`, backticks and `*` survive verbatim.
        Assert.Equal(
            ["$HOME", "*.cs", "`echo hi`", "a|b", "a>b"],
            CommandLineTokenizer.Split("$HOME '*.cs' '`echo hi`' a|b a>b"));
    }

    [Fact]
    public void CommentsAreNotSpecialInAPlainCommandLine()
    {
        Assert.Equal(["#", "not-a-comment"], CommandLineTokenizer.Split("# not-a-comment"));
    }

    [Fact]
    public void LineContinuationsJoinTheFollowingText()
    {
        Assert.Equal(["ab"], CommandLineTokenizer.Split("a\\\nb"));
        Assert.Equal(["ab"], CommandLineTokenizer.Split("a\\\r\nb"));
        Assert.Equal(["ab"], CommandLineTokenizer.Split("\"a\\\nb\""));
    }

    [Fact]
    public void QuotesCanStartInTheMiddleOfATokenAndPreserveEmptyArguments()
    {
        Assert.Equal(["a", "", "b"], CommandLineTokenizer.Split("""a "" b"""));
        Assert.Equal(["a", "b c"], CommandLineTokenizer.Split("a \"b c\""));
        Assert.Equal(["ab cd"], CommandLineTokenizer.Split("a\"b c\"d"));
    }

    [Fact]
    public void UnterminatedQuotesReportRcl1018WithoutThrowing()
    {
        var result = CommandLineTokenizer.Tokenize("one\n\"two");

        Assert.True(result.HasErrors);
        Assert.Equal(["one"], result.Tokens);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.MalformedCommandLine, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("line 2", diagnostic.Message, StringComparison.Ordinal);

        Assert.Throws<FormatException>(() => CommandLineTokenizer.Split("'open"));
    }

    [Fact]
    public void SingleQuotesKeepBackslashesLiteral()
    {
        Assert.Equal(@"a\b", CommandLineTokenizer.Split("'a\\b'").Single());
    }

    [Fact]
    public void OversizedCommandLinesReportRcl1018()
    {
        var result = CommandLineTokenizer.Tokenize(new string('a', 4 * 1024 * 1024 + 1));

        Assert.Empty(result.Tokens);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.MalformedCommandLine, diagnostic.Code);
        Assert.Contains("limit", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NullInputIsRejected()
    {
        Assert.Throws<ArgumentNullException>(() => CommandLineTokenizer.Tokenize(null!));
        Assert.Throws<ArgumentNullException>(() => CommandLineTokenizer.Split(null!));
    }
}
