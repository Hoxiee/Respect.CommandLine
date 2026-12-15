using System.Collections.Immutable;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers how a command line is walked down the catalog to the command it names.
/// </summary>
/// <remarks>
/// <para>
/// Routing is the step that makes a plugin's command reachable: the tree it walks is a snapshot
/// built from contributions the host never compiled against. These tests therefore go through a
/// real registry, so what is asserted is what a plugin author actually gets.
/// </para>
/// <para>
/// The recurring question is where routing stops. Stopping too late steals a command's operand;
/// stopping too early leaves a subcommand unreached. Every case below is one answer to it.
/// </para>
/// </remarks>
public sealed class CommandRouterTests
{
    [Fact]
    public async Task ARootCommandIsResolved()
    {
        var result = await Route("build");

        Assert.True(result.IsResolved);
        Assert.Equal("build", string.Join(' ', result.Path));
        Assert.Empty(result.Remaining);
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task ASubcommandIsResolved()
    {
        var result = await Route("build", "wasm");

        Assert.Equal(new CommandId("host.build.wasm"), result.Command!.Id);
        Assert.Equal("build wasm", string.Join(' ', result.Path));
    }

    [Fact]
    public async Task WhatIsLeftIsHandedToTheParserWithItsIndices()
    {
        var result = await Route("build", "-j4", "x");

        Assert.Equal("build", result.Command!.Name);
        Assert.Equal("-j4 x", Join(result.Remaining));

        // The indices are the original argument positions, so a diagnostic can still point at the
        // argument the user typed rather than at an offset into the leftovers.
        Assert.Equal("1 2", string.Join(' ', result.Remaining.Select(token => token.Index)));
    }

    [Fact]
    public async Task AGlobalOptionMayComeBeforeTheCommand()
    {
        var result = await Route("--verbose", "build");

        Assert.Equal("build", result.Command!.Name);
        Assert.Equal("--verbose", Join(result.Remaining));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task AGlobalOptionsValueIsNotMistakenForACommand()
    {
        // `--config` takes a value, so `build` here is a file name, not a command. The router has
        // to know this or it would resolve the wrong command and hand the parser a hole where its
        // value should be.
        var result = await Route(["--config", "build", "test"]);

        Assert.Equal("test", result.Command!.Name);
        Assert.Equal("--config build", Join(result.Remaining));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task AnAbbreviatedGlobalOptionsValueIsNotMistakenEither()
    {
        var result = await Route(["--conf", "build", "test"]);

        Assert.Equal("test", result.Command!.Name);
        Assert.Equal("--conf build", Join(result.Remaining));
    }

    [Fact]
    public async Task AnUnknownCommandIsReportedWithSuggestions()
    {
        var result = await Route("buld");
        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.False(result.IsResolved);
        Assert.True(result.HasErrors);
        Assert.Equal(DiagnosticCodes.UnknownCommand, diagnostic.Code);
        Assert.Equal("buld", diagnostic.Target);
        Assert.Equal(0, diagnostic.TokenIndex);
        Assert.Contains("build", diagnostic.Suggestions);
    }

    [Fact]
    public async Task AnUnknownSubcommandIsReportedAgainstTheCommandThatWasFound()
    {
        var result = await Route("build", "wsm");
        var diagnostic = Assert.Single(result.Diagnostics);

        // The command that did resolve is still returned, because that is whose help answers the
        // question the user just failed to ask.
        Assert.Equal("build", result.Command!.Name);
        Assert.Equal(DiagnosticCodes.UnknownCommand, diagnostic.Code);
        Assert.Contains("build", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("wasm", diagnostic.Suggestions);
    }

    [Fact]
    public async Task ATokenACommandCouldTakeAsAnOperandEndsTheWalkQuietly()
    {
        // `exec` declares an argument, so `ls` is plausibly its operand rather than a subcommand
        // nobody registered. Guessing wrong here would reject a perfectly good command line. The
        // shape — children yet an operand — can only arise through mounting, which is why it is
        // worth pinning: a descriptor that declared both together would have been refused.
        var result = await Route("exec", "ls");

        Assert.Equal("exec", result.Command!.Name);
        Assert.Equal("ls", Join(result.Remaining));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task ALeafEndsTheWalkEvenWhenTheNextTokenNamesACommand()
    {
        // `test` declares an operand and has no children, so `build` belongs to it — a leaf's
        // operands are not searched for commands, or no command could ever take an operand that
        // shares a name with one. The declared argument makes "operand" literal; the walk stops
        // at the leaf for a childless command whether or not one is declared.
        var result = await Route("test", "build");

        Assert.Equal("test", result.Command!.Name);
        Assert.Equal("build", Join(result.Remaining));
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task NothingAfterTheSeparatorIsTreatedAsACommandName()
    {
        var result = await Route("--", "build");

        // Unresolved and yet not an error: a line that names no command means "show me the
        // commands", which is the host's business rather than a routing failure.
        Assert.False(result.IsResolved);
        Assert.False(result.HasErrors);
        Assert.Empty(result.Diagnostics);
        Assert.Equal("-- build", Join(result.Remaining));
    }

    [Fact]
    public async Task AnEmptyLineResolvesNothingAndComplainsAboutNothing()
    {
        var result = await Route([]);

        Assert.False(result.IsResolved);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.Remaining);
        Assert.Equal("<unresolved>", result.ToString());
    }

    [Fact]
    public async Task AnAliasRoutesAndThePathEchoesWhatWasTyped()
    {
        var result = await Route("b");

        // Two paths, deliberately: one to quote back to the user, one that is canonical. A command
        // reached by an alias is the same command under a different spelling.
        Assert.Equal("b", string.Join(' ', result.Path));
        Assert.Equal("build", string.Join(' ', result.Command!.Path));
    }

    [Fact]
    public async Task AShadowedCommandIsReachedByItsQualifiedName()
    {
        var catalog = await Catalog(
            CommandBuilder.Create("host.build", "build").ToContribution("host"),
            CommandBuilder.Create("acme.build", "build").ToContribution("acme"));

        var result = CommandRouter.Route(catalog, ["acme:build"]);

        Assert.Equal(new CommandId("acme.build"), result.Command!.Id);
        Assert.Equal("acme:build", string.Join(' ', result.Path));
    }

    [Fact]
    public async Task ADeprecatedCommandStillRoutesAndSaysSo()
    {
        var catalog = await Catalog(
            CommandBuilder.Create("host.old", "old").Deprecated("Use 'build' instead.").ToContribution("host"));

        var result = CommandRouter.Route(catalog, ["old"]);
        var diagnostic = Assert.Single(result.Diagnostics);

        Assert.True(result.IsResolved);
        Assert.False(result.HasErrors);
        Assert.Equal(DiagnosticCodes.Deprecated, diagnostic.Code);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("Use 'build' instead.", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHiddenCommandRoutesButIsNotSuggested()
    {
        var catalog = await Catalog(
            CommandBuilder.Create("host.internal", "internal-thing").Hidden().ToContribution("host"));

        Assert.True(CommandRouter.Route(catalog, ["internal-thing"]).IsResolved);
        Assert.Empty(Assert.Single(CommandRouter.Route(catalog, ["internal-thin"]).Diagnostics).Suggestions);
    }

    [Fact]
    public async Task SuggestionsCanBeTurnedOff()
    {
        var catalog = await Catalog(CommandBuilder.Create("host.build", "build").ToContribution("host"));
        var result = CommandRouter.Route(catalog, ["buld"], new ParserOptions { EnableSuggestions = false });

        Assert.Equal(DiagnosticCodes.UnknownCommand, Assert.Single(result.Diagnostics).Code);
        Assert.Empty(Assert.Single(result.Diagnostics).Suggestions);
    }

    [Fact]
    public async Task RoutingAndParsingComposeIntoOnePass()
    {
        // The whole point of the split: the router finds the command, the parser reads the rest,
        // and neither needed to know what the other would find.
        var catalog = await Catalog(
            CommandBuilder.Create("host.build", "build")
                .Option("output", option => option.Short('o').Takes(ValueTypeRef.Path))
                .Argument("target", argument => argument.Optional())
                .ToContribution("host"),
            CommandBuilder.Create("host.build.wasm", "wasm")
                .Option("optimize", option => option.Short('O').Takes(ValueTypeRef.String))
                .ToContribution("host", "build"));

        var route = CommandRouter.Route(catalog, ["build", "wasm", "-O2", "release"]);
        var parse = ArgumentParser.Parse(CommandSyntax.Create(route.Command!.Descriptor), route.Remaining);

        Assert.Equal("build wasm", string.Join(' ', route.Path));
        Assert.True(parse.TryGetOption("optimize", out var optimize));
        Assert.Equal("2", optimize.Values[0].Text);

        // `wasm` declares no arguments, so `release` has nowhere to go and is reported against the
        // subcommand rather than silently ignored.
        Assert.Equal(DiagnosticCodes.TooManyArguments, Assert.Single(parse.Diagnostics).Code);
        Assert.Equal(3, Assert.Single(parse.Diagnostics).TokenIndex);
    }

    [Fact]
    public async Task RoutingRefusesNonsenseInsteadOfCrashing()
    {
        var catalog = await Catalog(CommandBuilder.Create("host.build", "build").ToContribution("host"));

        Assert.Throws<ArgumentNullException>(() => CommandRouter.Route(null!, ["build"]));
        Assert.Throws<ArgumentNullException>(() => CommandRouter.Route(catalog, (string[])null!));

        // A null element is read as empty text rather than throwing: an argument array comes from
        // outside, and the worst it should be able to do is name no command.
        Assert.False(CommandRouter.Route(catalog, [null!]).IsResolved);
        Assert.False(CommandRouter.Route(catalog, default(ImmutableArray<InputToken>)).IsResolved);
        Assert.False(CommandRouter.Route(CommandCatalog.Empty, ["build"]).IsResolved);
    }

    [Fact]
    public async Task AVariadicGlobalOptionConsumesValuesExactlyAsTheParserDoes()
    {
        var catalog = await Catalog(
            CommandBuilder.Create("host.build", "build").ToContribution("host"),
            CommandBuilder.Create("host.test", "test").ToContribution("host"));
        var options = new ParserOptions
        {
            GlobalOptions =
            [
                new OptionDescriptor { Name = "include", Arity = Arity.OneOrMore },
                new OptionDescriptor { Name = "pair", Arity = new Arity(1, 2) },
            ],
        };

        // The parser takes every non-option token after a variadic option as its value until an
        // option starts. `build` here is the second include value, so no command is named.
        var swallowed = CommandRouter.Route(catalog, ["--include", "a", "build"], options);

        Assert.False(swallowed.IsResolved);
        Assert.Empty(swallowed.Diagnostics);
        Assert.Equal("--include a build", Join(swallowed.Remaining));

        // A bounded option stops taking values at its maximum; the next token is a command again.
        var bounded = CommandRouter.Route(catalog, ["--pair", "a", "build", "test"], options);

        Assert.True(bounded.IsResolved);
        Assert.Equal("test", bounded.Command!.Name);
        Assert.Equal("--pair a build", Join(bounded.Remaining));
    }

    /// <summary>
    /// The tree every unqualified case here routes against.
    /// </summary>
    /// <param name="arguments">The command line.</param>
    /// <returns>The route.</returns>
    /// <remarks>
    /// A group with children, a leaf, and a command that takes an operand — the three shapes the
    /// stopping rules differ between — plus one global option that takes a value, which is what
    /// makes a token before the command name ambiguous. `exec` takes an operand yet has a child:
    /// a descriptor declaring both together is refused at registration, so the child can only be
    /// mounted under it, and the fixture says so in two contributions rather than one.
    /// </remarks>
    private static async Task<RouteResult> Route(params string[] arguments)
    {
        var catalog = await Catalog(
            CommandBuilder.Create("host.build", "build")
                .Alias("b")
                .Subcommand("host.build.wasm", "wasm")
                .ToContribution("host"),
            CommandBuilder.Create("host.test", "test")
                .Argument("target", argument => argument.Optional())
                .ToContribution("host"),
            CommandBuilder.Create("host.exec", "exec")
                .Argument("program", argument => argument.Required())
                .ToContribution("host"),
            CommandBuilder.Create("host.exec.list", "list").ToContribution("host", "exec"));

        return CommandRouter.Route(catalog, arguments, new ParserOptions
        {
            GlobalOptions =
            [
                new OptionDescriptor { Name = "verbose", Short = 'v' },
                new OptionDescriptor { Name = "config", Arity = Arity.ExactlyOne },
            ],
        });
    }

    private static async Task<CommandCatalog> Catalog(params CommandContribution[] contributions)
    {
        var registry = new CommandRegistry();
        using var token = registry.Register(contributions);

        return await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
    }

    private static string Join(ImmutableArray<InputToken> tokens)
        => string.Join(' ', tokens.Select(token => token.Text));
}
