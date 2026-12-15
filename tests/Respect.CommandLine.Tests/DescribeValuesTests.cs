using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers <see cref="CommandContext.DescribeValues"/>: the shape a handler gets instead of
/// building it by hand.
/// </summary>
/// <remarks>
/// The types matter more than the keys here. Every one of these assertions is a mistake the
/// hand-written version in <c>samples/Sample.Cli</c> was making or was one edit away from making:
/// a number arriving as a string, a bool arriving as <c>"True"</c>, a timestamp formatted in
/// whatever culture the machine happened to have.
/// </remarks>
public sealed class DescribeValuesTests
{
    [Fact]
    public void ANumberStaysANumberAndAFlagStaysABool()
    {
        var values = Describe("--jobs 4 --verbose");

        // Not "4": a consumer comparing `.data.values.jobs.value > 2` in jq should not have to
        // parse a string back into the number it started as.
        Assert.Equal(JsonValueKind.Number, values["jobs"]!["value"]!.GetValueKind());
        Assert.Equal(4, values["jobs"]!["value"]!.GetValue<int>());
        Assert.True(values["verbose"]!["value"]!.GetValue<bool>());
    }

    [Fact]
    public void AFlagWithNoValueOfItsOwnIsTrue()
    {
        // A flag's presence is the whole of what it says, so there is nothing else it could be.
        Assert.True(Describe("--verbose")["verbose"]!["value"]!.GetValue<bool>());
    }

    [Fact]
    public void WhereAValueCameFromIsNamedRatherThanNumbered()
    {
        var values = Describe("--jobs 4");

        Assert.Equal(nameof(ValueSource.CommandLine), values["jobs"]!["source"]!.GetValue<string>());

        // A default is reported as one, which is the point of carrying the source at all: it is the
        // difference between a user asking for 80 columns and nobody asking for anything.
        Assert.Equal(nameof(ValueSource.Default), values["width"]!["source"]!.GetValue<string>());
    }

    [Fact]
    public void ARepeatableOptionReportsEverythingItCollected()
    {
        var values = Describe("--define a --define b");
        var array = values["define"]!["value"]!.AsArray();

        Assert.Equal(["a", "b"], array.Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public void ARepeatedFlagSaysHowManyTimes()
    {
        // `-vvv` is one option with three occurrences, and the value alone cannot say so.
        Assert.Equal(3, Describe("-vvv")["verbose"]!["occurrences"]!.GetValue<int>());
    }

    [Fact]
    public void TheCountIsAbsentWhenThereIsNothingToSay()
    {
        // So that a consumer can read its presence as news rather than checking every entry for a 1.
        Assert.False(Describe("--jobs 4")["jobs"]!.AsObject().ContainsKey("occurrences"));
    }

    [Fact]
    public void ATypeWithNoJsonEquivalentArrivesInTheInvariantForm()
    {
        var values = Describe("--since 2026-08-22T10:30:00Z");
        var text = values["since"]!["value"]!.GetValue<string>();

        // Written out rather than re-derived from the same expression the code uses, which would
        // assert nothing: this is the round-trip form, and the point of the test is that a
        // timestamp reported by one invocation is one the converters read back on any machine.
        // The default form — `08/22/2026 10:30:00 +00:00` — is shaped for a reader instead.
        Assert.Equal("2026-08-22T10:30:00.0000000+00:00", text);
        Assert.True(DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, out _));
    }

    [Fact]
    public void AddedScalarTypesAreDescribedAsJsonNumbersAndText()
    {
        var command = CommandBuilder.Create("acme.types", "types")
            .Option("letter", option => option.Takes(ValueTypeRef.Char))
            .Option("tiny", option => option.Takes(ValueTypeRef.SByte))
            .Option("octet", option => option.Takes(ValueTypeRef.Byte))
            .Option("small", option => option.Takes(ValueTypeRef.Int16))
            .Option("ushort", option => option.Takes(ValueTypeRef.UInt16))
            .Option("unsigned", option => option.Takes(ValueTypeRef.UInt32))
            .Option("huge", option => option.Takes(ValueTypeRef.UInt64))
            .Option("single", option => option.Takes(ValueTypeRef.Single))
            .Option("clock", option => option.Takes(ValueTypeRef.TimeOnly))
            .Option("version", option => option.Takes(ValueTypeRef.Version))
            .Build();

        var values = Context(command,
        [
            "--letter", "x",
            "--tiny", "-5",
            "--octet", "200",
            "--small", "-30000",
            "--ushort", "60000",
            "--unsigned", "4000000000",
            "--huge", "18000000000000000000",
            "--single", "1.5",
            "--clock", "13:45:30",
            "--version", "1.2.3",
        ]).DescribeValues().AsObject();

        Assert.Equal("x", values["letter"]!["value"]!.GetValue<string>());
        Assert.Equal("13:45:30.0000000", values["clock"]!["value"]!.GetValue<string>());
        Assert.Equal("1.2.3", values["version"]!["value"]!.GetValue<string>());

        foreach (var name in new[] { "tiny", "octet", "small", "ushort", "unsigned", "huge", "single" })
        {
            Assert.Equal(JsonValueKind.Number, values[name]!["value"]!.GetValueKind());
        }
    }

    [Fact]
    public void NothingBoundIsAnEmptyObjectRatherThanNull()
    {
        var command = CommandBuilder.Create("acme.bare", "bare").Build();
        var values = Context(command, []).DescribeValues();

        Assert.Equal(JsonValueKind.Object, values.GetValueKind());
        Assert.Empty(values.AsObject());
    }

    private static JsonObject Describe(string arguments)
        => Context(Command, arguments.Split(' ')).DescribeValues().AsObject();

    private static readonly CommandDescriptor Command = CommandBuilder.Create("acme.echo", "echo")
        .Option("jobs", option => option.Short('j').Takes(ValueTypeRef.Int32))
        .Option("width", option => option.Takes(ValueTypeRef.Int32).Default("80"))
        .Option("define", option => option.Takes(ValueTypeRef.String).Repeatable())
        .Option("since", option => option.Takes(ValueTypeRef.DateTimeOffset))
        .Flag("verbose", 'v')
        .Build();

    private static CommandContext Context(CommandDescriptor command, string[] arguments)
    {
        var parse = ArgumentParser.Parse(command, arguments);
        var binding = ValueBinder.Bind(parse, new BindingOptions
        {
            EnvironmentVariableReader = static _ => null,
        });

        Assert.False(binding.HasErrors);

        return new CommandContext
        {
            Descriptor = command,
            CommandPath = [command.Name],
            Values = binding.Values,
            Output = new ConsoleOutput(
                new TerminalCapabilities { Width = 80 },
                machineReadable: true,
                new StringWriter(),
                new StringWriter()),
            RawArguments = [.. arguments],
        };
    }
}
