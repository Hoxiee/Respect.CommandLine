using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers the line format a shell reads.
/// </summary>
/// <remarks>
/// The format is dull on purpose: four shells in four languages have to read it, and none of them
/// can parse JSON unaided. The reader here exists so that the tests and a .NET client can
/// round-trip without a second implementation of the format to disagree with.
/// </remarks>
public sealed class CompletionProtocolTests
{
    [Fact]
    public void EachCandidateIsAValueATabAndADescription()
    {
        var text = CompletionProtocol.Write(new CompletionResult
        {
            Items = [CompletionItem.For("add", "Add an account"), CompletionItem.For("list")],
        });

        Assert.Equal("add\tAdd an account\nlist\n:8\n", text);
    }

    [Fact]
    public void TheTrailerCarriesTheDirectives()
    {
        var text = CompletionProtocol.Write(new CompletionResult
        {
            Directives = CompletionDirectives.Files | CompletionDirectives.KeepOrder,
        });

        Assert.Equal(":9\n", text);
    }

    [Fact]
    public void TheTrailerCarriesTheFilePattern()
    {
        var text = CompletionProtocol.Write(new CompletionResult
        {
            Directives = CompletionDirectives.Files,
            FilePattern = "*.csproj",
        });

        Assert.Equal(":1\t*.csproj\n", text);
    }

    [Fact]
    public void TheTrailerCarriesTheInsertionPrefix()
    {
        var text = CompletionProtocol.Write(new CompletionResult
        {
            Directives = CompletionDirectives.Files,
            InsertionPrefix = "-o",
        });

        Assert.Equal(":1\t\t-o\n", text);
    }

    [Fact]
    public void TheInsertionPrefixRoundTrips()
    {
        var original = new CompletionResult
        {
            Directives = CompletionDirectives.Files,
            FilePattern = "*.cs",
            InsertionPrefix = "--output=",
        };

        var round = CompletionProtocol.Read(CompletionProtocol.Write(original));

        Assert.Equal(original.InsertionPrefix, round.InsertionPrefix);
        Assert.Equal(original.FilePattern, round.FilePattern);
    }

    [Fact]
    public void ACandidateBeginningWithAColonIsNotATrailer()
    {
        var result = CompletionProtocol.Read(":branch\n:8\n");

        Assert.Equal(":branch", Assert.Single(result.Items).Value);
    }

    [Fact]
    public void TabsAndNewlinesInProseAreFoldedToSpaces()
    {
        // A summary is prose written by whoever declared the command, and prose occasionally
        // contains a newline. Refusing to complete because of it would punish the user for the
        // author's formatting.
        var text = CompletionProtocol.Write(new CompletionResult
        {
            Items = [CompletionItem.For("add", "Two\nlines\tand a tab")],
        });

        Assert.Equal("add\tTwo lines and a tab\n:8\n", text);
    }

    [Fact]
    public void ControlCharactersInCandidatesSummariesAndPatternsAreFoldedToSpaces()
    {
        var text = CompletionProtocol.Write(new CompletionResult
        {
            Items = [CompletionItem.For("a\u001b[31m", "s\u0007")],
            Directives = CompletionDirectives.Files,
            FilePattern = "*.\u2028cs",
        });

        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain('\u0007', text);
        Assert.DoesNotContain('\u2028', text);
        Assert.Equal("a [31m\ts \n:1\t*. cs\n", text);
    }

    [Fact]
    public void ACandidateThatInsertsNothingIsLeftOut()
    {
        var text = CompletionProtocol.Write(new CompletionResult
        {
            Items = [CompletionItem.For(""), CompletionItem.For("add")],
        });

        Assert.Equal("add\n:8\n", text);
    }

    [Fact]
    public void WhatWasWrittenReadsBack()
    {
        var original = new CompletionResult
        {
            Items = [CompletionItem.For("add", "Add an account"), CompletionItem.For("list")],
            Directives = CompletionDirectives.KeepOrder | CompletionDirectives.NoSpace,
            FilePattern = "*.cs",
        };

        var round = CompletionProtocol.Read(CompletionProtocol.Write(original));

        Assert.Equal(original.Items.Select(item => item.Value), round.Items.Select(item => item.Value));
        Assert.Equal(original.Items.Select(item => item.Summary), round.Items.Select(item => item.Summary));
        Assert.Equal(original.Directives, round.Directives);
        Assert.Equal(original.FilePattern, round.FilePattern);
    }

    [Fact]
    public void AMissingTrailerReadsAsAnError()
    {
        // Half a list is not a list. Without the trailer the program died mid-answer, and treating
        // what arrived as complete would offer a truncated menu as though it were the whole one.
        var result = CompletionProtocol.Read("add\nlist\n");

        Assert.Equal(CompletionDirectives.Error, result.Directives);
    }

    [Fact]
    public void AnUnreadableTrailerReadsAsAnError()
    {
        Assert.Equal(CompletionDirectives.Error, CompletionProtocol.Read("add\n:not-a-number\n").Directives);
    }

    [Fact]
    public void CarriageReturnsAreTolerated()
    {
        // The same program on Windows writes the same bytes, but something between it and the
        // shell may not.
        var result = CompletionProtocol.Read("add\tAdd\r\n:8\r\n");

        Assert.Equal("add", Assert.Single(result.Items).Value);
        Assert.Equal(CompletionDirectives.KeepOrder, result.Directives);
    }
}
