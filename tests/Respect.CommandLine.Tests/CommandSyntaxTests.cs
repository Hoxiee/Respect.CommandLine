using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers what a command answers to once the host's global options are folded in.
/// </summary>
/// <remarks>
/// A descriptor says what a command declares; a syntax says what it will actually accept. The
/// difference is where a plugin's command and its host meet, so the rules about which declaration
/// wins are a contract rather than an implementation detail.
/// </remarks>
public sealed class CommandSyntaxTests
{
    [Fact]
    public void AGlobalOptionJoinsTheCommandsOwn()
    {
        var syntax = CommandSyntax.Create(Command(), Globals(new OptionDescriptor { Name = "json" }));

        // Locals first, then the globals that survived: the order help renders them in.
        Assert.Equal("verbose json", string.Join(' ', syntax.Options.Select(option => option.Name)));
        Assert.Equal("json", Assert.Single(syntax.GlobalOptions).Name);
        Assert.Empty(syntax.Diagnostics);
    }

    [Fact]
    public void ACommandOptionShadowingAGlobalIsReportedRatherThanThrown()
    {
        // The two declarations come from parties who never met. Neither may make the other
        // unusable, and neither may take the whole application down — so the command keeps its own
        // option and the host is told.
        var syntax = CommandSyntax.Create(Command(), Globals(new OptionDescriptor
        {
            Name = "verbose",
            Arity = Arity.ExactlyOne,
        }));

        var diagnostic = Assert.Single(syntax.Diagnostics);

        Assert.Equal(DiagnosticCodes.ShadowedGlobalOption, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("verbose", diagnostic.Target);
        Assert.Empty(syntax.GlobalOptions);

        // The command's own declaration is the one in force, so this stays a flag.
        Assert.Equal(DiagnosticCodes.UnexpectedOptionValue, Assert.Single(
            ArgumentParser.Parse(Command(), ["--verbose=1"], Globals(new OptionDescriptor
            {
                Name = "verbose",
                Arity = Arity.ExactlyOne,
            })).Diagnostics).Code);
    }

    [Fact]
    public void AnAliasNeverDisplacesADeclaredName()
    {
        // Otherwise a plugin could redirect an option somebody else declared merely by aliasing
        // its name, and the option it redirected would be the one the user meant.
        var command = CommandBuilder.Create("host.build", "build")
            .Flag("color")
            .Option("force", option => option.Alias("color"))
            .Build();

        var result = ArgumentParser.Parse(command, ["--color"]);

        Assert.True(result.WasSpecified("color"));
        Assert.False(result.WasSpecified("force"));
    }

    [Fact]
    public void HiddenOptionsWorkButAreNotSuggested()
    {
        var command = CommandBuilder.Create("host.build", "build")
            .Option("secret", option => option.Hidden().Takes(ValueTypeRef.String))
            .Build();

        Assert.True(ArgumentParser.Parse(command, ["--secret", "x"]).WasSpecified("secret"));

        // Close enough to be offered if it were advertised, which is the point: hidden means not
        // advertised, not merely absent from help. An unknown option consumes nothing — a
        // misspelling gives up its arity — so the orphaned `x` surfaces as excess as well.
        var diagnostics = ArgumentParser.Parse(command, ["--secrte", "x"]).Diagnostics;

        Assert.Equal(2, diagnostics.Length);
        Assert.Equal(DiagnosticCodes.UnknownOption, diagnostics[0].Code);
        Assert.Empty(diagnostics[0].Suggestions);
        Assert.Equal(DiagnosticCodes.TooManyArguments, diagnostics[1].Code);
    }

    [Fact]
    public void ResolvingRefusesNothing()
    {
        Assert.Throws<ArgumentNullException>(() => CommandSyntax.Create(null!));
        Assert.Throws<ArgumentNullException>(() => CommandSyntax.Create(null!, ParserOptions.Default));

        // No globals is the ordinary case for a command parsed on its own, and it is not a
        // degenerate one: the syntax still resolves everything the command itself declares.
        var syntax = CommandSyntax.Create(Command(), null);

        Assert.Equal("verbose", Assert.Single(syntax.Options).Name);
        Assert.Empty(syntax.GlobalOptions);
        Assert.Empty(syntax.Diagnostics);
    }

    private static CommandDescriptor Command()
        => CommandBuilder.Create("host.build", "build").Flag("verbose", 'v').Build();

    private static ParserOptions Globals(params OptionDescriptor[] options)
        => new() { GlobalOptions = [.. options] };
}
