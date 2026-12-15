using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers the built-in <see cref="ValueConverterRegistry"/>: which names resolve out of the box,
/// what each converter accepts and rejects, and how a registry is extended without disturbing the
/// one it started from.
/// </summary>
/// <remarks>
/// <para>
/// Every converter is read through the public surface — <see cref="ValueConverterRegistry.TryGet"/>
/// then <see cref="IValueConverter.TryConvert"/>. The registry is immutable, so the built-ins are
/// the same instance every call and a plugin adding its own type cannot change what a built-in does.
/// </para>
/// <para>
/// Conversion is the last layer before a value reaches a handler, and it is where a badly typed
/// value is caught. The invariant-culture rows matter because a command line must not change
/// meaning between machines whose locales write numbers differently; the failure rows matter
/// because a wrong value has to fail loudly with a reason the person who typed it can act on.
/// </para>
/// </remarks>
public sealed class ValueConverterTests
{
    [Theory]
    [MemberData(nameof(BuiltInNames))]
    public void EveryBuiltInTypeNameResolves(string typeName)
    {
        var registry = ValueConverterRegistry.Default;

        Assert.True(registry.TryGet(new ValueTypeRef(typeName), out var converter));
        Assert.NotNull(converter);
    }

    [Theory]
    [MemberData(nameof(IntRows))]
    public void Int(string raw, object? expected, bool shouldConvert)
    {
        var (ok, value, error) = Convert("int", raw);

        if (shouldConvert)
        {
            Assert.True(ok);
            Assert.IsType<int>(value);
            Assert.Equal((int)expected!, (int)value!);
            Assert.Null(error);
        }
        else
        {
            Assert.False(ok);
            Assert.Null(value);
            Assert.False(string.IsNullOrEmpty(error));
            Assert.Contains("whole number", error);
        }
    }

    [Theory]
    [MemberData(nameof(LongRows))]
    public void Long(string raw, object? expected, bool shouldConvert)
    {
        var (ok, value, error) = Convert("long", raw);

        if (shouldConvert)
        {
            Assert.True(ok);
            Assert.IsType<long>(value);
            Assert.Equal((long)expected!, (long)value!);
            Assert.Null(error);
        }
        else
        {
            Assert.False(ok);
            Assert.Null(value);
            Assert.False(string.IsNullOrEmpty(error));
        }
    }

    [Theory]
    [MemberData(nameof(DoubleRows))]
    public void Double(string raw, object? expected, bool shouldConvert)
    {
        var (ok, value, error) = Convert("double", raw);

        if (shouldConvert)
        {
            Assert.True(ok);
            Assert.IsType<double>(value);
            Assert.Equal((double)expected!, (double)value!);
            Assert.Null(error);
        }
        else
        {
            Assert.False(ok);
            Assert.Null(value);
            Assert.False(string.IsNullOrEmpty(error));
        }
    }

    [Theory]
    [MemberData(nameof(DecimalRows))]
    public void Decimal(string raw, object? expected, bool shouldConvert)
    {
        var (ok, value, error) = Convert("decimal", raw);

        if (shouldConvert)
        {
            Assert.True(ok);
            Assert.IsType<decimal>(value);
            Assert.Equal((decimal)expected!, (decimal)value!);
            Assert.Null(error);
        }
        else
        {
            Assert.False(ok);
            Assert.Null(value);
            Assert.False(string.IsNullOrEmpty(error));
        }
    }

    [Theory]
    [MemberData(nameof(GuidRows))]
    public void Guid(string raw, object? expected, bool shouldConvert)
    {
        var (ok, value, error) = Convert("guid", raw);

        if (shouldConvert)
        {
            Assert.True(ok);
            Assert.IsType<System.Guid>(value);
            Assert.Equal((System.Guid)expected!, (System.Guid)value!);
            Assert.Null(error);
        }
        else
        {
            Assert.False(ok);
            Assert.Null(value);
            Assert.False(string.IsNullOrEmpty(error));
        }
    }

    [Theory]
    [MemberData(nameof(DateTimeRows))]
    public void DateTimeOffset(string raw, object? expected, bool shouldConvert)
    {
        var (ok, value, error) = Convert("datetime", raw);

        if (shouldConvert)
        {
            Assert.True(ok);
            Assert.IsType<System.DateTimeOffset>(value);
            Assert.Equal((System.DateTimeOffset)expected!, (System.DateTimeOffset)value!);
            Assert.Null(error);
        }
        else
        {
            Assert.False(ok);
            Assert.Null(value);
            Assert.False(string.IsNullOrEmpty(error));
        }
    }

    [Theory]
    [MemberData(nameof(DateOnlyRows))]
    public void DateOnly(string raw, object? expected, bool shouldConvert)
    {
        var (ok, value, error) = Convert("dateonly", raw);

        if (shouldConvert)
        {
            Assert.True(ok);
            Assert.IsType<System.DateOnly>(value);
            Assert.Equal((System.DateOnly)expected!, (System.DateOnly)value!);
            Assert.Null(error);
        }
        else
        {
            Assert.False(ok);
            Assert.Null(value);
            Assert.False(string.IsNullOrEmpty(error));
        }
    }

    [Theory]
    [MemberData(nameof(TimeSpanRows))]
    public void TimeSpan(string raw, object? expected, bool shouldConvert)
    {
        var (ok, value, error) = Convert("timespan", raw);

        if (shouldConvert)
        {
            Assert.True(ok);
            Assert.IsType<System.TimeSpan>(value);
            Assert.Equal((System.TimeSpan)expected!, (System.TimeSpan)value!);
            Assert.Null(error);
        }
        else
        {
            Assert.False(ok);
            Assert.Null(value);
            Assert.False(string.IsNullOrEmpty(error));
        }
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("1", true)]
    [InlineData("Yes", true)]
    [InlineData("on", true)]
    [InlineData("false", false)]
    [InlineData("FALSE", false)]
    [InlineData("0", false)]
    [InlineData("No", false)]
    [InlineData("OFF", false)]
    public void BoolAcceptsTheSpellingsAFlagCanArriveIn(string raw, bool expected)
    {
        // The spellings beyond true and false exist because a flag's other source is an
        // environment variable, where `1`, `yes`, and `on` are what people actually write in a
        // profile. The converter has to agree with those shells, not just with the parser.
        var (ok, value, error) = Convert("bool", raw);

        Assert.True(ok);
        Assert.Equal(expected, (bool)value!);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("1e500")]
    public void DoubleRejectsNonFiniteValues(string raw)
    {
        var (ok, value, error) = Convert("double", raw);

        Assert.False(ok);
        Assert.Null(value);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void DateTimeOffsetWithoutAnOffsetIsUtc()
    {
        var (ok, value, error) = Convert("datetime", "2026-12-15T12:00:00");

        Assert.True(ok);
        Assert.Null(error);
        var timestamp = Assert.IsType<DateTimeOffset>(value);
        Assert.Equal(System.TimeSpan.Zero, timestamp.Offset);
        Assert.Equal(new System.DateTimeOffset(2026, 12, 15, 12, 0, 0, System.TimeSpan.Zero), timestamp);
    }

    [Fact]
    public void BoolRejectsAnythingElse()
    {
        var (ok, value, error) = Convert("bool", "maybe");

        Assert.False(ok);
        Assert.Null(value);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("  padded  ")]
    public void StringPassesTheTextThroughUnchanged(string raw)
    {
        var (ok, value, error) = Convert("string", raw);

        Assert.True(ok);
        Assert.Equal(raw, (string)value!);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("./src/file.cs")]
    [InlineData("  leading and trailing  ")]
    public void PathIsTextWithoutNormalisation(string raw)
    {
        // A path is deliberately not touched: no trimming, no probing, no I/O. Renaming or
        // trimming a path here would make the value a handler reads differ from what the user
        // typed, and escaping a shell-specific spelling is not this framework's business.
        var (ok, value, error) = Convert("path", raw);

        Assert.True(ok);
        Assert.Equal(raw, (string)value!);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("https://example.com/x")]
    [InlineData("docs/x.md")]
    public void UriAcceptsAbsoluteAndRelative(string raw)
    {
        var (ok, value, error) = Convert("uri", raw);

        Assert.True(ok);
        Assert.IsType<System.Uri>(value);
        Assert.Equal(raw, ((System.Uri)value!).ToString());
        Assert.Null(error);
    }

    [Fact]
    public void UriRejectsGarbage()
    {
        var (ok, value, error) = Convert("uri", "http://[::1");

        Assert.False(ok);
        Assert.Null(value);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void EmptyRegistryHasNoNames()
    {
        Assert.Empty(ValueConverterRegistry.Empty.TypeNames);
    }

    [Fact]
    public void DefaultRegistryHasEveryBuiltInName()
    {
        Assert.Equal(22, ValueConverterRegistry.Default.TypeNames.Length);
    }

    [Fact]
    public void FloatRejectsNonFiniteValues()
    {
        foreach (var raw in new[] { "NaN", "Infinity", "-Infinity", "1e40" })
        {
            var (ok, value, error) = Convert("float", raw);

            Assert.False(ok);
            Assert.Null(value);
            Assert.Contains("finite number", error, StringComparison.Ordinal);
        }

        var (accepted, finite, acceptedError) = Convert("float", "1.5");
        Assert.True(accepted);
        Assert.Equal(1.5f, Assert.IsType<float>(finite));
        Assert.Null(acceptedError);
    }

    [Theory]
    [InlineData("sbyte", "not-a-number")]
    [InlineData("byte", "256")]
    [InlineData("short", "40000")]
    [InlineData("ushort", "-1")]
    [InlineData("uint", "-1")]
    [InlineData("ulong", "18446744073709551616")]
    [InlineData("char", "ab")]
    [InlineData("timeonly", "25:00:00")]
    [InlineData("version", "1.2.3.4.5")]
    public void ScalarConvertersRejectOutOfRangeOrMalformedText(string typeName, string raw)
    {
        var (ok, value, error) = Convert(typeName, raw);

        Assert.False(ok);
        Assert.Null(value);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Theory]
    [InlineData("char", "x", 'x')]
    [InlineData("sbyte", "-128", (sbyte)-128)]
    [InlineData("byte", "255", (byte)255)]
    [InlineData("short", "-32768", (short)-32768)]
    [InlineData("ushort", "65535", (ushort)65535)]
    [InlineData("uint", "4294967295", 4294967295u)]
    [InlineData("ulong", "18446744073709551615", 18446744073709551615UL)]
    public void ScalarConvertersAcceptTheirBoundaries(string typeName, string raw, object expected)
    {
        var (ok, value, error) = Convert(typeName, raw);

        Assert.True(ok);
        Assert.Equal(expected, value);
        Assert.Null(error);
    }

    [Fact]
    public void TimeOnlyAndVersionRoundTripInvariantText()
    {
        var (timeOk, timeValue, _) = Convert("timeonly", "13:45:30.0000000");
        Assert.True(timeOk);
        Assert.Equal(new System.TimeOnly(13, 45, 30), timeValue);

        var (versionOk, versionValue, _) = Convert("version", "1.2.3");
        Assert.True(versionOk);
        Assert.Equal(new System.Version(1, 2, 3), versionValue);
    }

    [Fact]
    public void WithReplacesANameAndLeavesTheOriginalUntouched()
    {
        var original = ValueConverterRegistry.Default;
        var replaced = original.With(new NonsenseIntConverter());

        // The original still parses as a real int; only the derived registry heard about the swap.
        Assert.True(original.TryGet(new ValueTypeRef("int"), out var before));
        Assert.True(before.TryConvert("42", Context("int"), out var kept, out _));
        Assert.Equal(42, kept);

        Assert.True(replaced.TryGet(new ValueTypeRef("int"), out var after));
        Assert.True(after.TryConvert("anything", Context("int"), out var swapped, out _));
        Assert.Equal(999, swapped);
    }

    [Fact]
    public void WithRejectsANullConverter()
    {
        // Each overload is named by a cast: a bare `With(null!)` is ambiguous between them, a
        // hazard nothing but a null literal can reach.
        Assert.Throws<ArgumentNullException>(
            () => ValueConverterRegistry.Default.With((IValueConverter)null!));
        Assert.Throws<ArgumentNullException>(
            () => ValueConverterRegistry.Default.With((IEnumerable<IValueConverter>)null!));
    }

    [Fact]
    public void WithRejectsAConverterWithoutATypeName()
    {
        Assert.Throws<ArgumentException>(() => ValueConverterRegistry.Default.With(new EmptyNameConverter()));
    }

    [Fact]
    public void TryGetMissesAnUnregisteredName()
    {
        Assert.False(ValueConverterRegistry.Default.TryGet(new ValueTypeRef("nonesuch"), out _));
    }

    [Fact]
    public void AnUnspecifiedValueTypeTakesTheStringConverter()
    {
        // A default ValueTypeRef means "not stated", and the model resolves that to string so that
        // a bare option is a flag and an argument defaults to text. Resolution by name shares the
        // fallback, which is the whole point of naming types as strings.
        Assert.True(ValueConverterRegistry.Default.TryGet(default, out var converter));
        Assert.Equal(ValueTypeNames.String, converter.TypeName);
    }

    [Fact]
    public void APluginConverterResolvesThroughWith()
    {
        // A converter for a domain type a plugin owns, registered on top of the built-ins.
        // This is the plugin scenario: the host builds the registry it passes to the binder, so
        // the plugin's converter is visible exactly where the plugin's descriptor uses it.
        var registry = ValueConverterRegistry.Default.With(new SizeConverter());

        Assert.False(ValueConverterRegistry.Default.TryGet(new ValueTypeRef("size"), out _));
        Assert.True(registry.TryGet(new ValueTypeRef("size"), out var converter));
        Assert.True(converter.TryConvert("512k", Context("size"), out var value, out _));
        Assert.Equal(512L * 1024, value);
    }

    private static ValueConversionContext Context(string typeName)
        => new() { Target = "value", ValueType = new ValueTypeRef(typeName) };

    private static (bool Ok, object? Value, string? Error) Convert(string typeName, string raw)
    {
        Assert.True(ValueConverterRegistry.Default.TryGet(new ValueTypeRef(typeName), out var converter));
        var context = Context(typeName);
        return (converter.TryConvert(raw, context, out var value, out var error), value, error);
    }

    public static TheoryData<string> BuiltInNames => new()
    {
        ValueTypeNames.String,
        ValueTypeNames.Path,
        ValueTypeNames.Boolean,
        ValueTypeNames.Char,
        ValueTypeNames.SByte,
        ValueTypeNames.Byte,
        ValueTypeNames.Int16,
        ValueTypeNames.UInt16,
        ValueTypeNames.Int32,
        ValueTypeNames.UInt32,
        ValueTypeNames.Int64,
        ValueTypeNames.UInt64,
        ValueTypeNames.Single,
        ValueTypeNames.Double,
        ValueTypeNames.Decimal,
        ValueTypeNames.Guid,
        ValueTypeNames.Version,
        ValueTypeNames.DateTimeOffset,
        ValueTypeNames.DateOnly,
        ValueTypeNames.TimeOnly,
        ValueTypeNames.TimeSpan,
        ValueTypeNames.Uri,
    };

    public static TheoryData<string, object?, bool> IntRows => new()
    {
        { "42", 42, true },
        { "-7", -7, true },
        { "99999999999", null, false },
        { "abc", null, false },
    };

    public static TheoryData<string, object?, bool> LongRows => new()
    {
        { "99999999999", 99999999999L, true },
        { "42", 42L, true },
        { "abc", null, false },
    };

    public static TheoryData<string, object?, bool> DoubleRows => new()
    {
        { "3.14", 3.14, true },
        { "1e3", 1000.0, true },
        { "3,14", null, false },
        { "abc", null, false },
    };

    public static TheoryData<string, object?, bool> DecimalRows => new()
    {
        { "3.14", 3.14m, true },
        { "2", 2m, true },
        { "3,14", null, false },
        { "abc", null, false },
    };

    public static TheoryData<string, object?, bool> GuidRows => new()
    {
        { "3f2504e0-4f89-41d3-9a0c-0305e82c3301", System.Guid.Parse("3f2504e0-4f89-41d3-9a0c-0305e82c3301"), true },
        { "not-a-guid", null, false },
    };

    public static TheoryData<string, object?, bool> DateTimeRows => new()
    {
        { "2026-08-20T14:30:00Z", new System.DateTimeOffset(2026, 8, 20, 14, 30, 0, System.TimeSpan.Zero), true },
        { "not a date", null, false },
    };

    public static TheoryData<string, object?, bool> DateOnlyRows => new()
    {
        { "2026-08-20", new System.DateOnly(2026, 8, 20), true },
        { "not a date", null, false },
    };

    public static TheoryData<string, object?, bool> TimeSpanRows => new()
    {
        { "00:05:00", System.TimeSpan.FromMinutes(5), true },
        { "1.12:00:00", System.TimeSpan.FromHours(36), true },
        { "abc", null, false },
    };

    /// <summary>A converter that answers 999 for anything, used to prove a replacement took.</summary>
    private sealed class NonsenseIntConverter : IValueConverter
    {
        public string TypeName => ValueTypeNames.Int32;

        public bool TryConvert(string raw, ValueConversionContext context, out object? value, out string? error)
        {
            value = 999;
            error = null;
            return true;
        }
    }

    /// <summary>A converter with no type name, which registration must refuse.</summary>
    private sealed class EmptyNameConverter : IValueConverter
    {
        public string TypeName => string.Empty;

        public bool TryConvert(string raw, ValueConversionContext context, out object? value, out string? error)
        {
            value = raw;
            error = null;
            return true;
        }
    }

    /// <summary>
    /// A realistic plugin converter: a byte size written as <c>512k</c>. It is pure and
    /// thread-safe, as the contract requires of every converter.
    /// </summary>
    private sealed class SizeConverter : IValueConverter
    {
        public string TypeName => "size";

        public bool TryConvert(string raw, ValueConversionContext context, out object? value, out string? error)
        {
            if (raw.EndsWith("k", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(raw[..^1], System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var kb))
            {
                value = kb * 1024;
                error = null;
                return true;
            }

            value = null;
            error = $"'{raw}' is not a size such as 512k.";
            return false;
        }
    }
}
