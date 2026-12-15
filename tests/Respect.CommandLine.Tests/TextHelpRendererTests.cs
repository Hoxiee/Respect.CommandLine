using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Lays out a <see cref="HelpModel"/> as the text a person reads, per <c>docs/help-output.md</c>.
/// </summary>
/// <remarks>
/// <para>
/// Expected strings are inline raw literals — no snapshot files, no approval library — so a test
/// still means something when a machine other than the one that recorded it runs it.
/// </para>
/// <para>
/// The validator rejects a descriptor carrying both subcommands and positional operands (the
/// first token would be ambiguous), so a subcommand group and a leaf with operands are exercised
/// by two fixtures, one per shape.
/// </para>
/// </remarks>
public sealed class TextHelpRendererTests
{
    [Fact]
    public void LeafModelRendersAtTheDefaultWidth()
    {
        var rendered = TextHelpRenderer.Render(ModelFor(Leaf(), globals: new OptionDescriptor { Name = "json", Summary = "Emit the result as JSON" }));

        Assert.Equal(LeafWidth80, rendered);
        NoTrailingWhitespace(rendered);
        ExactlyOneTrailingNewline(rendered);
    }

    [Fact]
    public void GroupModelRendersAtTheDefaultWidth()
    {
        var rendered = TextHelpRenderer.Render(ModelFor(Group(), globals: Json()));

        Assert.Equal(GroupWidth80, rendered);
        NoTrailingWhitespace(rendered);
        ExactlyOneTrailingNewline(rendered);
    }

    [Fact]
    public void TheSameFixtureWrapsAndHangsAtANarrowerWidth()
    {
        var rendered = TextHelpRenderer.Render(
            ModelFor(Leaf(), globals: Json()),
            new HelpLayout { Width = 40 });

        Assert.Equal(LeafWidth40, rendered);
        NoTrailingWhitespace(rendered);
        ExactlyOneTrailingNewline(rendered);
    }

    [Fact]
    public void ANullLayoutMeansTheDefaultLayout()
    {
        var rendered = TextHelpRenderer.Render(ModelFor(Leaf()), null);

        Assert.Equal(TextHelpRenderer.Render(ModelFor(Leaf())), rendered);
    }

    [Fact]
    public void HelpPoliciesCompareTheirHiddenSectionSequences()
    {
        var first = new HelpOptions { HiddenSections = [HelpSectionId.ExitStatus, HelpSectionId.Environment] };
        var second = new HelpOptions { HiddenSections = [HelpSectionId.ExitStatus, HelpSectionId.Environment] };

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void TextHelpOptionsCompareTheirHiddenSectionSequences()
    {
        var first = new TextHelpOptions { HiddenSections = [HelpSectionId.ExitStatus] };
        var second = new TextHelpOptions { HiddenSections = [HelpSectionId.ExitStatus] };

        Assert.Equal(first, second);
        Assert.Equal(first.GetHashCode(), second.GetHashCode());
    }

    [Fact]
    public void ControlCharactersInDescriptorProseAreEscaped()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Summary("summary\u001b[31mRED\u001b[0m desc\u0007bell")
            .Option("out", option => option
                .Takes(ValueTypeRef.String)
                .ValueName("V\u001b")
                .Summary("opt\u001b]0;title\u0007\u2028s"))
            .Argument("src", argument => argument
                .Summary("arg\u2029x")
                .CompletesFiles("*.cs"))
            .Build();

        var rendered = TextHelpRenderer.Render(ModelFor(command));

        Assert.DoesNotContain('\u001b', rendered);
        Assert.DoesNotContain('\u0007', rendered);
        Assert.DoesNotContain('\u2028', rendered);
        Assert.DoesNotContain('\u2029', rendered);
        Assert.Contains("summary\\u001B[31mRED", rendered, StringComparison.Ordinal);
        Assert.Contains("\\u0007bell", rendered, StringComparison.Ordinal);
        Assert.Contains("\\u2028s", rendered, StringComparison.Ordinal);
        Assert.Contains("\\u2029x", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public void NoLineCarriesTrailingWhitespace()
    {
        NoTrailingWhitespace(TextHelpRenderer.Render(ModelFor(Leaf())));
    }

    [Fact]
    public void TheOutputEndsWithExactlyOneNewline()
    {
        ExactlyOneTrailingNewline(TextHelpRenderer.Render(ModelFor(Leaf())));
    }

    [Fact]
    public void NoLineHasTrailingWhitespaceAtAnyWidth()
    {
        foreach (var width in new[] { 20, 33, 40, 71, 80 })
        {
            NoTrailingWhitespace(TextHelpRenderer.Render(ModelFor(Leaf()), new HelpLayout { Width = width }));
        }
    }

    [Fact]
    public void ATagWiderThanTheDescriptionColumnDropsToItsOwnLine()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("very-long-option-name", o =>
                o.Takes(ValueTypeRef.String).Summary("Long description of the option"))
            .Build();

        var rendered = TextHelpRenderer.Render(ModelFor(command));

        Assert.Equal(
            """
            USAGE
              respect tool [OPTIONS]

            OPTIONS
              --very-long-option-name=VALUE
                                          Long description of the option

            EXIT STATUS
              0      The command succeeded.
              1      The command ran and reported a failure.
              2      The command line was not understood; nothing ran.
              130    Interrupted before finishing.

            """,
            rendered);
    }

    [Fact]
    public void EntriesWithoutAShortFormArePaddedToAlignWithShortOnes()
    {
        var command = CommandBuilder.Create("acme.tool", "tool")
            .Option("output", o => o.Short('o').Takes(ValueTypeRef.String).Summary("Where the output goes"))
            .Option("verbose", o => o.Summary("Show verbosity"))
            .Build();

        var rendered = TextHelpRenderer.Render(ModelFor(command));

        Assert.Contains(
            """
              -o, --output=VALUE    Where the output goes
                  --verbose         Show verbosity
            """,
            rendered);
    }

    [Fact]
    public void ForColumnsClampsAndFallsBackToEighty()
    {
        Assert.Equal(80, HelpLayout.ForColumns("200").Width);
        Assert.Equal(20, HelpLayout.ForColumns("5").Width);
        Assert.Equal(80, HelpLayout.ForColumns("abc").Width);
        Assert.Equal(80, HelpLayout.ForColumns(null).Width);
        Assert.Equal(80, HelpLayout.Default.Width);
    }

    // ---- Colour and section hiding ------------------------------------------------------

    [Fact]
    public void TheColourlessThemeIsByteIdenticalToTheUncolouredRender()
    {
        var model = ModelFor(Leaf(), globals: Json());

        var plain = TextHelpRenderer.Render(model);
        var none = TextHelpRenderer.RenderWithOptions(model, new TextHelpOptions { Theme = HelpTheme.None });
        var justLayout = TextHelpRenderer.RenderWithOptions(model, new TextHelpOptions());

        Assert.Equal(plain, none);
        Assert.Equal(plain, justLayout);
        Assert.DoesNotContain('', plain);
    }

    [Fact]
    public void TheDefaultThemeWrapsHeadingsAndTermsInAnsi()
    {
        var rendered = TextHelpRenderer.RenderWithOptions(
            ModelFor(Leaf(), globals: Json()),
            new TextHelpOptions { Theme = HelpTheme.Default });

        // A styled heading, a styled short form, and a reset are all present.
        Assert.Contains("[1;33mOPTIONS[0m", rendered);
        Assert.Contains("[36m-o[0m, [36m--output=DIR[0m", rendered);
    }

    [Fact]
    public void StrippingTheColourReproducesTheUncolouredLayoutAtEveryWidth()
    {
        var model = ModelFor(Leaf(), globals: Json());

        foreach (var width in new[] { 20, 33, 40, 71, 80 })
        {
            var layout = new HelpLayout { Width = width };
            var plain = TextHelpRenderer.RenderWithOptions(model, new TextHelpOptions { Layout = layout });
            var coloured = TextHelpRenderer.RenderWithOptions(
                model,
                new TextHelpOptions { Layout = layout, Theme = HelpTheme.Default });

            Assert.Equal(plain, StripAnsi(coloured));
        }
    }

    [Fact]
    public void ColouredOutputKeepsTheWhitespaceAndNewlineInvariants()
    {
        var coloured = TextHelpRenderer.RenderWithOptions(
            ModelFor(Leaf(), globals: Json()),
            new TextHelpOptions { Theme = HelpTheme.Default });

        NoTrailingWhitespace(coloured);
        ExactlyOneTrailingNewline(coloured);
    }

    [Fact]
    public void HidingASectionDropsItWholeButLeavesTheModelIntact()
    {
        var model = ModelFor(Leaf(), globals: Json());

        var rendered = TextHelpRenderer.RenderWithOptions(
            model,
            new TextHelpOptions { HiddenSections = [HelpSectionId.ExitStatus] });

        Assert.DoesNotContain("EXIT STATUS", rendered);
        Assert.Contains("OPTIONS", rendered);
        NoTrailingWhitespace(rendered);
        ExactlyOneTrailingNewline(rendered);

        // The model is untouched: hiding is a render-time trim, so a JSON or model consumer
        // still sees the section.
        Assert.Contains(model.Sections, section => section.Id == HelpSectionId.ExitStatus);
    }

    [Fact]
    public void HidingSeveralSectionsRemovesEachHeading()
    {
        var rendered = TextHelpRenderer.RenderWithOptions(
            ModelFor(Leaf(), globals: Json()),
            new TextHelpOptions
            {
                HiddenSections = [HelpSectionId.ExitStatus, HelpSectionId.Environment, HelpSectionId.SeeAlso],
            });

        Assert.DoesNotContain("EXIT STATUS", rendered);
        Assert.DoesNotContain("ENVIRONMENT", rendered);
        Assert.DoesNotContain("SEE ALSO", rendered);
        Assert.Contains("USAGE", rendered);
        ExactlyOneTrailingNewline(rendered);
    }

    [Fact]
    public void HeadingsEndWithColonWhenTheHostAsksForIt()
    {
        var model = ModelFor(Leaf(), globals: Json());

        var plain = TextHelpRenderer.Render(model);
        var withColon = TextHelpRenderer.RenderWithOptions(model, new TextHelpOptions { HeadingsEndWithColon = true });

        // The default leaves headings bare; the flag appends a colon to each, on the heading's own
        // line, so no column measurement shifts.
        Assert.Contains("USAGE\n", plain);
        Assert.DoesNotContain("USAGE:", plain);
        Assert.Contains("USAGE:\n", withColon);
        Assert.Contains("OPTIONS:\n", withColon);
        NoTrailingWhitespace(withColon);
        ExactlyOneTrailingNewline(withColon);
    }

    [Fact]
    public void HeadingColonSurvivesUnderColourAsOneStyledToken()
    {
        var withColon = TextHelpRenderer.RenderWithOptions(
            ModelFor(Leaf(), globals: Json()),
            new TextHelpOptions { Theme = HelpTheme.Default, HeadingsEndWithColon = true });

        // The colon sits inside the styled span: "USAGE:" is coloured as a whole, reset after.
        Assert.Contains("\u001b[1;33mUSAGE:\u001b[0m", withColon);
    }

    private static string StripAnsi(string text)
        => Regex.Replace(text, "\\[[0-9;]*m", string.Empty);

    // ---- Expected strings ----------------------------------------------------------------

    private const string LeafWidth80 =
        """
        USAGE
          respect build [OPTIONS] -c <FILE> <SOURCE> <FILES>...

        DESCRIPTION
          Builds the project sources into an output directory, ready to run.

          Second paragraph about incremental builds.

        ARGUMENTS
          SOURCE    Source file to compile
          FILES     Extra files to copy [repeatable]

        OPTIONS
          -o, --output=DIR            Where to write the result. [default: -] [env:
                                      OUTPUT]
              --verbose               Show extra progress details
              --[no-]color            When to colour the output
              --mode=always|auto|never
                                      Pick the build mode
          -p, --pager[=WHEN]          Page the output only when asked
          -t, --tag=TAG               Attach a label to the run [repeatable]
          -c, --config=FILE           Read the build configuration from FILE [required]

        GLOBAL OPTIONS
          --json    Emit the result as JSON

        ENVIRONMENT
          OUTPUT    Supplies --output when it is not given on the command line.

        EXAMPLES
          respect build -o out src    Build sources into out
          respect build --verbose     Show what is happening

        EXIT STATUS
          0      The command succeeded.
          1      The command ran and reported a failure.
          2      The command line was not understood; nothing ran.
          130    Interrupted before finishing.

        SEE ALSO
          respect run, respect doc

        """;

    private const string GroupWidth80 =
        """
        USAGE
          respect manage [OPTIONS] -c <FILE> <COMMAND>

        DESCRIPTION
          Manages the project's build lifecycle.

        COMMANDS
          run      Runs the built program.
          build    Builds a target to WASM or native.

        OPTIONS
          -o, --output=DIR            Where to write the result. [default: -] [env:
                                      OUTPUT]
              --verbose               Show extra progress details
              --[no-]color            When to colour the output
              --mode=always|auto|never
                                      Pick the build mode
          -p, --pager[=WHEN]          Page the output only when asked
          -t, --tag=TAG               Attach a label to the run [repeatable]
          -c, --config=FILE           Read the build configuration from FILE [required]

        GLOBAL OPTIONS
          --json    Emit the result as JSON

        ENVIRONMENT
          OUTPUT    Supplies --output when it is not given on the command line.

        EXAMPLES
          respect build -o out src    Build sources into out
          respect build --verbose     Show what is happening

        EXIT STATUS
          0      The command succeeded.
          1      The command ran and reported a failure.
          2      The command line was not understood; nothing ran.
          130    Interrupted before finishing.

        SEE ALSO
          respect run, respect doc

        """;

    private const string LeafWidth40 =
        """
        USAGE
          respect build [OPTIONS] -c <FILE>
              <SOURCE> <FILES>...

        DESCRIPTION
          Builds the project sources into an
          output directory, ready to run.

          Second paragraph about incremental
          builds.

        ARGUMENTS
          SOURCE    Source file to compile
          FILES     Extra files to copy
                    [repeatable]

        OPTIONS
          -o, --output=DIR            Where to
                                      write the
                                      result.
                                      [default:
                                      -] [env:
                                      OUTPUT]
              --verbose               Show extra
                                      progress
                                      details
              --[no-]color            When to
                                      colour the
                                      output
              --mode=always|auto|never
                                      Pick the
                                      build mode
          -p, --pager[=WHEN]          Page the
                                      output
                                      only when
                                      asked
          -t, --tag=TAG               Attach a
                                      label to
                                      the run
                                      [repeatable]
          -c, --config=FILE           Read the
                                      build
                                      configuration
                                      from FILE
                                      [required]

        GLOBAL OPTIONS
          --json    Emit the result as JSON

        ENVIRONMENT
          OUTPUT    Supplies --output when it is
                    not given on the command
                    line.

        EXAMPLES
          respect build -o out src    Build
                                      sources
                                      into out
          respect build --verbose     Show what
                                      is
                                      happening

        EXIT STATUS
          0      The command succeeded.
          1      The command ran and reported a
                 failure.
          2      The command line was not
                 understood; nothing ran.
          130    Interrupted before finishing.

        SEE ALSO
          respect run, respect doc

        """;

    // ---- Fixtures -------------------------------------------------------------------------

    private static OptionDescriptor Json()
        => new() { Name = "json", Summary = "Emit the result as JSON" };

    private static OptionDescriptor[] OptionSet() =>
    [
        OptionBuilder.Create("output")
            .Short('o')
            .Takes(ValueTypeRef.Path)
            .ValueName("DIR")
            .Summary("Where to write the result.")
            .Default("-")
            .FromEnvironment("OUTPUT")
            .Build(),
        OptionBuilder.Create("verbose").Summary("Show extra progress details").Build(),
        OptionBuilder.Create("color").Negatable().Summary("When to colour the output").Build(),
        OptionBuilder.Create("mode")
            .Takes(ValueTypeRef.String)
            .AllowedValues("always", "auto", "never")
            .Summary("Pick the build mode")
            .Build(),
        OptionBuilder.Create("pager")
            .Short('p')
            .TakesOptional(ValueTypeRef.String)
            .ValueName("WHEN")
            .Summary("Page the output only when asked")
            .Build(),
        OptionBuilder.Create("tag")
            .Short('t')
            .Takes(ValueTypeRef.String)
            .ValueName("TAG")
            .Repeatable()
            .Summary("Attach a label to the run")
            .Build(),
        OptionBuilder.Create("config")
            .Short('c')
            .Required()
            .Takes(ValueTypeRef.Path)
            .ValueName("FILE")
            .Summary("Read the build configuration from FILE")
            .Build(),
    ];

    private static CommandDescriptor Leaf()
        => CommandBuilder.Create("acme.build", "build")
            .Summary("Compiles the project")
            .Description("Builds the project sources into an output directory, ready to run.\n\nSecond paragraph about incremental builds.")
            .Options(OptionSet())
            .Argument("source", a => a.OfType(ValueTypeRef.Path).Summary("Source file to compile"))
            .Argument("files", a => a.OfType(ValueTypeRef.Path).Many().Summary("Extra files to copy"))
            .Example("respect build -o out src", "Build sources into out")
            .Example("respect build --verbose", "Show what is happening")
            .Metadata("seeAlso", "respect run, respect doc")
            .Build();

    private static CommandDescriptor Group()
        => CommandBuilder.Create("acme.manage", "manage")
            .Summary("Manages the project")
            .Description("Manages the project's build lifecycle.")
            .Options(OptionSet())
            .Subcommand("acme.manage.run", "run", s => s.Summary("Runs the built program."))
            .Subcommand("acme.manage.native", "build", s => s.Summary("Builds a target to WASM or native."))
            .Example("respect build -o out src", "Build sources into out")
            .Example("respect build --verbose", "Show what is happening")
            .Metadata("seeAlso", "respect run, respect doc")
            .Build();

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

    private static void NoTrailingWhitespace(string rendered)
    {
        foreach (var line in rendered.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            Assert.Equal(line, line.TrimEnd());
        }
    }

    private static void ExactlyOneTrailingNewline(string rendered)
    {
        Assert.True(rendered.EndsWith('\n'));
        Assert.False(rendered.EndsWith("\n\n"));
    }
}
