using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Conformance checks for how both renderers report a command that lost a name collision,
/// against the <c>data.shadowed</c> rules in <c>docs/help-output.md</c>.
/// </summary>
/// <remarks>
/// The property under test is one invariant: a command the parser will dispatch is a command
/// help mentions. Shadowing is the only way the two can disagree, because it is the only way a
/// dispatchable command has no place in a <see cref="CommandDescriptor"/>.
/// </remarks>
public sealed class ShadowedCommandHelpTests
{
    // ---- COMMANDS, for a person -------------------------------------------------------------

    [Fact]
    public void ShadowedDirectChildIsListedUnderTheNameThatReachesIt()
    {
        var commands = Commands(ModelFor(Shadowed("glow", "scan", "Scan for lamps.")));

        // Not "scan": that name routes to whoever won. The entry has to be the string a user can
        // type, or listing it is worse than omitting it.
        var entry = commands.Entries.Single(e => e.Term == "glow:scan");
        Assert.Equal("Scan for lamps.", entry.Summary);
        Assert.Contains("shadowed", entry.Annotations);
    }

    [Fact]
    public void WinnersAreStillListedFirstAndUnannotated()
    {
        var commands = Commands(ModelFor(Shadowed("glow", "scan", "Scan for lamps.")));

        Assert.Equal(["wasm", "native", "glow:scan"], commands.Entries.Select(e => e.Term));
        Assert.DoesNotContain("shadowed", commands.Entries[0].Annotations);
    }

    [Fact]
    public void ShadowedAnnotationComesLast()
    {
        var shadowed = Shadowed("glow", "scan", "Scan for lamps.") with
        {
            Command = CommandBuilder.Create("glow.scan", "scan")
                .Summary("Scan for lamps.")
                .Since("1.2")
                .Deprecated("Use discover.")
                .Build(),
        };

        var entry = Commands(ModelFor(shadowed)).Entries.Single(e => e.Term == "glow:scan");

        // docs/help-output.md pins the annotation order so a snapshot diff shows a changed fact
        // rather than a reshuffle; [shadowed] is documented last.
        Assert.Equal(["since: 1.2", "deprecated", "shadowed"], entry.Annotations);
    }

    [Fact]
    public void AliasesOfAShadowedCommandAreNotListed()
    {
        var shadowed = Shadowed("glow", "scan", "Scan for lamps.") with
        {
            Command = CommandBuilder.Create("glow.scan", "scan").Alias("sc").Build(),
        };

        var entry = Commands(ModelFor(shadowed)).Entries.Single(e => e.Term == "glow:scan");

        // A collision is between names. Nothing at this layer knows whether 'sc' survived it, and
        // advertising an alias that routes elsewhere is the failure this whole fix is about.
        Assert.Equal(["shadowed"], entry.Annotations);
    }

    [Fact]
    public void OnlyDirectChildrenReachTheCommandsSection()
    {
        var deeper = Shadowed("glow", "scan", "Scan for lamps.") with { Path = ["wasm"] };

        // COMMANDS lists a node's own children, shadowed or not. A shadowed grandchild belongs to
        // the help of its own parent, and appears here only in data.shadowed.
        Assert.DoesNotContain(
            "glow:scan",
            Commands(ModelFor(deeper)).Entries.Select(e => e.Term));
    }

    [Fact]
    public void HiddenShadowedCommandIsListedOnlyWhenAsked()
    {
        var hidden = Shadowed("glow", "scan", "Scan for lamps.") with
        {
            Command = CommandBuilder.Create("glow.scan", "scan").Hidden().Build(),
        };

        Assert.DoesNotContain("glow:scan", Commands(ModelFor(hidden)).Entries.Select(e => e.Term));
        Assert.Contains(
            "glow:scan",
            Commands(ModelFor(hidden, includeHidden: true)).Entries.Select(e => e.Term));
    }

    [Fact]
    public void NoCollisionLeavesTheSectionExactlyAsItWas()
    {
        var withNone = Commands(ModelFor());

        Assert.Equal(["wasm", "native"], withNone.Entries.Select(e => e.Term));
        Assert.All(withNone.Entries, entry => Assert.DoesNotContain("shadowed", entry.Annotations));
    }

    // ---- data.shadowed, for a machine -------------------------------------------------------

    [Fact]
    public void TheKeyIsPresentEvenWithNothingToReport()
    {
        // The envelope's rule: a consumer must never have to tell "no collisions" apart from
        // "this version does not tell me".
        var shadowed = Assert.IsType<JsonArray>(Document()["shadowed"]);
        Assert.Empty(shadowed);
    }

    [Fact]
    public void EveryEntryCarriesWhatItTakesToInvokeAndDisplayIt()
    {
        var entry = Assert.IsType<JsonObject>(Document(Shadowed("glow", "scan", "Scan for lamps."))["shadowed"]![0]);

        Assert.Equal("glow:scan", (string?)entry["qualifiedName"]);
        Assert.Equal("glow.scan", (string?)entry["id"]);
        Assert.Equal("glow", (string?)entry["sourceId"]);
        Assert.Empty(Assert.IsType<JsonArray>(entry["path"]));

        // The descriptor comes along so a palette can render the entry without a second call.
        Assert.Equal("scan", (string?)entry["command"]!["name"]);
        Assert.Equal("Scan for lamps.", (string?)entry["command"]!["summary"]);
    }

    [Fact]
    public void DescendantsAreListedFlatWithTheirPath()
    {
        var document = Document(
            Shadowed("glow", "scan", "Scan for lamps."),
            Shadowed("clime", "tune", "Tune it.") with { Path = ["wasm"] });

        var entries = Assert.IsType<JsonArray>(document["shadowed"]);
        Assert.Equal(2, entries.Count);

        // Flat, because nesting each entry at its place in the tree would recreate the very
        // collision that put it here.
        Assert.Equal([], ((JsonArray)entries[0]!["path"]!).Select(n => (string?)n));
        Assert.Equal(["wasm"], ((JsonArray)entries[1]!["path"]!).Select(n => (string?)n));
    }

    [Fact]
    public void HiddenIsStrippedFromTheMachineViewToo()
    {
        var hidden = Shadowed("glow", "scan", "Scan for lamps.") with
        {
            Command = CommandBuilder.Create("glow.scan", "scan")
                .Subcommand("glow.scan.debug", "debug", s => s.Hidden())
                .Subcommand("glow.scan.deep", "deep")
                .Build(),
        };

        // Hidden means hidden in both renderings; a script reading it out of --help --json would
        // be exactly the wrong audience to expose it to.
        var subcommands = Assert.IsType<JsonArray>(
            Document(hidden)["shadowed"]![0]!["command"]!["subcommands"]);
        Assert.Equal(["deep"], subcommands.Select(n => (string?)n!["name"]));

        var withHidden = Assert.IsType<JsonArray>(
            Document(hidden, includeHidden: true)["shadowed"]![0]!["command"]!["subcommands"]);
        Assert.Equal(["debug", "deep"], withHidden.Select(n => (string?)n!["name"]));
    }

    [Fact]
    public void AnUnsetPathIsEmptyRatherThanDefault()
    {
        // ImmutableArray's default is not an empty array, and a caller that omits Path must not
        // hand the renderers something that throws on enumeration.
        var shadowed = new ShadowedCommand
        {
            SourceId = "glow",
            Command = CommandBuilder.Create("glow.scan", "scan").Build(),
        };

        Assert.False(shadowed.Path.IsDefault);
        Assert.Empty(shadowed.Path);
    }

    // ---- Fixtures ---------------------------------------------------------------------------

    private static ShadowedCommand Shadowed(string source, string name, string summary)
        => new()
        {
            Path = [],
            SourceId = source,
            Command = CommandBuilder.Create(source + "." + name, name).Summary(summary).Build(),
        };

    private static CommandDescriptor Group()
        => CommandBuilder.Create("acme.build", "build")
            .Summary("Compiles the project")
            .Subcommand("acme.build.wasm", "wasm", s => s.Summary("Builds a WebAssembly target"))
            .Subcommand("acme.build.native", "native", s => s.Summary("Builds a native target"))
            .Build();

    private static HelpRequest Request(bool includeHidden, params ShadowedCommand[] shadowed)
    {
        var command = Group();
        var validation = DescriptorValidator.Validate(command);
        Assert.True(validation.IsValid, validation.ToMessage());

        return new HelpRequest
        {
            Syntax = CommandSyntax.Create(command, new ParserOptions()),
            InvocationPath = ["acme", command.Name],
            IncludeHidden = includeHidden,
            Shadowed = [.. shadowed],
        };
    }

    private static HelpModel ModelFor(params ShadowedCommand[] shadowed)
        => HelpModel.For(Request(includeHidden: false, shadowed));

    private static HelpModel ModelFor(ShadowedCommand shadowed, bool includeHidden)
        => HelpModel.For(Request(includeHidden, shadowed));

    private static JsonObject Document(params ShadowedCommand[] shadowed)
        => JsonHelpRenderer.Document(Request(includeHidden: false, shadowed));

    private static JsonObject Document(ShadowedCommand shadowed, bool includeHidden)
        => JsonHelpRenderer.Document(Request(includeHidden, shadowed));

    private static HelpSection Commands(HelpModel model)
        => model.Sections.Single(section => section.Heading == "COMMANDS");
}
