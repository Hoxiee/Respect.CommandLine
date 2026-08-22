using System.Text.Json;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers the question a completion provider is handed.
/// </summary>
/// <remarks>
/// A provider is the one place completion cannot be a projection of the catalog, so what it is told
/// is the whole of what it can reason about. Two properties matter here and are easy to lose: a
/// lookup has to say which namespace it means, because an option and an operand may share a name;
/// and the context has to survive JSON, because the reason it is data at all is that the provider
/// may not be in this process.
/// </remarks>
public sealed class CompletionContextTests
{
    [Fact]
    public void AnOptionAndAnOperandSharingANameAreToldApart()
    {
        // Names live in separate namespaces — DescriptorValidator allows exactly this — so a
        // name-keyed lookup that ignored the distinction would answer with whichever came first.
        var context = Context(
            new CompletionValue { Name = "target", IsOption = true, Values = ["release"] },
            new CompletionValue { Name = "target", Values = ["wasm"] });

        Assert.Equal("release", context.GetOption("target")?.Value);
        Assert.Equal("wasm", context.GetArgument("target")?.Value);
    }

    [Fact]
    public void WhatIsNotOnTheLineIsAbsentRatherThanEmpty()
    {
        var context = Context(new CompletionValue { Name = "category", IsOption = true, Values = ["performance"] });

        Assert.Null(context.GetOption("colour"));
        Assert.Null(context.GetArgument("category"));
    }

    [Fact]
    public void AFlagIsPresentWithoutCarryingAValue()
    {
        // The distinction the return type exists for: `--verbose' said something by being there,
        // and a lookup returning a string could not tell that apart from not being there at all.
        var context = Context(new CompletionValue { Name = "verbose", IsOption = true });

        var flag = context.GetOption("verbose");

        Assert.NotNull(flag);
        Assert.Null(flag.Value);
        Assert.Empty(flag.Values);
    }

    [Fact]
    public void TheValueIsTheLastOneGiven()
    {
        // Last-wins is what binding does for a non-repeatable option. A second rule here that
        // disagreed with it would complete against a value the command will never see.
        var repeated = new CompletionValue { Name = "define", IsOption = true, Values = ["a", "b", "c"] };

        Assert.Equal("c", repeated.Value);
        Assert.Equal(["a", "b", "c"], repeated.Values);
    }

    [Fact]
    public void ANegatedFlagIsNotTheSameAsAPositiveOne()
    {
        var negated = new CompletionValue { Name = "cache", IsOption = true, Negated = true };
        var positive = new CompletionValue { Name = "cache", IsOption = true };

        Assert.NotEqual(positive, negated);
        Assert.True(negated.Negated);
    }

    [Fact]
    public void AContextThatArrivedAsJsonEqualsOneBuiltInCode()
    {
        // The documented invariant behind an out-of-process provider: same question, whichever
        // side of a pipe it was built on. It holds only because equality is structural.
        var original = Context(
            new CompletionValue { Name = "category", IsOption = true, Values = ["performance"] },
            new CompletionValue { Name = "cache", IsOption = true, Negated = true },
            new CompletionValue { Name = "mod", Values = ["sodium"] });

        var json = JsonSerializer.Serialize(original, CommandModelJson.CompletionContextTypeInfo);
        var restored = JsonSerializer.Deserialize(json, CommandModelJson.CompletionContextTypeInfo);

        Assert.Equal(original, restored);
        Assert.Equal(original.GetHashCode(), restored!.GetHashCode());
    }

    [Fact]
    public void TheDerivedValueDoesNotGoOnTheWire()
    {
        // Serializing a reading of Values would put a second source of truth in the document, and
        // the two could then disagree.
        var json = JsonSerializer.Serialize(
            Context(new CompletionValue { Name = "define", IsOption = true, Values = ["a", "b"] }),
            CommandModelJson.CompletionContextTypeInfo);

        Assert.Contains("\"values\":[\"a\",\"b\"]", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"value\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void AContextWithNothingElseOnTheLineCarriesNoValues()
    {
        // Never default: a provider that walked it would throw on an array nobody assigned.
        var context = new CompletionContext { Word = "so", Provider = "mods" };

        Assert.Empty(context.Values);
        Assert.False(context.Values.IsDefault);
    }

    private static CompletionContext Context(params CompletionValue[] values) => new()
    {
        Word = "so",
        Provider = "mods",
        CommandPath = ["mods", "enable"],
        ArgumentName = "mod",
        Values = [.. values],
    };
}
