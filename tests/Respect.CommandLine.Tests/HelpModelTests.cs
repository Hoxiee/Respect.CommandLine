using System.Collections.Immutable;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Conformance checks of <see cref="HelpModel.For(HelpRequest)"/> against
/// <c>docs/help-output.md</c>.
/// </summary>
/// <remarks>
/// The expectations below are derived from the written specification, not from what
/// <see cref="HelpModel"/> happens to produce. Where the two disagree the test stays red and the
/// divergence is reported — a conformance check that rewrites itself to pass proves nothing.
/// </remarks>
public sealed class HelpModelTests
{
    // ---- Sections --------------------------------------------------------------------------

    [Fact]
    public void SectionsAppearInTheDocumentedOrder()
    {
        // The validator rejects a descriptor carrying both subcommands and operands (the first
        // token would be ambiguous), so the fixed order is pinned across the two shapes a
        // command can take: a group has COMMANDS, a leaf has ARGUMENTS.
        var group = ModelFor(Group(), globals: new OptionDescriptor { Name = "json" });
        Assert.Equal(
            "NAME SYNOPSIS DESCRIPTION COMMANDS OPTIONS GLOBAL OPTIONS ENVIRONMENT EXAMPLES EXIT STATUS SEE ALSO",
            string.Join(' ', group.Sections.Select(section => section.Heading)));

        var leaf = ModelFor(Leaf(), globals: new OptionDescriptor { Name = "json" });
        Assert.Equal(
            "NAME SYNOPSIS DESCRIPTION ARGUMENTS OPTIONS GLOBAL OPTIONS ENVIRONMENT EXAMPLES EXIT STATUS SEE ALSO",
            string.Join(' ', leaf.Sections.Select(section => section.Heading)));
    }

    [Fact]
    public void EmptySectionsAreOmittedEntirely()
    {
        var model = ModelFor(CommandBuilder.Create("acme.min", "min").Build());

        // Nothing to describe but the name and the two lines every command owes a caller.
        Assert.Equal("NAME SYNOPSIS EXIT STATUS", string.Join(' ', model.Sections.Select(s => s.Heading)));
    }

    // ---- NAME ------------------------------------------------------------------------------

    [Fact]
    public void NameIsThePathAndSummaryWithHyphenMinusAndSingleSpaces()
    {
        var model = ModelFor(CommandBuilder.Create("acme.build", "build").Summary("Compiles the project").Build());
        var name = model.Sections[0];

        Assert.Equal("NAME", name.Heading);
        Assert.Equal("respect build - Compiles the project", Assert.Single(name.Paragraphs));
    }

    [Fact]
    public void NameOmitsTheSummaryWhenThereIsNone()
    {
        var model = ModelFor(CommandBuilder.Create("acme.build", "build").Build());
        Assert.Equal("respect build", Assert.Single(model.Sections[0].Paragraphs));
    }

    // ---- SYNOPSIS --------------------------------------------------------------------------

    [Fact]
    public void SynopsisCollapsesOptionalOptionsIntoOneToken()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("verbose", o => o.Short('v'))
            .Build();

        Assert.Equal("respect tool [options]", SynopsisOf(command));
    }

    [Fact]
    public void SynopsisEnumeratesRequiredOptions()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("project", o => o.Short('p').Required().Takes(ValueTypeRef.String))
            .Build();

        // The required option is spelled out; there is nothing optional, so no [options].
        Assert.Equal("respect tool -p VALUE", SynopsisOf(command));
    }

    [Fact]
    public void SynopsisAddsTheSubcommandLineOnce()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Subcommand("acme.tool.run", "run")
            .Subcommand("acme.tool.stop", "stop")
            .Build();

        var model = ModelFor(command);
        var synopsis = model.Sections.Single(section => section.Heading == "SYNOPSIS");

        Assert.Equal(2, synopsis.Paragraphs.Length);
        Assert.Equal("respect tool", synopsis.Paragraphs[0]);
        Assert.Equal("respect tool COMMAND [ARGS]...", synopsis.Paragraphs[1]);
    }

    // ---- Metavariable resolution ------------------------------------------------------------

    [Fact]
    public void ValueNameBeatsAllowedValues()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("output", o => o.Takes(ValueTypeRef.Path).ValueName("DIR").AllowedValues("bin", "obj"))
            .Build();

        var entry = SingleOption(command);
        Assert.Equal("--output=DIR", entry.Term);

        // ValueName wins the metavar, so the values are not inlined and stay an annotation.
        Assert.Equal("values: bin|obj", string.Join(", ", entry.Annotations));
    }

    [Fact]
    public void AllowedValuesInlineAsTheMetavarWhenTheyFit()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("mode", o => o.Takes(ValueTypeRef.String).AllowedValues("always", "auto", "never"))
            .Build();

        var entry = SingleOption(command);
        Assert.Equal("--mode=always|auto|never", entry.Term);
        Assert.Empty(entry.Annotations);   // the same fact twice on one line reads as two facts
    }

    [Fact]
    public void AllowedValuesStopInliningAndBecomeAnAnnotationWhenTheyDoNotFit()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("level", o => o.Takes(ValueTypeRef.String).AllowedValues("a", "b", "c", "d", "e"))
            .Build();

        var entry = SingleOption(command);
        Assert.Equal("--level=VALUE", entry.Term);
        Assert.Equal("values: a|b|c|d|e", string.Join(", ", entry.Annotations));
    }

    [Fact]
    public void TheMetavarFallsBackToTheValueType()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("path", o => o.Takes(ValueTypeRef.Path))
            .Option("count", o => o.Takes(ValueTypeRef.Int32))
            .Option("id", o => o.Takes(ValueTypeRef.Guid))
            .Option("when", o => o.Takes(ValueTypeRef.DateTimeOffset))
            .Build();

        var options = SectionsOf(command, "OPTIONS");
        Assert.Equal(
            "--path=FILE --count=N --id=UUID --when=TIME",
            string.Join(' ', options.Entries.Select(entry => entry.Term)));
    }

    // ---- Value suffixes ---------------------------------------------------------------------

    [Fact]
    public void ValueSuffixesMatchTheDocumentedForms()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("output", o => o.Short('o').Required().Takes(ValueTypeRef.Path).ValueName("FILE"))
            .Option("pager", o => o.Short('p').TakesOptional(ValueTypeRef.String).ValueName("WHEN"))
            .Option("exclude", o => o.TakesMany(ValueTypeRef.Path).ValueName("GLOB"))
            .Build();

        var synopsis = SynopsisOf(command);
        var options = SectionsOf(command, "OPTIONS");

        // Short forms are preferred in the synopsis, the value spaced; the only option spelled
        // out there is the required one.
        Assert.Equal("respect tool [options] -o FILE", synopsis);

        Assert.Equal(
            // Long forms hang the metavar off the =: one value, one = for it.
            "--output=FILE --pager[=WHEN] --exclude=GLOB...",
            string.Join(' ', options.Entries.Select(entry => entry.Term)));
    }

    [Fact]
    public void NegatableOptionsShowBothFormsInOptionsAndOnlyThePositiveInTheSynopsis()
    {
        // A negatable option is by definition a flag (the validator rejects a negatable value),
        // and a required flag is also rejected, so it can never be enumerated in the synopsis:
        // it collapses into [options] and no negation form appears there at all.
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("color", o => o.Negatable())
            .Build();

        Assert.Equal("--[no-]color", SingleOption(command).Term);
        Assert.Equal("respect tool [options]", SynopsisOf(command));
    }

    // ---- Operand arity notation -------------------------------------------------------------

    [Fact]
    public void OperandArityBecomesNotation()
    {
        Assert.Equal("respect copy SOURCE DEST", SynopsisOf(CommandBuilder.Create("acme.copy", "copy")
            .Argument("source").Argument("dest").Build()));

        Assert.Equal("respect tool FILE...", SynopsisOf(CommandBuilder.Create("acme.tool", "tool")
            .Argument("file", a => a.Many()).Build()));

        Assert.Equal("respect tool [FILE]", SynopsisOf(CommandBuilder.Create("acme.tool", "tool")
            .Argument("file", a => a.Optional()).Build()));

        Assert.Equal("respect tool [FILE...]", SynopsisOf(CommandBuilder.Create("acme.tool", "tool")
            .Argument("file", a => a.Many(minimum: 0)).Build()));
    }

    [Fact]
    public void OperandMetavarIsValueNameOrShoutedName()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Argument("input-file", a => a.ValueName("IN"))
            .Argument("output", a => a.OfType(ValueTypeRef.Path))
            .Build();

        var arguments = SectionsOf(command, "ARGUMENTS");
        Assert.Equal("IN OUTPUT", string.Join(' ', arguments.Entries.Select(entry => entry.Term)));
    }

    // ---- Annotations ------------------------------------------------------------------------

    [Fact]
    public void AnnotationsFollowTheDocumentedOrder()
    {
        // Required cannot coexist with a default (the validator rejects the tautology), so the
        // documented order is pinned across two options: one carrying required..since, and one
        // carrying repeatable..since including the values and default slots.
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("profile", o => o
                .Short('p')
                .Required()
                .Repeatable()
                .Takes(ValueTypeRef.String)
                .ValueName("FILE")
                .Since("1.0"))
            .Option("output", o => o
                .Repeatable()
                .Takes(ValueTypeRef.String)
                .AllowedValues("a", "b", "c", "d", "e")
                .Default("a")
                .FromEnvironment("OUTPUT")
                .Since("1.2"))
            .Build();

        var options = SectionsOf(command, "OPTIONS");

        Assert.Equal(
            "required repeatable since: 1.0",
            string.Join(' ', options.Entries[0].Annotations));
        Assert.Equal(
            "repeatable values: a|b|c|d|e default: a env: OUTPUT since: 1.2",
            string.Join(' ', options.Entries[1].Annotations));
    }

    [Fact]
    public void AnOperandIsOptionalAndRepeatableInThatOrder()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Argument("file", a => a.Many(minimum: 0))
            .Build();

        var entry = Assert.Single(SectionsOf(command, "ARGUMENTS").Entries);
        Assert.Equal(["optional", "repeatable"], entry.Annotations);
    }

    [Fact]
    public void AliasesAreStatedAsAnAnnotation()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("verbose", o => o.Short('v').Alias("loud", "chatty"))
            .Build();

        var entry = SingleOption(command);
        Assert.Equal("aliases: --loud, --chatty", string.Join(", ", entry.Annotations));
    }

    // ---- Visibility -------------------------------------------------------------------------

    [Fact]
    public void HiddenOptionsAndSubcommandsAreExcluded()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("secret", o => o.Hidden().Summary("Not for the terse listing"))
            .Option("visible", o => o.Summary("For everyone"))
            .Subcommand("acme.tool.vault", "vault", s => s.Hidden())
            .Subcommand("acme.tool.open", "open", s => s.Summary("Opens the vault"))
            .Build();

        var model = ModelFor(command);

        Assert.Equal("--visible", string.Join(' ', SectionsOf(model, "OPTIONS").Entries.Select(e => e.Term)));
        Assert.Equal("open", string.Join(' ', SectionsOf(model, "COMMANDS").Entries.Select(e => e.Term)));
        Assert.Equal(
            "respect tool [options] respect tool COMMAND [ARGS]...",
            SynopsisOf(model));
    }

    [Fact]
    public void HiddenOptionsAndSubcommandsAppearWhenAsked()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("secret", o => o.Hidden())
            .Subcommand("acme.tool.vault", "vault", s => s.Hidden())
            .Build();

        var model = ModelFor(command, includeHidden: true);

        Assert.Equal("--secret", string.Join(' ', SectionsOf(model, "OPTIONS").Entries.Select(e => e.Term)));
        Assert.Equal("vault", string.Join(' ', SectionsOf(model, "COMMANDS").Entries.Select(e => e.Term)));
    }

    // ---- Fixed sections ---------------------------------------------------------------------

    [Fact]
    public void ExitStatusIsAlwaysPresentAndIdentical()
    {
        var model = ModelFor(CommandBuilder.Create("acme.min", "min").Build());
        var status = model.Sections.Single(section => section.Heading == "EXIT STATUS");

        Assert.Equal("0 1 2 130", string.Join(' ', status.Entries.Select(entry => entry.Term)));
        Assert.Equal(
            "The command succeeded. The command ran and reported a failure. The command line was not understood; nothing ran. Interrupted before finishing.",
            string.Join(' ', status.Entries.Select(entry => entry.Summary)));
    }

    [Fact]
    public void SeeAlsoComesOnlyFromMetadata()
    {
        var without = ModelFor(CommandBuilder.Create("acme.tool", "tool").Build());
        Assert.DoesNotContain(without.Sections, section => section.Heading == "SEE ALSO");

        var with = ModelFor(CommandBuilder.Create("acme.tool", "tool")
            .Metadata("seeAlso", "respect init, respect clean")
            .Build());

        var seeAlso = with.Sections.Single(section => section.Heading == "SEE ALSO");
        Assert.Equal("respect init, respect clean", Assert.Single(seeAlso.Paragraphs));
    }

    // ---- DESCRIPTION ------------------------------------------------------------------------

    [Fact]
    public void DeprecationIsTheFirstDescriptionParagraph()
    {
        var command = CommandBuilder.Create("acme.build", "build")
            .Deprecated("use respect build2 instead")
            .Description("Compiles the project.")
            .Build();

        var description = ModelFor(command).Sections.Single(section => section.Heading == "DESCRIPTION");

        Assert.Equal(
            ["Deprecated: use respect build2 instead", "Compiles the project."],
            description.Paragraphs);
    }

    [Fact]
    public void DescriptionFallsBackToTheSummary()
    {
        var model = ModelFor(CommandBuilder.Create("acme.build", "build").Summary("Compiles the project").Build());
        var description = model.Sections.Single(section => section.Heading == "DESCRIPTION");

        Assert.Equal("Compiles the project", Assert.Single(description.Paragraphs));
    }

    // ---- ENVIRONMENT ------------------------------------------------------------------------

    [Fact]
    public void EnvironmentListsEachNonHiddenOptionWithAnEnvironmentVariable()
    {
        // docs/help-output.md specifies the entry as:
        // NAME  Supplies --option when it is not given on the command line.
        var command = CommandBuilder.Create("acme.build", "build")
            .Option("output", o => o.Takes(ValueTypeRef.Path).FromEnvironment("OUTPUT"))
            .Option("other")
            .Build();

        var environment = SectionsOf(command, "ENVIRONMENT");
        var entry = Assert.Single(environment.Entries);

        Assert.Equal("OUTPUT", entry.Term);
        Assert.Equal(
            "Supplies --output when it is not given on the command line.", entry.Summary);
    }

    // ---- Helpers ----------------------------------------------------------------------------

    /// <summary>Builds a group command: subcommands, options, examples, and a see-also.</summary>
    private static CommandDescriptor Group()
        => CommandBuilder.Create("acme.build", "build")
            .Summary("Compiles the project")
            .Description("Builds sources into an output directory, ready to run.")
            .Option("output", o => o
                .Short('o')
                .Takes(ValueTypeRef.Path)
                .ValueName("DIR")
                .Summary("Where to write the result.")
                .Default("-")
                .FromEnvironment("RESPECT_OUTPUT"))
            .Subcommand("acme.build.wasm", "wasm", s => s.Summary("Builds a WebAssembly target"))
            .Subcommand("acme.build.native", "native", s => s.Summary("Builds a native target"))
            .Example("respect build -o out src/")
            .Metadata("seeAlso", "respect run, respect test")
            .Build();

    /// <summary>Builds a leaf command: operands and options, no subcommands.</summary>
    private static CommandDescriptor Leaf()
        => CommandBuilder.Create("acme.build", "build")
            .Summary("Compiles the project")
            .Option("output", o => o
                .Short('o')
                .Takes(ValueTypeRef.Path)
                .ValueName("DIR")
                .Summary("Where to write the result.")
                .Default("-")
                .FromEnvironment("RESPECT_OUTPUT"))
            .Argument("project", a => a.OfType(ValueTypeRef.Path).Many())
            .Example("respect build -o out src/")
            .Metadata("seeAlso", "respect run, respect test")
            .Build();

    /// <summary>Validates, then projects, the command.</summary>
    private static HelpModel ModelFor(
        CommandDescriptor command,
        bool includeHidden = false,
        params OptionDescriptor[] globals)
    {
        var validation = DescriptorValidator.Validate(command);
        Assert.True(validation.IsValid, validation.ToMessage());

        return HelpModel.For(new HelpRequest
        {
            Syntax = CommandSyntax.Create(command, new ParserOptions { GlobalOptions = [.. globals] }),
            InvocationPath = ["respect", command.Name],
            IncludeHidden = includeHidden,
        });
    }

    private static HelpSection SectionsOf(HelpModel model, string heading)
        => model.Sections.Single(section => section.Heading == heading);

    private static HelpSection SectionsOf(CommandDescriptor command, string heading)
        => SectionsOf(ModelFor(command), heading);

    private static HelpEntry SingleOption(CommandDescriptor command)
        => Assert.Single(SectionsOf(command, "OPTIONS").Entries);

    private static string SynopsisOf(CommandDescriptor command) => SynopsisOf(ModelFor(command));

    private static string SynopsisOf(HelpModel model)
        => string.Join(' ', model.Sections.Single(section => section.Heading == "SYNOPSIS").Paragraphs);
}
