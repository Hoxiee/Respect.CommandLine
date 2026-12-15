using Xunit;

namespace Respect.CommandLine.Process.Tests;

public sealed class ProcessValueCodecTests
{
    [Fact]
    public void EveryBuiltInValueTypeAndItsSourceRoundTrips()
    {
        var id = Guid.Parse("5a1d0d43-87fb-4d3c-9e3a-0a7344f6f476");
        var absolute = new Uri("https://example.com/path?query=value");
        var relative = new Uri("../other", UriKind.Relative);
        var timestamp = new DateTimeOffset(2026, 12, 15, 12, 34, 56, 789, TimeSpan.FromHours(3));
        var date = new DateOnly(2026, 12, 15);
        var span = TimeSpan.FromMilliseconds(1_234_567);

        var source = new TestValues()
            .Add("name", ValueSource.CommandLine, 1, "Ada")
            .Add("loud", ValueSource.CommandLine, 3, true)
            .Add("letter", ValueSource.CommandLine, 1, 'x')
            .Add("tiny", ValueSource.CommandLine, 1, (sbyte)-5)
            .Add("octet", ValueSource.CommandLine, 1, (byte)200)
            .Add("short", ValueSource.CommandLine, 1, (short)-30000)
            .Add("ushort", ValueSource.CommandLine, 1, (ushort)60000)
            .Add("count", ValueSource.Default, 0, 42)
            .Add("uint", ValueSource.CommandLine, 1, 4_000_000_000u)
            .Add("big", ValueSource.CommandLine, 1, long.MaxValue)
            .Add("ulong", ValueSource.CommandLine, 1, 18_000_000_000_000_000_000UL)
            .Add("single", ValueSource.CommandLine, 1, 1.5f)
            .Add("ratio", ValueSource.CommandLine, 1, 1.25d)
            .Add("money", ValueSource.CommandLine, 1, 12.50m)
            .Add("version", ValueSource.CommandLine, 1, new Version(1, 2, 3))
            .Add("clock", ValueSource.CommandLine, 1, new TimeOnly(13, 45, 30))
            .Add("id", ValueSource.CommandLine, 1, id)
            .Add("absolute", ValueSource.CommandLine, 1, absolute)
            .Add("relative", ValueSource.CommandLine, 1, relative)
            .Add("span", ValueSource.CommandLine, 1, span)
            .Add("when", ValueSource.CommandLine, 1, timestamp)
            .Add("day", ValueSource.CommandLine, 1, date)
            .Add("many", ValueSource.CommandLine, 2, 1, 2, 3)
            .Add("none", ValueSource.Default, 0)
            .Add("nullish", ValueSource.CommandLine, 1, (object?)null)
            .WithUnparsed("--tail", "x");

        var decoded = ProcessValueCodec.Decode(ProcessValueCodec.Encode(source));

        Assert.Equal(source.Names, decoded.Names);
        Assert.Equal(source.UnparsedTokens, decoded.UnparsedTokens);

        foreach (var name in source.Names)
        {
            Assert.Equal(source.GetSource(name), decoded.GetSource(name));
            Assert.Equal(source.GetOccurrenceCount(name), decoded.GetOccurrenceCount(name));
            Assert.Equal(source.WasSpecified(name), decoded.WasSpecified(name));
        }

        Assert.Equal("Ada", decoded.GetValueOrDefault<string>("name"));
        Assert.True(decoded.HasFlag("loud"));
        Assert.Equal('x', decoded.GetValueOrDefault<char>("letter"));
        Assert.Equal((sbyte)-5, decoded.GetValueOrDefault<sbyte>("tiny"));
        Assert.Equal((byte)200, decoded.GetValueOrDefault<byte>("octet"));
        Assert.Equal((short)-30000, decoded.GetValueOrDefault<short>("short"));
        Assert.Equal((ushort)60000, decoded.GetValueOrDefault<ushort>("ushort"));
        Assert.Equal(42, decoded.GetValueOrDefault<int>("count"));
        Assert.Equal(4_000_000_000u, decoded.GetValueOrDefault<uint>("uint"));
        Assert.Equal(long.MaxValue, decoded.GetValueOrDefault<long>("big"));
        Assert.Equal(18_000_000_000_000_000_000UL, decoded.GetValueOrDefault<ulong>("ulong"));
        Assert.Equal(1.5f, decoded.GetValueOrDefault<float>("single"));
        Assert.Equal(new Version(1, 2, 3), decoded.GetValueOrDefault<Version>("version"));
        Assert.Equal(new TimeOnly(13, 45, 30), decoded.GetValueOrDefault<TimeOnly>("clock"));
        Assert.Equal(1.25d, decoded.GetValueOrDefault<double>("ratio"));
        Assert.Equal(12.50m, decoded.GetValueOrDefault<decimal>("money"));
        Assert.Equal(id, decoded.GetValueOrDefault<Guid>("id"));
        Assert.Equal(absolute.OriginalString, decoded.GetValueOrDefault<Uri>("absolute")?.OriginalString);
        Assert.Equal(relative.OriginalString, decoded.GetValueOrDefault<Uri>("relative")?.OriginalString);
        Assert.Equal(span, decoded.GetValueOrDefault<TimeSpan>("span"));
        Assert.Equal(timestamp, decoded.GetValueOrDefault<DateTimeOffset>("when"));
        Assert.Equal(date, decoded.GetValueOrDefault<DateOnly>("day"));
        Assert.Equal([1, 2, 3], decoded.GetValues<int>("many"));

        Assert.False(decoded.TryGetRawValue("none", out _));
        Assert.Empty(decoded.GetRawValues("none"));
        Assert.True(decoded.TryGetRawValue("nullish", out var nullValue));
        Assert.Null(nullValue);
        Assert.Equal(3, decoded.GetOccurrenceCount("loud"));
        Assert.True(decoded.WasSpecified("loud"));
        Assert.False(decoded.WasSpecified("count"));
    }

    [Fact]
    public void DecodingNullPayloadIsEmpty()
    {
        var values = ProcessValueCodec.Decode(null);

        Assert.Empty(values.Names);
        Assert.Empty(values.UnparsedTokens);
        Assert.Equal(ValueSource.None, values.GetSource("anything"));
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    public void EncodingRejectsNonFiniteFloatingPointValues(object value)
    {
        var values = new TestValues().Add("value", ValueSource.CommandLine, 1, value);

        var exception = Assert.Throws<NotSupportedException>(() => ProcessValueCodec.Encode(values));

        Assert.Contains("non-finite", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EncodingRejectsAValueTypeOutsideTheBuiltInSet()
    {
        var values = new TestValues().Add("thing", ValueSource.CommandLine, 1, new CustomValue());

        var exception = Assert.Throws<NotSupportedException>(() => ProcessValueCodec.Encode(values));

        Assert.Contains("'thing'", exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(CustomValue), exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("int", "not-a-number", "not-a-number")]
    [InlineData("bool", "maybe", "maybe")]
    [InlineData("datetime", "yesterday", "yesterday")]
    [InlineData("dateonly", "not-a-date", "not-a-date")]
    [InlineData("float", "NaN", "NaN")]
    [InlineData("double", "Infinity", "Infinity")]
    [InlineData("ulong", "-1", "-1")]
    [InlineData("char", "ab", "ab")]
    [InlineData("version", "1.2.3.4.5", "1.2.3.4.5")]
    public void DecodingMalformedScalarTextIsAProtocolError(string kind, string text, string expected)
    {
        var payload = new ProcessBoundValues
        {
            Entries =
            [
                new ProcessBoundValue
                {
                    Name = "value",
                    Source = ValueSource.CommandLine,
                    Occurrences = 1,
                    Values = [new ProcessScalar { Kind = kind, Text = text }],
                },
            ],
        };

        var exception = Assert.Throws<ProcessProtocolException>(() => ProcessValueCodec.Decode(payload));

        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
        Assert.Contains(kind, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DecodingAnUnknownKindIsAProtocolError()
    {
        var payload = new ProcessBoundValues
        {
            Entries =
            [
                new ProcessBoundValue
                {
                    Name = "value",
                    Source = ValueSource.CommandLine,
                    Occurrences = 1,
                    Values = [new ProcessScalar { Kind = "mystery", Text = "x" }],
                },
            ],
        };

        var exception = Assert.Throws<ProcessProtocolException>(() => ProcessValueCodec.Decode(payload));

        Assert.Contains("mystery", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DecodingRejectsNullDuplicateAndNegativeEntries()
    {
        var valid = new ProcessBoundValue
        {
            Name = "value",
            Source = ValueSource.CommandLine,
            Occurrences = 1,
            Values = [new ProcessScalar { Kind = "string", Text = "x" }],
        };

        Assert.Throws<ProcessProtocolException>(() => ProcessValueCodec.Decode(
            new ProcessBoundValues { Entries = [null!] }));
        Assert.Throws<ProcessProtocolException>(() => ProcessValueCodec.Decode(
            new ProcessBoundValues { Entries = [valid, valid] }));
        Assert.Throws<ProcessProtocolException>(() => ProcessValueCodec.Decode(
            new ProcessBoundValues
            {
                Entries =
                [
                    new ProcessBoundValue
                    {
                        Name = "value",
                        Source = ValueSource.CommandLine,
                        Occurrences = -1,
                        Values = [new ProcessScalar { Kind = "string", Text = "x" }],
                    },
                ],
            }));
        Assert.Throws<ProcessProtocolException>(() => ProcessValueCodec.Decode(
            new ProcessBoundValues
            {
                Entries =
                [
                    new ProcessBoundValue
                    {
                        Name = "value",
                        Source = (ValueSource)999,
                        Occurrences = 1,
                        Values = [new ProcessScalar { Kind = "string", Text = "x" }],
                    },
                ],
            }));
    }

    private sealed record CustomValue;
}
