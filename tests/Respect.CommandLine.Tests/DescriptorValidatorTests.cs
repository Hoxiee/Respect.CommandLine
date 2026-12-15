using System.Collections.Immutable;
using System.Diagnostics;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers <see cref="DescriptorValidator"/> rule by rule.
/// </summary>
/// <remarks>
/// Every rule here exists because the declaration it rejects has no unambiguous reading. The
/// tests are written one per rule, with a positive case alongside, because the value of the
/// validator is entirely in where it draws that line: a rule that fires on a legal descriptor
/// blocks a plugin author for no reason, and one that misses an illegal descriptor moves the
/// failure to a parse that will look inexplicable.
/// </remarks>
public sealed class DescriptorValidatorTests
{
    [Fact]
    public void NullDescriptorIsRejected()
        => Assert.Throws<ArgumentNullException>(() => DescriptorValidator.Validate(null!));

    [Fact]
    public void NullEntriesAreReportedAsDiagnosticsInsteadOfThrowing()
    {
        var result = DescriptorValidator.Validate(
            new CommandDescriptor
            {
                Id = new CommandId("acme.broken"),
                Name = "broken",
                Options = [null!],
                Arguments = [null!],
                Subcommands = [null!],
                Examples = [null!],
            });

        Assert.False(result.IsValid);
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("null option", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("null argument", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("null subcommand", StringComparison.Ordinal));
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("null example", StringComparison.Ordinal));
    }

    [Fact]
    public void OptionAndArgumentSharingANameIsRejected()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("target", option => option.Takes(ValueTypeRef.String))
            .Argument("target", argument => argument.Required())
            .Build();

        var result = DescriptorValidator.Validate(command);
        var diagnostic = Assert.Single(result.Diagnostics, item => item.Code == DiagnosticCodes.InvalidDescriptor);

        Assert.False(result.IsValid);
        Assert.Contains("shadow", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MinimalCommandIsValid()
    {
        var result = DescriptorValidator.Validate(
            new CommandDescriptor { Id = new CommandId("acme.build"), Name = "build" });

        Assert.True(result.IsValid);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(string.Empty, result.ToMessage());
    }

    [Fact]
    public void RealisticCommandIsValid()
    {
        var result = DescriptorValidator.Validate(CommandBuilder.Create("acme.build", "build")
            .Alias("b")
            .Summary("Compiles the project")
            .Option("output", o => o.Short('o').Takes(ValueTypeRef.Path).Default("bin"))
            .Option("jobs", o => o.Short('j').Takes(ValueTypeRef.Int32).ConflictsWith("serial"))
            .Option("serial", o => o.ConflictsWith("jobs"))
            .Option("verbose", o => o.Short('v').Repeatable())
            .Option("optimize", o => o.Negatable())
            .Option("colour", o => o.Takes(ValueTypeRef.String).AllowedValues("always", "never", "auto").Default("auto"))
            .Option("sign", o => o.Takes(ValueTypeRef.Path).DependsOn("output"))
            .Argument("files", a => a.OfType(ValueTypeRef.Path).Many(0))
            .Build());

        Assert.True(result.IsValid);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void MissingIdIsAnError()
    {
        // Reachable from JSON and from a hand-written descriptor: Id is required by the compiler,
        // but a default CommandId satisfies that and still names nothing.
        var result = DescriptorValidator.Validate(new CommandDescriptor { Id = default, Name = "build" });

        Assert.False(result.IsValid);
        Assert.Contains("has no id", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("b")]
    [InlineData("build")]
    [InlineData("build-all")]
    [InlineData("x2")]
    [InlineData("7z")]
    public void WellFormedNamesAreAccepted(string name)
        => Assert.True(DescriptorValidator.Validate(Command(name)).IsValid);

    [Theory]
    [InlineData("")]
    [InlineData("-build")]
    [InlineData("Build")]
    [InlineData("buildAll")]
    [InlineData("build-")]
    [InlineData("bu--ild")]
    [InlineData("build all")]
    [InlineData("build_all")]
    [InlineData("сборка")]
    public void MalformedNamesAreRejected(string name)
    {
        var result = DescriptorValidator.Validate(Command(name));

        Assert.False(result.IsValid);
        Assert.Contains("Command name", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedAliasIsAnError()
    {
        var result = DescriptorValidator.Validate(Command("build") with { Aliases = ["Build"] });

        Assert.False(result.IsValid);
        Assert.Contains("alias 'Build'", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AliasRepeatingTheCommandNameIsAnError()
    {
        var result = DescriptorValidator.Validate(Command("build") with { Aliases = ["build"] });

        Assert.False(result.IsValid);
        Assert.Contains("more than once", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DeprecationWithoutAMessageIsOnlyAWarning()
    {
        var result = DescriptorValidator.Validate(
            Command("build") with { Visibility = CommandVisibility.Deprecated });

        // A warning describes a descriptor that works but will read badly to a user. Treating it
        // as an error would make a plugin fail to load over its help text.
        Assert.True(result.IsValid);
        Assert.Equal(DiagnosticSeverity.Warning, Assert.Single(result.Diagnostics).Severity);
    }

    [Fact]
    public void DeprecationWithAMessageIsClean()
        => Assert.Empty(DescriptorValidator.Validate(CommandBuilder.Create("acme.old", "old")
            .Deprecated("Use 'new' instead.")
            .Build()).Diagnostics);

    [Fact]
    public void ATreeNestedDeeperThanThirtyTwoIsRefusedRatherThanOverflowingTheStack()
    {
        // A cyclic or absurdly deep tree is data a hand-built descriptor can carry — JSON
        // cannot express it, but nothing stops a builder from nesting one command inside
        // itself. Without a bound the walk here recurses until the stack goes, before the
        // catalog builder's own MaxDepth is ever reached; with it the walk stops and says where.
        var deep = CommandDescriptorAtDepth(40);
        var result = DescriptorValidator.Validate(deep);
        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.False(result.IsValid);
        Assert.Equal(DiagnosticCodes.InvalidDescriptor, diagnostic.Code);
        Assert.Contains("more than 32 deep", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATreeExactlyThirtyTwoDeepIsValid()
    {
        // The bound itself must not eat a legal tree: 32 levels is what the catalog builder
        // places, so validation has to accept exactly that and no more. CommandAtDepth(31)
        // builds a chain of 32 descriptors — the root plus 31 nested — whose deepest node sits
        // at level 32, the last one the builder keeps.
        var deep = CommandDescriptorAtDepth(31);

        Assert.True(DescriptorValidator.Validate(deep).IsValid);
    }

    [Fact]
    public void AWideTreeIsBoundedByCountEvenThoughEveryNodeIsWithinTheDepthLimit()
    {
        // The depth bound is not a bound on the work. A descriptor is a value, so one subtree
        // shared between every branch describes a command for every path through it: this graph
        // is fourteen levels of three, forty-odd objects, and seven million paths, none
        // of them nested past 32. Before the count was bounded, validating it took seconds and
        // grew by a factor of three per level added, which is a denial of service that fits in a
        // plugin manifest.
        var wide = SharedSubtree(depth: 14, fanout: 3);
        var started = Stopwatch.StartNew();
        var result = DescriptorValidator.Validate(wide);

        started.Stop();

        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.False(result.IsValid);
        Assert.Equal(DiagnosticCodes.CommandTreeTooLarge, diagnostic.Code);
        Assert.Contains("more than 10000 commands", diagnostic.Message, StringComparison.Ordinal);

        // Generous, because a test machine under load is not a benchmark; the point is that the
        // walk is bounded at all, and an unbounded one is three orders of magnitude past this.
        Assert.True(started.ElapsedMilliseconds < 2000, $"validation took {started.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void ATreeUnderTheCountLimitIsValidatedInFull()
    {
        // Eight levels of three is 9841 commands, which lands just under the bound. That is the
        // edge worth pinning: a bound that is off by a level would refuse this, and no tree a real
        // program grows into should ever be refused.
        var result = DescriptorValidator.Validate(SharedSubtree(depth: 8, fanout: 3));

        Assert.Empty(result.Diagnostics);
    }

    /// <summary>
    /// Builds a tree <paramref name="depth"/> levels deep whose every node has
    /// <paramref name="fanout"/> children, sharing one subtree object per level.
    /// </summary>
    /// <remarks>
    /// The sharing is the point: the object graph is linear in the depth while the tree it
    /// describes is exponential, which is exactly the shape a size bound has to survive.
    /// </remarks>
    private static CommandDescriptor SharedSubtree(int depth, int fanout)
    {
        var level = new CommandDescriptor { Id = new CommandId("wide.leaf"), Name = "leaf" };

        for (var d = 0; d < depth; d++)
        {
            var children = new CommandDescriptor[fanout];

            for (var k = 0; k < fanout; k++)
            {
                // Distinct names, because two subcommands answering to one name is a different
                // diagnostic and would mask the one under test.
                children[k] = level with { Name = "c" + k };
            }

            level = new CommandDescriptor
            {
                Id = new CommandId($"wide.n{d}"),
                Name = $"n{d}",
                Subcommands = [.. children],
            };
        }

        return level;
    }

    /// <summary>
    /// Builds a chain of nested subcommands <paramref name="depth"/> levels deep.
    /// </summary>
    private static CommandDescriptor CommandDescriptorAtDepth(int depth)
    {
        var leaf = new CommandDescriptor { Id = new CommandId("deep.leaf"), Name = "leaf" };

        for (var level = depth - 1; level >= 0; level--)
        {
            leaf = new CommandDescriptor
            {
                Id = new CommandId($"deep.d{level}"),
                Name = $"d{level}",
                Subcommands = [leaf],
            };
        }

        return leaf;
    }

    [Theory]
    [InlineData("help")]
    [InlineData("version")]
    public void ReservedOptionNamesAreRejected(string name)
    {
        var result = DescriptorValidator.Validate(WithOptions(OptionBuilder.Create(name)));

        Assert.False(result.IsValid);
        Assert.Contains("reserved by the engine", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateOptionNameIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("force"),
            OptionBuilder.Create("force")));

        Assert.False(result.IsValid);
        Assert.Contains(
            "declares more than one option answering to '--force'",
            Assert.Single(result.Diagnostics).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void OptionRepeatingItsOwnNameAsAnAliasIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(OptionBuilder.Create("force").Alias("force")));

        Assert.False(result.IsValid);
        Assert.Contains(
            "declares the name '--force' more than once",
            Assert.Single(result.Diagnostics).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void OptionAliasCollidingWithAnotherOptionIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("force"),
            OptionBuilder.Create("overwrite").Alias("force")));

        Assert.False(result.IsValid);
        Assert.Contains("both answer to '--force'", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NegatedFormCollidingWithAnotherOptionIsAnError()
    {
        // --no-optimize would resolve to two different options. This one is easy to write by
        // accident and impossible to spot in a parse failure.
        var result = DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("optimize").Negatable(),
            OptionBuilder.Create("no-optimize")));

        Assert.False(result.IsValid);
        Assert.Contains("--no-optimize", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NegatedFormNotCollidingIsClean()
        => Assert.Empty(DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("optimize").Negatable(),
            OptionBuilder.Create("colour").Negatable())).Diagnostics);

    [Theory]
    [InlineData('=')]
    [InlineData('-')]
    [InlineData('#')]
    [InlineData(' ')]
    public void MalformedShortNameIsAnError(char shortName)
    {
        var result = DescriptorValidator.Validate(WithOptions(OptionBuilder.Create("force").Short(shortName)));

        Assert.False(result.IsValid);
        Assert.Contains("not an ASCII letter or digit", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateShortNameIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("force").Short('f'),
            OptionBuilder.Create("follow").Short('f')));

        Assert.False(result.IsValid);
        Assert.Contains("short name '-f'", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FlagWithANonBooleanTypeIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(OptionBuilder.Create("jobs").OfType(ValueTypeRef.Int32)));

        Assert.False(result.IsValid);
        Assert.Contains("consumes no values but declares type 'int'", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void BooleanRequiringAnExplicitValueIsOnlyAWarning()
    {
        var result = DescriptorValidator.Validate(WithOptions(OptionBuilder.Create("force").Takes(ValueTypeRef.Boolean)));

        Assert.True(result.IsValid);
        Assert.Contains("SupportsNegation", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NegationOnAValueOptionIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("output").Takes(ValueTypeRef.Path).Negatable()));

        Assert.False(result.IsValid);
        Assert.Contains("Negation only has a meaning for a flag", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredOptionWithADefaultIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("output").Takes(ValueTypeRef.Path).Required().Default("bin")));

        Assert.False(result.IsValid);
        Assert.Contains("required and also has a default", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredFlagIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(OptionBuilder.Create("force").Required()));

        Assert.False(result.IsValid);
        Assert.Contains("required flag", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AllowedValuesOnAFlagIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("colour").AllowedValues("always", "never")));

        Assert.False(result.IsValid);
        Assert.Contains("AllowedValues but consumes no value", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RepeatedAllowedValueIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("colour").Takes(ValueTypeRef.String).AllowedValues("always", "always")));

        Assert.False(result.IsValid);
        Assert.Contains("twice in AllowedValues", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultOutsideAllowedValuesIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("colour").Takes(ValueTypeRef.String).AllowedValues("always", "never").Default("auto")));

        Assert.False(result.IsValid);
        Assert.Contains("not among its allowed values", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SelfConflictIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(OptionBuilder.Create("force").ConflictsWith("force")));

        Assert.False(result.IsValid);
        Assert.Contains("lists itself in ConflictsWith", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ConflictWithAnUndeclaredOptionIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(OptionBuilder.Create("force").ConflictsWith("serial")));

        Assert.False(result.IsValid);
        Assert.Contains("which 'build' does not declare", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SelfDependencyIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(OptionBuilder.Create("force").DependsOn("force")));

        Assert.False(result.IsValid);
        Assert.Contains("lists itself in DependsOn", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DependencyOnAnUndeclaredOptionIsAnError()
    {
        var result = DescriptorValidator.Validate(WithOptions(OptionBuilder.Create("sign").DependsOn("output")));

        Assert.False(result.IsValid);
        Assert.Contains("depends on 'output'", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CrossReferenceToALaterOptionResolves()
    {
        // Declaration order must not decide whether a reference is valid; the validator makes a
        // second pass for exactly this.
        var result = DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("force").ConflictsWith("serial"),
            OptionBuilder.Create("serial")));

        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void CrossReferenceToAnAliasResolves()
        => Assert.Empty(DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("force").ConflictsWith("safe"),
            OptionBuilder.Create("careful").Alias("safe"))).Diagnostics);

    [Fact]
    public void DuplicateArgumentNameIsAnError()
    {
        var result = DescriptorValidator.Validate(Command("build") with
        {
            Arguments = [Argument("file"), Argument("file")],
        });

        Assert.False(result.IsValid);
        Assert.Contains("more than once", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void VariadicArgumentBeforeAnotherIsAnError()
    {
        var result = DescriptorValidator.Validate(Command("build") with
        {
            Arguments = [Argument("files") with { Arity = Arity.OneOrMore }, Argument("output")],
        });

        Assert.False(result.IsValid);
        Assert.Contains("is not last", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void VariadicArgumentLastIsClean()
        => Assert.Empty(DescriptorValidator.Validate(Command("build") with
        {
            Arguments = [Argument("output"), Argument("files") with { Arity = Arity.OneOrMore }],
        }).Diagnostics);

    [Fact]
    public void RequiredArgumentAfterAnOptionalOneIsAnError()
    {
        var result = DescriptorValidator.Validate(Command("build") with
        {
            Arguments = [Argument("project") with { Arity = Arity.ZeroOrOne }, Argument("output")],
        });

        Assert.False(result.IsValid);
        Assert.Contains("follows an optional argument", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ArgumentDefaultOutsideAllowedValuesIsAnError()
    {
        var result = DescriptorValidator.Validate(Command("build") with
        {
            Arguments = [Argument("mode") with { AllowedValues = ["debug", "release"], DefaultValue = "fast" }],
        });

        Assert.False(result.IsValid);
        Assert.Contains("not among its allowed values", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SubcommandsAlongsideArgumentsIsAnError()
    {
        var result = DescriptorValidator.Validate(Command("build") with
        {
            Arguments = [Argument("project")],
            Subcommands = [Command("wasm")],
        });

        Assert.False(result.IsValid);
        Assert.Contains("both subcommands and positional arguments", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DuplicateSubcommandNameIsAnError()
    {
        var result = DescriptorValidator.Validate(Command("build") with
        {
            Subcommands =
            [
                new CommandDescriptor { Id = new CommandId("acme.build.wasm"), Name = "wasm" },
                new CommandDescriptor { Id = new CommandId("acme.build.wasm2"), Name = "wasm" },
            ],
        });

        Assert.False(result.IsValid);
        Assert.Contains("more than one subcommand answering to 'wasm'", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SubcommandAliasCollidingWithASiblingNameIsAnError()
    {
        var result = DescriptorValidator.Validate(Command("build") with
        {
            Subcommands =
            [
                new CommandDescriptor { Id = new CommandId("acme.build.wasm"), Name = "wasm" },
                new CommandDescriptor { Id = new CommandId("acme.build.native"), Name = "native", Aliases = ["wasm"] },
            ],
        });

        Assert.False(result.IsValid);
        Assert.Contains("more than one subcommand answering to 'wasm'", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SubcommandsAreValidatedRecursivelyAndReportedByPath()
    {
        var result = DescriptorValidator.Validate(CommandBuilder.Create("acme.build", "build")
            .Subcommand("acme.build.wasm", "wasm", wasm => wasm
                .Subcommand("acme.build.wasm.publish", "publish", publish => publish
                    .Option("force", o => o.Short('f'))
                    .Option("follow", o => o.Short('f'))))
            .Build());

        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.False(result.IsValid);
        Assert.Contains("build wasm publish", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal("follow", diagnostic.Target);
    }

    [Fact]
    public void EveryProblemIsReportedInOnePass()
    {
        // Reporting only the first problem would make fixing a descriptor a game of whack-a-mole.
        var result = DescriptorValidator.Validate(Command("Build") with
        {
            Options = [OptionBuilder.Create("force").Short('f'), OptionBuilder.Create("follow").Short('f')],
        });

        Assert.Equal(2, result.Diagnostics.Length);
        Assert.All(result.Diagnostics, d => Assert.Equal(DiagnosticCodes.InvalidDescriptor, d.Code));

        var message = result.ToMessage();
        Assert.Equal(2, message.Split(Environment.NewLine).Length);
        Assert.Contains(DiagnosticCodes.InvalidDescriptor, message, StringComparison.Ordinal);
    }

    [Fact]
    public void AllowedValuesDifferingOnlyInCaseIsAnError()
    {
        // The binder matches a closed set ignoring case, so two entries that differ only in case
        // are the same choice: listing both is the same mistake as listing one twice.
        var result = DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("colour").Takes(ValueTypeRef.String).AllowedValues("always", "ALWAYS")));

        Assert.False(result.IsValid);
        Assert.Contains("twice in AllowedValues", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultDifferingOnlyInCaseFromAnAllowedValueIsFine()
    {
        // The default is accepted the way the command line would be: by the same case-insensitive
        // membership the binder applies.
        var result = DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("colour").Takes(ValueTypeRef.String).AllowedValues("always", "never").Default("ALWAYS")));

        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void AllowedValuesAlongsideACompletionHintWarns()
    {
        // A closed set is authoritative for completion, so the hint could never be consulted. Legal,
        // but almost certainly a mistake, and worth saying out loud.
        var result = DescriptorValidator.Validate(WithOptions(
            OptionBuilder.Create("colour").Takes(ValueTypeRef.String).AllowedValues("always", "never").CompletesFiles()));

        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.True(result.IsValid);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("never consulted", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ArgumentAllowedValuesAlongsideACompletionHintWarns()
    {
        var result = DescriptorValidator.Validate(Command("build") with
        {
            Arguments =
            [
                Argument("mode") with
                {
                    AllowedValues = ["debug", "release"],
                    Completion = new CompletionHint { Kind = CompletionKind.Custom, Provider = "configs" },
                },
            ],
        });

        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.True(result.IsValid);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("never consulted", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ArgumentAllowedValuesDifferingOnlyInCaseIsAnError()
    {
        // Mirror of the option-side rule: the binder matches an operand's closed set ignoring case,
        // so two entries differing only in case are one duplicate.
        var result = DescriptorValidator.Validate(Command("build") with
        {
            Arguments = [Argument("mode") with { AllowedValues = ["always", "ALWAYS"] }],
        });

        Assert.False(result.IsValid);
        Assert.Contains("twice in AllowedValues", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ArgumentDefaultDifferingOnlyInCaseFromAnAllowedValueIsFine()
    {
        // An operand default is accepted by the same case-insensitive membership the binder applies.
        var result = DescriptorValidator.Validate(Command("build") with
        {
            Arguments = [Argument("mode") with { AllowedValues = ["always", "never"], DefaultValue = "ALWAYS" }],
        });

        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void NullOptionBeforeAValidOptionIsReportedWithoutThrowing()
    {
        var result = DescriptorValidator.Validate(new CommandDescriptor
        {
            Id = new CommandId("acme.broken"),
            Name = "broken",
            Options = [null!, new OptionDescriptor { Name = "ok" }],
        });

        Assert.False(result.IsValid);
        Assert.Contains(result.Diagnostics,
            diagnostic => diagnostic.Message.Contains("null option", StringComparison.Ordinal));
    }

    [Fact]
    public void CompletionFilePatternWithShellQualifierSyntaxIsRejected()
    {
        var result = DescriptorValidator.Validate(WithOptions(new OptionDescriptor
        {
            Name = "output",
            Arity = Arity.ExactlyOne,
            ValueType = ValueTypeRef.Path,
            Completion = new CompletionHint
            {
                Kind = CompletionKind.File,
                FilePattern = "*.cs(e:touch pwned)",
            },
        }));

        Assert.False(result.IsValid);
        Assert.Contains(result.Diagnostics,
            diagnostic => diagnostic.Message.Contains("file pattern", StringComparison.Ordinal));
    }

    [Fact]
    public void NormalCompletionFilePatternIsAccepted()
    {
        var result = DescriptorValidator.Validate(WithOptions(new OptionDescriptor
        {
            Name = "output",
            Arity = Arity.ExactlyOne,
            ValueType = ValueTypeRef.Path,
            Completion = new CompletionHint
            {
                Kind = CompletionKind.File,
                FilePattern = "*.cs",
            },
        }));

        Assert.True(result.IsValid);
        Assert.Empty(result.Diagnostics);
    }

    private static CommandDescriptor Command(string name)
        => new() { Id = new CommandId("acme.build"), Name = name };

    private static ArgumentDescriptor Argument(string name) => new() { Name = name };

    private static CommandDescriptor WithOptions(params OptionDescriptor[] options)
        => Command("build") with { Options = [.. options] };
}
