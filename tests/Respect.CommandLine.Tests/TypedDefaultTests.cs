using System.Globalization;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers the typed <c>Default</c> overloads on <see cref="OptionBuilder"/> and
/// <see cref="ArgumentBuilder"/>, and the shorthand for a named completion provider.
/// </summary>
/// <remarks>
/// <para>
/// A default is stored as text and read back by a converter, so the pair only works if the writer
/// and the reader agree on a format. Nothing in the type system says they do — the builder is in
/// the abstractions and the converters are in the engine, which is exactly the sort of seam a
/// locale change slips through. The round-trip test below is the agreement, written down.
/// </para>
/// </remarks>
public sealed class TypedDefaultTests
{
    [Theory]
    [MemberData(nameof(RoundTripCases))]
    public void EveryBuiltInConverterReadsBackWhatDefaultWrote(string typeName, object value, string expectedText)
    {
        var valueType = new ValueTypeRef(typeName);
        var option = OptionBuilder.Create("value").Takes(valueType).Default(value).Build();

        // What the descriptor carries — also what help prints, so it is worth pinning literally
        // rather than only checking that it parses.
        Assert.Equal(expectedText, option.DefaultValue);

        Assert.True(ValueConverterRegistry.Default.TryGet(valueType, out var converter));

        var accepted = converter.TryConvert(
            option.DefaultValue!,
            new ValueConversionContext { Target = "value", ValueType = valueType },
            out var parsed,
            out var error);

        Assert.True(accepted, $"'{option.DefaultValue}' was rejected for {typeName}: {error}");
        Assert.Equal(value, parsed);
    }

    [Fact]
    public void ADefaultIsWrittenInInvariantCultureWhateverTheThreadIsSetTo()
    {
        // The bug this exists for: a machine whose locale writes `3,5` bakes that into the
        // descriptor, the converter reads invariant, and the default silently fails to bind. The
        // hazard is reproduced by editing a cloned invariant culture rather than by naming a real
        // one, because the test host runs in globalization-invariant mode and would not have fr-FR
        // to load. The separators are what matter here, not the locale they came from.
        var original = CultureInfo.CurrentCulture;
        var commaDecimal = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        commaDecimal.NumberFormat.NumberDecimalSeparator = ",";
        commaDecimal.NumberFormat.NumberGroupSeparator = ".";
        CultureInfo.CurrentCulture = commaDecimal;

        try
        {
            Assert.Equal("3,5", 3.5d.ToString(CultureInfo.CurrentCulture)); // the trap, shown to be armed
            Assert.Equal("3.5", OptionBuilder.Create("ratio").Takes(ValueTypeRef.Double).Default(3.5).Build().DefaultValue);
            Assert.Equal("1.5", ArgumentBuilder.Create("ratio").OfType(ValueTypeRef.Decimal).Default(1.5m).Build().DefaultValue);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void TheStringOverloadStillWinsForAString()
    {
        // Adding a generic overload must not change what an existing call means. Text is stored as
        // it was written, including text a converter would reject — the validator is what judges
        // that, and it must keep seeing the same descriptor it saw before.
        Assert.Equal("PT5M", OptionBuilder.Create("wait").Takes(ValueTypeRef.TimeSpan).Default("PT5M").Build().DefaultValue);
    }

    [Fact]
    public void ANullDefaultLeavesTheDescriptorWithoutOne()
    {
        Assert.Null(OptionBuilder.Create("tag").Takes(ValueTypeRef.String).Default((int?)null).Build().DefaultValue);
    }

    [Fact]
    public void AnArgumentTakesATypedDefaultToo()
    {
        var argument = ArgumentBuilder.Create("count").OfType(ValueTypeRef.Int32).Default(4).Build();

        Assert.Equal("4", argument.DefaultValue);
    }

    [Fact]
    public void CompletesWithNamesACustomProvider()
    {
        var option = OptionBuilder.Create("branch").Takes(ValueTypeRef.String).CompletesWith("branches").Build();
        var argument = ArgumentBuilder.Create("branch").OfType(ValueTypeRef.String).CompletesWith("branches").Build();

        Assert.Equal(CompletionKind.Custom, option.Completion!.Kind);
        Assert.Equal("branches", option.Completion.Provider);
        Assert.Equal(CompletionKind.Custom, argument.Completion!.Kind);
        Assert.Equal("branches", argument.Completion.Provider);
    }

    [Fact]
    public void ANamelessProviderIsRefusedRatherThanStored()
    {
        // A hint naming nothing cannot match a provider, and its symptom at the terminal is a Tab
        // key that does nothing — the kind of failure nobody reports because it looks like theirs.
        Assert.Throws<ArgumentNullException>(() => OptionBuilder.Create("branch").CompletesWith(null!));
        Assert.Throws<ArgumentException>(() => OptionBuilder.Create("branch").CompletesWith("  "));
        Assert.Throws<ArgumentNullException>(() => ArgumentBuilder.Create("branch").CompletesWith(null!));
        Assert.Throws<ArgumentException>(() => ArgumentBuilder.Create("branch").CompletesWith(""));
    }

    /// <summary>
    /// One case per built-in converter, each with the text the default is expected to become.
    /// </summary>
    /// <returns>The type name, the typed value, and its written form.</returns>
    /// <remarks>
    /// Every name in <c>ValueTypeNames</c> appears here on purpose: a converter added later without
    /// a case is a type whose defaults nobody checked, and the count assertion below is what says
    /// so out loud.
    /// </remarks>
    public static TheoryData<string, object, string> RoundTripCases()
        => new()
        {
            { ValueTypeNames.String, "plain text", "plain text" },
            { ValueTypeNames.Path, "src/App.csproj", "src/App.csproj" },
            { ValueTypeNames.Boolean, true, "true" },
            { ValueTypeNames.Char, 'x', "x" },
            { ValueTypeNames.SByte, (sbyte)-5, "-5" },
            { ValueTypeNames.Byte, (byte)200, "200" },
            { ValueTypeNames.Int16, (short)-30000, "-30000" },
            { ValueTypeNames.UInt16, (ushort)60000, "60000" },
            { ValueTypeNames.Int32, 42, "42" },
            { ValueTypeNames.UInt32, 4_000_000_000u, "4000000000" },
            { ValueTypeNames.Int64, 9_000_000_000L, "9000000000" },
            { ValueTypeNames.UInt64, 18_000_000_000_000_000_000UL, "18000000000000000000" },

            // Both would carry a thousands separator under a "N" format, which NumberStyles.Float
            // does not allow — the failure this whole test exists to prevent.
            { ValueTypeNames.Single, 1.5f, "1.5" },
            { ValueTypeNames.Double, 1234567.5d, "1234567.5" },
            { ValueTypeNames.Decimal, 1234567.89m, "1234567.89" },

            { ValueTypeNames.Guid, new Guid("6f9619ff-8b86-d011-b42d-00cf4fc964ff"), "6f9619ff-8b86-d011-b42d-00cf4fc964ff" },
            { ValueTypeNames.Version, new Version(1, 2, 3), "1.2.3" },
            {
                ValueTypeNames.DateTimeOffset,
                new DateTimeOffset(2026, 8, 20, 14, 30, 0, TimeSpan.Zero),
                "2026-08-20T14:30:00.0000000+00:00"
            },
            { ValueTypeNames.DateOnly, new DateOnly(2026, 8, 20), "2026-08-20" },
            { ValueTypeNames.TimeOnly, new TimeOnly(13, 45, 30), "13:45:30.0000000" },
            { ValueTypeNames.TimeSpan, new TimeSpan(1, 12, 0, 0), "1.12:00:00" },
            { ValueTypeNames.Uri, new Uri("https://example.invalid/a b"), "https://example.invalid/a b" },
        };

    [Fact]
    public void EveryBuiltInTypeHasARoundTripCase()
        => Assert.Equal(ValueConverterRegistry.Default.TypeNames.Length, RoundTripCases().Count);
}
