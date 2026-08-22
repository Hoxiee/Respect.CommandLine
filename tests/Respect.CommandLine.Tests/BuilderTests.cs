using System.Collections.Immutable;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Checks that the fluent builders are sugar and nothing else.
/// </summary>
/// <remarks>
/// The builders exist so that declaring a command reads well; they must not become a second
/// source of truth about what a descriptor is. Each test therefore compares a built descriptor
/// against the record written out by hand, rather than asserting on individual members: if a
/// builder ever starts inferring, defaulting, or normalizing something on its own, a descriptor
/// deserialized from JSON would no longer behave like one written through the builder, and these
/// comparisons are what would catch it.
/// </remarks>
public sealed class BuilderTests
{
    [Fact]
    public void PlainCommandMatchesTheMinimalRecord()
        => Assert.Equal(
            new CommandDescriptor { Id = new CommandId("acme.build"), Name = "build" },
            CommandBuilder.Create("acme.build", "build").Build());

    [Fact]
    public void PlainOptionMatchesTheMinimalRecord()
        => Assert.Equal(new OptionDescriptor { Name = "force" }, OptionBuilder.Create("force").Build());

    [Fact]
    public void PlainArgumentMatchesTheMinimalRecord()
        => Assert.Equal(new ArgumentDescriptor { Name = "project" }, ArgumentBuilder.Create("project").Build());

    [Fact]
    public void EveryOptionMemberMatchesTheRecord()
    {
        var built = OptionBuilder.Create("output")
            .Short('o')
            .Alias("out-dir", "dest")
            .Summary("Write generated files to DIR")
            .Description("Created if it does not exist.")
            .Takes(ValueTypeRef.Path)
            .Repeatable()
            .ValueName("DIR")
            .Default("bin")
            .Required()
            .Hidden()
            .FromEnvironment("ACME_OUTPUT")
            .AllowedValues("bin", "obj")
            .ConflictsWith("in-place")
            .DependsOn("project")
            .Negatable()
            .CompletesDirectories()
            .Since("0.1.0")
            .Build();

        // Deliberately an incoherent option — Required with a Default, Negatable with a value.
        // The builder's job is to construct what it was told to; DescriptorValidator is what
        // decides whether the result is legal, and it is the only thing that decides.
        Assert.Equal(
            new OptionDescriptor
            {
                Name = "output",
                Short = 'o',
                Aliases = ["out-dir", "dest"],
                Summary = "Write generated files to DIR",
                Description = "Created if it does not exist.",
                ValueType = ValueTypeRef.Path,
                Arity = Arity.ExactlyOne,
                Repeatable = true,
                ValueName = "DIR",
                DefaultValue = "bin",
                Required = true,
                Hidden = true,
                EnvironmentVariable = "ACME_OUTPUT",
                AllowedValues = ["bin", "obj"],
                ConflictsWith = ["in-place"],
                DependsOn = ["project"],
                SupportsNegation = true,
                Completion = new CompletionHint { Kind = CompletionKind.Directory },
                Since = "0.1.0",
            },
            built);
    }

    [Fact]
    public void EveryArgumentMemberMatchesTheRecord()
    {
        var built = ArgumentBuilder.Create("files")
            .Summary("The files to compile")
            .Description("Globs are expanded by the shell.")
            .OfType(ValueTypeRef.Path)
            .Many(2, 5)
            .ValueName("FILE")
            .Default("src")
            .AllowedValues("src", "lib")
            .CompletesFiles("*.acme")
            .Since("0.1.0")
            .Build();

        Assert.Equal(
            new ArgumentDescriptor
            {
                Name = "files",
                Summary = "The files to compile",
                Description = "Globs are expanded by the shell.",
                ValueType = ValueTypeRef.Path,
                Arity = new Arity(2, 5),
                ValueName = "FILE",
                DefaultValue = "src",
                AllowedValues = ["src", "lib"],
                Completion = new CompletionHint { Kind = CompletionKind.File, FilePattern = "*.acme" },
                Since = "0.1.0",
            },
            built);
    }

    [Fact]
    public void EveryCommandMemberMatchesTheRecord()
    {
        var built = CommandBuilder.Create("acme.build", "build")
            .Alias("b", "compile")
            .Summary("Compiles the project")
            .Description("A longer description.")
            .Option("force")
            .Argument("project")
            .Example("acme build", "Build the current project")
            .Deprecated("Use 'acme make' instead.")
            .Since("0.1.0")
            .Metadata("category", "development")
            .Build();

        Assert.Equal(
            new CommandDescriptor
            {
                Id = new CommandId("acme.build"),
                Name = "build",
                Aliases = ["b", "compile"],
                Summary = "Compiles the project",
                Description = "A longer description.",
                Options = [new OptionDescriptor { Name = "force" }],
                Arguments = [new ArgumentDescriptor { Name = "project" }],
                Examples =
                [
                    new ExampleDescriptor { CommandLine = "acme build", Description = "Build the current project" },
                ],
                Visibility = CommandVisibility.Deprecated,
                DeprecationMessage = "Use 'acme make' instead.",
                Since = "0.1.0",
                Metadata = ImmutableDictionary<string, string>.Empty
                    .Add("category", "development"),
            },
            built);
    }

    [Fact]
    public void HiddenSetsVisibilityWithoutADeprecationMessage()
    {
        var built = CommandBuilder.Create("acme.dump", "dump").Hidden().Build();

        Assert.Equal(CommandVisibility.Hidden, built.Visibility);
        Assert.Null(built.DeprecationMessage);
    }

    [Fact]
    public void FlagIsExactlyAnUnconfiguredOption()
        => Assert.Equal(
            CommandBuilder.Create("acme.build").Option("verbose", o => o.Short('v').Summary("Say more")).Build(),
            CommandBuilder.Create("acme.build").Flag("verbose", 'v', "Say more").Build());

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(0, 1)]
    public void ValueShapeMethodsSetArityAndTypeTogether(int minimum, int maximum)
    {
        var expected = new Arity(minimum, maximum);

        var built = (minimum, maximum) switch
        {
            (0, 0) => OptionBuilder.Create("x").Build(),
            (1, 1) => OptionBuilder.Create("x").Takes(ValueTypeRef.Path).Build(),
            _ => OptionBuilder.Create("x").TakesOptional(ValueTypeRef.Path).Build(),
        };

        Assert.Equal(expected, built.Arity);
        Assert.Equal(expected.IsFlag ? ValueTypeRef.Boolean : ValueTypeRef.Path, built.ValueType);
    }

    [Fact]
    public void TakesManyDistinguishesOneOccurrenceFromManyOccurrences()
    {
        var many = OptionBuilder.Create("files").TakesMany(ValueTypeRef.Path, 1, 3).Build();
        var repeated = OptionBuilder.Create("include").Takes(ValueTypeRef.Path).Repeatable().Build();

        Assert.Equal(new Arity(1, 3), many.Arity);
        Assert.False(many.Repeatable);

        Assert.Equal(Arity.ExactlyOne, repeated.Arity);
        Assert.True(repeated.Repeatable);
    }

    [Fact]
    public void TakesManyIsUnboundedByDefault()
        => Assert.Equal(Arity.OneOrMore, OptionBuilder.Create("files").TakesMany(ValueTypeRef.Path).Build().Arity);

    [Fact]
    public void SingleArgumentCreateTakesTheNameFromTheIdentifier()
    {
        var built = CommandBuilder.Create("acme.build.wasm").Build();

        Assert.Equal(new CommandId("acme.build.wasm"), built.Id);
        Assert.Equal("wasm", built.Name);
    }

    [Fact]
    public void SubcommandsNestWithoutTheParentTouchingThem()
    {
        var built = CommandBuilder.Create("acme.build", "build")
            .Subcommand("acme.build.wasm", "wasm", wasm => wasm.Summary("Builds for WebAssembly"))
            .Build();

        Assert.Equal(
            CommandBuilder.Create("acme.build.wasm", "wasm").Summary("Builds for WebAssembly").Build(),
            Assert.Single(built.Subcommands));
    }

    [Fact]
    public void PrebuiltMembersAreTakenAsGiven()
    {
        var shared = new OptionDescriptor { Name = "profile", ValueType = ValueTypeRef.String, Arity = Arity.ExactlyOne };
        var argument = new ArgumentDescriptor { Name = "project" };
        var subcommand = new CommandDescriptor { Id = new CommandId("acme.build.wasm"), Name = "wasm" };

        var built = CommandBuilder.Create("acme.build", "build")
            .Options(shared)
            .Arguments(argument)
            .Subcommands(subcommand)
            .Build();

        Assert.Same(shared, Assert.Single(built.Options));
        Assert.Same(argument, Assert.Single(built.Arguments));
        Assert.Same(subcommand, Assert.Single(built.Subcommands));
    }

    [Fact]
    public void MetadataReplacesAnEarlierValueForTheSameKey()
    {
        var built = CommandBuilder.Create("acme.build")
            .Metadata("category", "development")
            .Metadata("category", "build")
            .Build();

        Assert.Equal("build", Assert.Single(built.Metadata).Value);
    }

    [Fact]
    public void ToContributionCarriesTheSourceAndMountPoint()
    {
        var contribution = CommandBuilder.Create("acme.build.wasm", "wasm")
            .Summary("Builds for WebAssembly")
            .ToContribution("acme.plugin", "build");

        Assert.Equal(CommandBuilder.Create("acme.build.wasm", "wasm").Summary("Builds for WebAssembly").Build(), contribution.Descriptor);
        Assert.Equal("acme.plugin", contribution.SourceId);
        Assert.Equal("build", Assert.Single(contribution.ParentPath));
        Assert.Equal(InvocationTargets.InProcess, contribution.InvocationTarget);
        Assert.False(contribution.Replace);
    }

    [Fact]
    public void ToContributionMountsAtTheRootWhenNoPathIsGiven()
        => Assert.Empty(CommandBuilder.Create("acme.build").ToContribution("acme.plugin").ParentPath);

    [Fact]
    public void ImplicitConversionBuildsTheSameThing()
    {
        CommandDescriptor command = CommandBuilder.Create("acme.build", "build").Summary("Compiles");
        OptionDescriptor option = OptionBuilder.Create("force").Short('f');
        ArgumentDescriptor argument = ArgumentBuilder.Create("project").Optional();

        Assert.Equal(CommandBuilder.Create("acme.build", "build").Summary("Compiles").ToDescriptor(), command);
        Assert.Equal(OptionBuilder.Create("force").Short('f').ToDescriptor(), option);
        Assert.Equal(ArgumentBuilder.Create("project").Optional().ToDescriptor(), argument);
    }

    [Fact]
    public void BuildingTwiceYieldsEqualButUnlinkedDescriptors()
    {
        var builder = CommandBuilder.Create("acme.build", "build").Option("force");

        var first = builder.Build();
        builder.Option("serial");
        var second = builder.Build();

        // A builder that handed out a live view of its own state would let a descriptor already
        // registered with a catalog change underneath it.
        Assert.Single(first.Options);
        Assert.Equal(2, second.Options.Length);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void BuiltDescriptorsSurviveSerializationUnchanged()
    {
        var built = CommandBuilder.Create("acme.build", "build")
            .Option("output", o => o.Short('o').Takes(ValueTypeRef.Path).Default("bin"))
            .Argument("files", a => a.OfType(ValueTypeRef.Path).Many())
            .Metadata("category", "development")
            .Build();

        Assert.Equal(built, CommandModelJson.Deserialize(CommandModelJson.Serialize(built)));
    }

    [Fact]
    public void BuildersRejectNullNames()
    {
        Assert.Throws<ArgumentNullException>(() => CommandBuilder.Create("acme.build", null!));
        Assert.Throws<ArgumentNullException>(() => OptionBuilder.Create(null!));
        Assert.Throws<ArgumentNullException>(() => ArgumentBuilder.Create(null!));
    }

    [Fact]
    public void BuildersRejectAMalformedIdentifierImmediately()
    {
        // The identifier is the one thing a builder validates, because it is a value type that
        // refuses to hold anything invalid. Everything else is DescriptorValidator's business.
        Assert.Throws<ArgumentException>(() => CommandBuilder.Create("Acme.Build", "build"));
        Assert.Throws<ArgumentException>(() => CommandBuilder.Create("acme..build"));
    }
}
