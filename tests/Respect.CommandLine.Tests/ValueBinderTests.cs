using System.Collections.Immutable;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers <see cref="ValueBinder"/>: how a parsed command line becomes typed values, where values
/// come from when the command line did not supply them, and what binding reports when it cannot.
/// </summary>
/// <remarks>
/// <para>
/// The binder is the layer the Command Line Interface Guidelines' precedence chain lives in:
/// command line, then environment variable, then configuration source, then declared default, and
/// each source wins outright rather than merging. Every test supplies its own
/// <see cref="BindingOptions.EnvironmentVariableReader"/> so that nothing here touches the real
/// environment, and configuration is a tiny in-memory source.
/// </para>
/// <para>
/// Only what was typed counts as <see cref="IParsedValues.WasSpecified"/>. That distinction is
/// the whole load-bearing fact of this layer — carry it through the tests and every rule falls
/// into place; blur it and the precedence claims stop being testable.
/// </para>
/// </remarks>
public sealed class ValueBinderTests
{
    // ---- The precedence chain --------------------------------------------------------------

    [Fact]
    public void AnEnvironmentValueLosesToTheCommandLine()
    {
        // The whole precedence chain rests on this order, and on the command line staying
        // distinguishable from everything else: a tool that cannot tell what the user typed
        // cannot layer configuration over defaults at all.
        var values = Bind(Jobs(), "--jobs 4", environment: static _ => "2", configuration: FakeConfiguration.Answering("jobs", "3")).Values;

        Assert.Equal(4, values.GetValue<int>("jobs"));
        Assert.Equal(ValueSource.CommandLine, values.GetSource("jobs"));
        Assert.True(values.WasSpecified("jobs"));
    }

    [Fact]
    public void AnEnvironmentVariableBeatsConfiguration()
    {
        var values = Bind(Jobs(), "", environment: static _ => "2", configuration: FakeConfiguration.Answering("jobs", "3")).Values;

        Assert.Equal(2, values.GetValue<int>("jobs"));
        Assert.Equal(ValueSource.EnvironmentVariable, values.GetSource("jobs"));
        Assert.False(values.WasSpecified("jobs"));
    }

    [Fact]
    public void ConfigurationBeatsTheDefault()
    {
        var values = Bind(Jobs(), "", configuration: FakeConfiguration.Answering("jobs", "3")).Values;

        Assert.Equal(3, values.GetValue<int>("jobs"));
        Assert.Equal(ValueSource.Configuration, values.GetSource("jobs"));
        Assert.False(values.WasSpecified("jobs"));
    }

    [Fact]
    public void TheDefaultWinsWhenNothingElseSuppliesAValue()
    {
        var values = Bind(Jobs(), "").Values;

        Assert.Equal(1, values.GetValue<int>("jobs"));
        Assert.Equal(ValueSource.Default, values.GetSource("jobs"));
        Assert.False(values.WasSpecified("jobs"));
    }

    [Fact]
    public void AnEmptyEnvironmentValueIsTreatedAsAbsent()
    {
        // `JOBS=` in a shell profile means "unset", not "the empty string": an environment
        // variable is often set or cleared wholesale, and reading the empty string would turn
        // an explicit unset into a value nobody wrote anywhere.
        var values = Bind(Jobs(), "", environment: static _ => "").Values;

        Assert.Equal(1, values.GetValue<int>("jobs"));
        Assert.Equal(ValueSource.Default, values.GetSource("jobs"));
        Assert.False(values.WasSpecified("jobs"));
    }

    [Fact]
    public void AnOptionNothingSuppliesReportsNoSource()
    {
        var values = Bind(JobsWithoutDefault(), "").Values;

        Assert.Equal(ValueSource.None, values.GetSource("jobs"));
        Assert.False(values.TryGetRawValue("jobs", out _));
        Assert.Throws<InvalidOperationException>(() => values.GetValue<int>("jobs"));
    }

    [Fact]
    public void SourcesAreNeverMerged()
    {
        var values = Bind(Jobs(), "--jobs 4", environment: static _ => "2").Values;

        Assert.Equal(4, values.GetValue<int>("jobs"));
        Assert.Single(values.GetRawValues("jobs"));
    }

    // ---- Flags -----------------------------------------------------------------------------

    [Fact]
    public void AFlagBindsTrue()
    {
        var values = Bind(Color(), "--color").Values;

        Assert.True(values.GetValue<bool>("color"));
        Assert.Equal(1, values.GetOccurrenceCount("color"));
        Assert.Equal(ValueSource.CommandLine, values.GetSource("color"));
    }

    [Fact]
    public void ANegatedFlagBindsFalse()
    {
        Assert.False(Bind(Color(), "--no-color").Values.GetValue<bool>("color"));
    }

    [Fact]
    public void TheLastNegationWinsButBothOccurrencesCount()
    {
        var values = Bind(Color(), "--color --no-color").Values;

        Assert.False(values.GetValue<bool>("color"));
        Assert.Equal(2, values.GetOccurrenceCount("color"));
    }

    [Fact]
    public void ARepeatedNonRepeatableValueOptionBindsItsLastValue()
    {
        // The parser records every occurrence so a host can inspect them, but the value that
        // reaches the command is the last one: that is what makes `--jobs 2` after an alias or a
        // configuration preset an override rather than a silent no-op.
        var values = Bind(PlainJobs(), "--jobs 1 --jobs 2").Values;

        Assert.Equal(2, values.GetValue<int>("jobs"));
        Assert.Equal(2, values.GetOccurrenceCount("jobs"));
    }

    [Fact]
    public void ARepeatedShortFlagCounts()
    {
        var values = Bind(Verbose(), "-vvv").Values;

        Assert.Equal(3, values.GetOccurrenceCount("verbose"));
        Assert.True(values.GetValue<bool>("verbose"));
    }

    [Fact]
    public void AFlagDefaultBindsFromTheDefaultSource()
    {
        var values = Bind(ColorDefault(), "").Values;

        Assert.True(values.GetValue<bool>("color"));
        Assert.Equal(ValueSource.Default, values.GetSource("color"));
    }

    [Fact]
    public void AFlagReadsItsEnvironment()
    {
        Assert.True(Bind(ColorFromEnvironment(), "", environment: static _ => "1").Values.GetValue<bool>("color"));
        Assert.False(Bind(ColorFromEnvironment(), "", environment: static _ => "off").Values.GetValue<bool>("color"));
        Assert.Equal(ValueSource.EnvironmentVariable,
            Bind(ColorFromEnvironment(), "", environment: static _ => "1").Values.GetSource("color"));
    }

    [Fact]
    public void HasFlagReflectsTheBoundBoolean()
    {
        Assert.True(Bind(Color(), "--color").Values.HasFlag("color"));
        Assert.False(Bind(Color(), "--no-color").Values.HasFlag("color"));
        Assert.True(Bind(ColorDefault(), "").Values.HasFlag("color"));
        Assert.False(Bind(Jobs(), "--jobs 4").Values.HasFlag("jobs"));
    }

    // ---- Optional and multi-value ----------------------------------------------------------

    [Fact]
    public void AnOptionalValueWithoutATokenBindsTheDefaultFromTheCommandLine()
    {
        var values = Bind(Pager(), "--pager").Values;

        Assert.Equal("always", values.GetValue<string>("pager"));
        Assert.Equal(ValueSource.CommandLine, values.GetSource("pager"));
        Assert.True(values.WasSpecified("pager"));
    }

    [Fact]
    public void AnAbsentOptionalValueBindsTheDefaultFromTheDefaultSource()
    {
        var values = Bind(Pager(), "").Values;

        Assert.Equal("always", values.GetValue<string>("pager"));
        Assert.Equal(ValueSource.Default, values.GetSource("pager"));
        Assert.False(values.WasSpecified("pager"));

        // The two "always" cases differ only in source — that is the assertion that matters:
        // the user typed `--pager` and got a value they overrode, or typed nothing and got a
        // default the user can still override. Same value, different provenance.
    }

    [Fact]
    public void AnAttachedOptionalValueBindsItself()
    {
        Assert.Equal("never", Bind(Pager(), "--pager=never").Values.GetValue<string>("pager"));
    }

    [Fact]
    public void ManyValuesBindInOrder()
    {
        Assert.Equal(new[] { "a", "b" }, Bind(Exclude(), "--exclude a b").Values.GetValues<string>("exclude"));
    }

    [Fact]
    public void AnEnvironmentValueIsNotSplit()
    {
        // Splitting a multi-value option's delimiter is the host's convention, not the
        // framework's: what a separator means inside an environment variable is a decision for
        // whoever owns that variable, and guessing at one would mangle a path containing it.
        var values = Bind(ExcludeFromEnvironment(), "", environment: static _ => "a b").Values;

        Assert.Equal(new[] { "a b" }, values.GetValues<string>("exclude"));
        Assert.Equal(ValueSource.EnvironmentVariable, values.GetSource("exclude"));
    }

    [Fact]
    public void ARepeatableOptionAccumulates()
    {
        var values = Bind(Tag(), "--tag a --tag b").Values;

        Assert.Equal(new[] { "a", "b" }, values.GetValues<string>("tag"));
        Assert.Equal(2, values.GetOccurrenceCount("tag"));
    }

    // ---- Allowed values (RCL1006) ----------------------------------------------------------

    [Fact]
    public void AnAllowedValueBindsFine()
    {
        var result = Bind(Level(), "--level warn");

        Assert.Empty(result.Diagnostics);
        Assert.Equal("warn", result.Values.GetValue<string>("level"));
    }

    [Fact]
    public void AnAllowedValueMatchesIgnoringCaseAndBindsCanonically()
    {
        // A closed set is a vocabulary, not a spelling test: the user may type any case, and the
        // handler is handed the one spelling the author declared.
        var result = Bind(Level(), "--level WARN");

        Assert.Empty(result.Diagnostics);
        Assert.Equal("warn", result.Values.GetValue<string>("level"));
    }

    [Fact]
    public void ADisallowedValueReportsOneInvalidValue()
    {
        var result = Bind(Level(), "--level warm");
        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.Equal(DiagnosticCodes.InvalidValue, diagnostic.Code);
        Assert.Equal("level", diagnostic.Target);
        Assert.Equal(1, diagnostic.TokenIndex);
        Assert.Contains("warn", diagnostic.Suggestions);
    }

    [Fact]
    public void ADisallowedEnvironmentValueNamesItsOrigin()
    {
        // A complaint about a value the user cannot see in the line has to say where it came
        // from, or the message reads as nonsense about a line that looks fine.
        var result = Bind(LevelFromEnvironment(), "", environment: static _ => "warm");
        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.Equal(DiagnosticCodes.InvalidValue, diagnostic.Code);
        Assert.Null(diagnostic.TokenIndex);
        Assert.Contains("LEVEL", diagnostic.Message);
    }

    [Fact]
    public void AllowedValuesBypassTheConverter()
    {
        // The membership check runs before the converter, so a value outside the set is not
        // handed to the converter at all: the message has to be about the allowed set, not
        // about whether the text parses as an int.
        var result = Bind(IntChoice(), "--level 3");
        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.Equal(DiagnosticCodes.InvalidValue, diagnostic.Code);
        Assert.Contains("not one of", diagnostic.Message);
        Assert.DoesNotContain("whole number", diagnostic.Message);
    }

    // ---- Conversion failure and unknown type -----------------------------------------------

    [Fact]
    public void ABadValueReportsTheConverterPhrase()
    {
        var result = Bind(Jobs(), "--jobs x");
        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.Equal(DiagnosticCodes.InvalidValue, diagnostic.Code);
        Assert.Equal("jobs", diagnostic.Target);
        Assert.Equal(1, diagnostic.TokenIndex);
        Assert.Contains("whole number", diagnostic.Message);
        Assert.Empty(result.Values.GetRawValues("jobs"));
        Assert.False(result.Values.TryGetRawValue("jobs", out _));
    }

    [Fact]
    public void AnUnknownTypeIsReportedButStillBoundAsText()
    {
        // A plugin naming a type the host never registered must not be able to end the host's
        // process by throwing. The raw text is still bound as a string, so a handler that reads
        // it as text keeps working while the diagnostic stops the invocation.
        var result = Bind(UnknownType(), "--custom 42");
        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.Equal(DiagnosticCodes.UnknownValueType, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("42", result.Values.GetValue<string>("custom"));
    }

    // ---- Required, conflicts, dependencies -------------------------------------------------

    [Fact]
    public void AMissingRequiredOptionIsReported()
    {
        var result = Bind(RequiredUser(), "");
        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.Equal(DiagnosticCodes.MissingRequiredOption, diagnostic.Code);
        Assert.Equal("user", diagnostic.Target);
    }

    [Fact]
    public void ARequiredOptionMetFromTheEnvironmentIsNotReported()
    {
        // This is why the parser cannot report RCL1004 itself: a required value may legitimately
        // arrive from the environment or a configuration source, and only binding — the layer
        // that consults them — can know whether the requirement was met.
        var result = Bind(RequiredUserFromEnvironment(), "", environment: static _ => "bob");

        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void ATypedConflictIsReportedOnce()
    {
        var result = Bind(Conflict(), "--a 1 --b 2");

        // Exactly one, not one per direction: the two options are symmetrically at fault, and
        // saying so twice is noise.
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.ConflictingOptions, diagnostic.Code);
        Assert.Equal("a", diagnostic.Target);
    }

    [Fact]
    public void AnInheritedConflictIsNotReported()
    {
        // Conflicts are about what the user typed. A conflict between two inherited values is
        // not a mistake made on this line, and refusing to run over it would give the user no
        // way forward from the command line.
        var result = Bind(Conflict(), "--a 1", configuration: FakeConfiguration.Answering("b", "2"));

        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void AnUnsatisfiedDependencyIsReported()
    {
        var result = Bind(Dependency(), "--b 1");
        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.Equal(DiagnosticCodes.UnsatisfiedDependency, diagnostic.Code);
        Assert.Equal("b", diagnostic.Target);
    }

    [Fact]
    public void ADependencyMetFromAnySourceIsSatisfied()
    {
        // A dependency met by configuration or by a declared default is met: demanding it be
        // retyped would defeat the point of having a configuration file or a default.
        Assert.Empty(Bind(DependencyFromEnvironment(), "--b 1", environment: static _ => "5").Diagnostics);
        Assert.Empty(Bind(DependencyFromDefault(), "--b 1").Diagnostics);
    }

    // ---- Result plumbing -------------------------------------------------------------------

    [Fact]
    public void HasErrorsTracksBindingErrors()
    {
        Assert.True(Bind(Jobs(), "--jobs x").HasErrors);
        Assert.False(Bind(Jobs(), "--jobs 4").HasErrors);
    }

    [Fact]
    public void BindingDiagnosticsAreOnlyBindings()
    {
        // A line that also has a parse error leaves that diagnostic on the parse result and does
        // not duplicate it here: each stage reports what it knows, and a caller that wants
        // everything concatenates once rather than reading the same complaint twice.
        var parse = ArgumentParser.Parse(PlainJobs(), ["--nope"]);
        var result = ValueBinder.Bind(parse, NoEnvironment());

        Assert.Single(parse.Diagnostics);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void TokensAfterTheSeparatorReachUnparsedTokens()
    {
        Assert.Equal(new[] { "a", "b" }, Bind(PlainJobs(), "--jobs 4 -- a b").Values.UnparsedTokens);
    }

    [Fact]
    public void NamesListsOnlyBoundNames()
    {
        Assert.Equal(new[] { "jobs" }, Bind(TwoOptions(), "--jobs 4").Values.Names);
    }

    [Fact]
    public void BindingNullThrows()
    {
        Assert.Throws<ArgumentNullException>(() => ValueBinder.Bind(null!));
    }

    [Fact]
    public void GlobalOptionsReachBinding()
    {
        var result = Bind(Simple(), "--verbose", parser: ParserWithGlobalVerbose());

        Assert.True(result.Values.GetValue<bool>("verbose"));
        Assert.Equal(ValueSource.CommandLine, result.Values.GetSource("verbose"));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void ALocalOptionShadowsTheGlobalOne()
    {
        // The local declaration wins, which registration already warns about (RCL2006). Here the
        // global is a flag and the local takes an int, so which one won is visible in the type.
        var result = Bind(WithOwnVerbose(), "--verbose 3", parser: ParserWithGlobalVerbose());

        Assert.Equal(3, result.Values.GetValue<int>("verbose"));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void AnEnvironmentReaderFailureBecomesValueSourceFailed()
    {
        var result = Bind(Jobs(), string.Empty, environment: _ => throw new IOException("env unavailable"));

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.ValueSourceFailed, diagnostic.Code);
        Assert.Contains("JOBS", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("env unavailable", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AConfigurationSourceFailureBecomesValueSourceFailed()
    {
        var result = Bind(PlainJobs(), string.Empty, configuration: new ThrowingConfiguration());

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.ValueSourceFailed, diagnostic.Code);
        Assert.Contains("ThrowingConfiguration", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("config unavailable", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARequiredOptionWithAnOptionalValueNeedsAnActualValue()
    {
        var command = CommandBuilder.Create("host.build", "build")
            .Option("pager", option => option.TakesOptional(ValueTypeRef.String).Required())
            .Build();

        var result = Bind(command, "--pager");

        Assert.True(result.HasErrors);
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.MissingRequiredOption);
    }

    [Fact]
    public void ADependencyOnAnOptionalValueOptionIsNotMetByABareOption()
    {
        var command = CommandBuilder.Create("host.build", "build")
            .Option("a", option => option.TakesOptional(ValueTypeRef.String))
            .Option("b", option => option.Takes(ValueTypeRef.String).DependsOn("a"))
            .Build();

        var result = Bind(command, "--a --b 1");

        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.UnsatisfiedDependency);
    }

    [Fact]
    public void ARequiredOptionWithAnInvalidValueReportsOnlyTheConversionFailure()
    {
        var command = CommandBuilder.Create("host.build", "build")
            .Option("jobs", option => option.Takes(ValueTypeRef.Int32).Required())
            .Build();

        var result = Bind(command, "--jobs nope");

        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.InvalidValue);
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.MissingRequiredOption);
    }

    [Fact]
    public void ARequiredOptionWhoseSourceThrowsFallsThroughToItsDefaultWithoutMissingRequired()
    {
        var command = CommandBuilder.Create("host.build", "build")
            .Option("jobs", option => option.Takes(ValueTypeRef.Int32).FromEnvironment("JOBS").Default("1").Required())
            .Build();

        var result = Bind(command, string.Empty, environment: _ => throw new IOException("env unavailable"));

        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(DiagnosticCodes.ValueSourceFailed, diagnostic.Code);
        Assert.Equal(1, result.Values.GetValueOrDefault<int>("jobs"));
    }

    // ---- Fixtures --------------------------------------------------------------------------

    private static BindingResult Bind(
        CommandDescriptor command,
        string arguments,
        Func<string, string?>? environment = null,
        IConfigurationSource? configuration = null,
        ParserOptions? parser = null)
    {
        var options = new BindingOptions
        {
            EnvironmentVariableReader = environment ?? (static _ => null),
            ConfigurationSources = configuration is null ? [] : [configuration],
        };

        var parse = ArgumentParser.Parse(command, arguments is { Length: 0 } ? Array.Empty<string>() : arguments.Split(' '), parser);
        return ValueBinder.Bind(parse, options);
    }

    private static BindingOptions NoEnvironment(IConfigurationSource? configuration = null)
        => new()
        {
            EnvironmentVariableReader = static _ => null,
            ConfigurationSources = configuration is null ? [] : [configuration],
        };

    private static ParserOptions ParserWithGlobalVerbose()
        => new() { GlobalOptions = [OptionBuilder.Create("verbose").Short('v').Build()] };

    private static CommandDescriptor Jobs()
        => CommandBuilder.Create("host.build", "build")
            .Option("jobs", option => option.Short('j').Takes(ValueTypeRef.Int32).FromEnvironment("JOBS").Default("1"))
            .Build();

    private static CommandDescriptor JobsWithoutDefault()
        => CommandBuilder.Create("host.build", "build")
            .Option("jobs", option => option.Short('j').Takes(ValueTypeRef.Int32).FromEnvironment("JOBS"))
            .Build();

    private static CommandDescriptor PlainJobs()
        => CommandBuilder.Create("host.build", "build")
            .Option("jobs", option => option.Takes(ValueTypeRef.Int32))
            .Build();

    private static CommandDescriptor Color()
        => CommandBuilder.Create("host.build", "build")
            .Option("color", option => option.Negatable())
            .Build();

    private static CommandDescriptor ColorDefault()
        => CommandBuilder.Create("host.build", "build")
            .Option("color", option => option.Negatable().Default("true"))
            .Build();

    private static CommandDescriptor ColorFromEnvironment()
        => CommandBuilder.Create("host.build", "build")
            .Option("color", option => option.Negatable().FromEnvironment("COLOR"))
            .Build();

    private static CommandDescriptor Verbose()
        => CommandBuilder.Create("host.build", "build")
            .Option("verbose", option => option.Short('v').Repeatable())
            .Build();

    private static CommandDescriptor Pager()
        => CommandBuilder.Create("host.build", "build")
            .Option("pager", option => option.TakesOptional(ValueTypeRef.String).Default("always"))
            .Build();

    private static CommandDescriptor Exclude()
        => CommandBuilder.Create("host.build", "build")
            .Option("exclude", option => option.TakesMany(ValueTypeRef.String))
            .Build();

    private static CommandDescriptor ExcludeFromEnvironment()
        => CommandBuilder.Create("host.build", "build")
            .Option("exclude", option => option.TakesMany(ValueTypeRef.String).FromEnvironment("EXCLUDE"))
            .Build();

    private static CommandDescriptor Tag()
        => CommandBuilder.Create("host.build", "build")
            .Option("tag", option => option.Takes(ValueTypeRef.String).Repeatable())
            .Build();

    private static CommandDescriptor Level()
        => CommandBuilder.Create("host.build", "build")
            .Option("level", option => option.Takes(ValueTypeRef.String).AllowedValues("debug", "info", "warn"))
            .Build();

    private static CommandDescriptor LevelFromEnvironment()
        => CommandBuilder.Create("host.build", "build")
            .Option("level", option => option.Takes(ValueTypeRef.String).AllowedValues("debug", "info", "warn").FromEnvironment("LEVEL"))
            .Build();

    private static CommandDescriptor IntChoice()
        => CommandBuilder.Create("host.build", "build")
            .Option("level", option => option.Takes(ValueTypeRef.Int32).AllowedValues("1", "2"))
            .Build();

    private static CommandDescriptor UnknownType()
        => CommandBuilder.Create("host.build", "build")
            .Option("custom", option => option.Takes("nonesuch"))
            .Build();

    private static CommandDescriptor RequiredUser()
        => CommandBuilder.Create("host.build", "build")
            .Option("user", option => option.Takes(ValueTypeRef.String).Required())
            .Build();

    private static CommandDescriptor RequiredUserFromEnvironment()
        => CommandBuilder.Create("host.build", "build")
            .Option("user", option => option.Takes(ValueTypeRef.String).Required().FromEnvironment("USER"))
            .Build();

    private static CommandDescriptor Conflict()
        => CommandBuilder.Create("host.build", "build")
            .Option("a", option => option.Takes(ValueTypeRef.String).ConflictsWith("b"))
            .Option("b", option => option.Takes(ValueTypeRef.String))
            .Build();

    private static CommandDescriptor Dependency()
        => CommandBuilder.Create("host.build", "build")
            .Option("b", option => option.Takes(ValueTypeRef.String).DependsOn("a"))
            .Option("a", option => option.Takes(ValueTypeRef.String))
            .Build();

    private static CommandDescriptor DependencyFromEnvironment()
        => CommandBuilder.Create("host.build", "build")
            .Option("b", option => option.Takes(ValueTypeRef.String).DependsOn("a"))
            .Option("a", option => option.Takes(ValueTypeRef.String).FromEnvironment("A"))
            .Build();

    private static CommandDescriptor DependencyFromDefault()
        => CommandBuilder.Create("host.build", "build")
            .Option("b", option => option.Takes(ValueTypeRef.String).DependsOn("a"))
            .Option("a", option => option.Takes(ValueTypeRef.String).Default("x"))
            .Build();

    private static CommandDescriptor TwoOptions()
        => CommandBuilder.Create("host.build", "build")
            .Option("jobs", option => option.Takes(ValueTypeRef.Int32))
            .Option("pager", option => option.Takes(ValueTypeRef.String))
            .Build();

    private static CommandDescriptor Simple()
        => CommandBuilder.Create("host.build", "build").Build();

    private static CommandDescriptor WithOwnVerbose()
        => CommandBuilder.Create("host.build", "build")
            .Option("verbose", option => option.Takes(ValueTypeRef.Int32))
            .Build();

    private sealed class ThrowingConfiguration : IConfigurationSource
    {
        public bool TryGetValue(ImmutableArray<string> commandPath, string optionName, out string? value)
            => throw new InvalidOperationException("config unavailable");
    }

    /// <summary>
    /// An in-memory <see cref="IConfigurationSource"/> answering a fixed set of option names,
    /// so that the configuration branch of the precedence chain is testable hermetically.
    /// </summary>
    private sealed class FakeConfiguration : IConfigurationSource
    {
        private readonly IReadOnlyDictionary<string, string> _values;

        private FakeConfiguration(IReadOnlyDictionary<string, string> values) => _values = values;

        public static FakeConfiguration Answering(string option, string value)
            => new(new Dictionary<string, string>(StringComparer.Ordinal) { [option] = value });

        public bool TryGetValue(ImmutableArray<string> commandPath, string optionName, out string? value)
        {
            if (_values.TryGetValue(optionName, out var configured))
            {
                value = configured;
                return true;
            }

            value = null;
            return false;
        }
    }
}
