using System.Collections.Immutable;
using Xunit;

namespace Respect.CommandLine.Conformance;

/// <summary>
/// Pins that routing and parsing read an option token the same way.
/// </summary>
/// <remarks>
/// <para>
/// The two run in sequence over one line: the router decides which tokens are command names and
/// hands the rest to the parser. To do that it has to answer the question the parser will answer
/// again — in <c>run -o build</c>, whether <c>build</c> is a subcommand or the value of <c>-o</c>.
/// Two answers to it means the line means one thing while it is routed and another while it is
/// read, and the symptom is never the disagreement itself but a stray "unknown option" or a
/// subcommand silently eaten as a value.
/// </para>
/// <para>
/// Both now ask <see cref="CommandSyntax.PendingValueOption"/>, so the property below is a fact
/// about one table rather than a coincidence between two. The fixtures are the cases where a
/// second implementation drifted: a global option shadowed by a command's own, an abbreviation
/// that a <c>no-</c> form makes ambiguous, and a bundle whose value-taking letter is not last.
/// </para>
/// </remarks>
public sealed class RouterParserAgreement
{
    /// <summary>
    /// A global option whose long name a command redeclares, and whose short letter therefore
    /// stops resolving there as well.
    /// </summary>
    /// <remarks>
    /// <see cref="CommandSyntax"/> drops a shadowed global whole: the command's <c>--output</c>
    /// wins, and <c>-o</c> stops meaning anything, because half a global option — its letter
    /// without its name — is not a thing the parser can honour.
    /// </remarks>
    private static readonly ImmutableArray<OptionDescriptor> ShadowedGlobal =
    [
        new OptionDescriptor
        {
            Name = "output",
            Short = 'o',
            Arity = Arity.ExactlyOne,
            ValueType = ValueTypeRef.Path,
        },
    ];

    /// <summary>
    /// A global that a <c>--no-</c> form competes with, so that <c>--no</c> abbreviates two things.
    /// </summary>
    private static readonly ImmutableArray<OptionDescriptor> CompetingAbbreviation =
    [
        new OptionDescriptor { Name = "nodes", Arity = Arity.ExactlyOne, ValueType = ValueTypeRef.String },
        new OptionDescriptor { Name = "color", SupportsNegation = true },
    ];

    [Fact]
    public async Task AShadowedGlobalsLetterDoesNotSwallowASubcommand()
    {
        var options = new ParserOptions { GlobalOptions = ShadowedGlobal };
        var group = CommandBuilder.Create("agreement.run", "run")
            .Flag("output")
            .Subcommand("agreement.run.build", "build")
            .Build();

        var route = await Route(group, options, "run", "-o", "build");

        // `build` is a subcommand, not the value of a `-o` that no longer resolves. Routing it as a
        // value used to leave the parser reporting an unknown option and an unexpected argument for
        // a line the router had already read as sound.
        Assert.Equal(["run", "build"], route.Path);
        Assert.Equal(["-o"], Texts(route.Remaining));
    }

    [Fact]
    public async Task AnAmbiguousAbbreviationDoesNotSwallowACommand()
    {
        var options = new ParserOptions { GlobalOptions = CompetingAbbreviation };
        var route = await Route(CommandBuilder.Create("agreement.build", "build").Build(), options, "--no", "build");

        // `--no` abbreviates both `--nodes`, which takes a value, and `--no-color`, which does not.
        // Neither the router nor the parser gets to pick one: the parser calls it ambiguous, and the
        // router must leave the following token alone so the command is still found.
        Assert.Equal(["build"], route.Path);
        Assert.Equal(["--no"], Texts(route.Remaining));
    }

    [Fact]
    public async Task AValueTakingLetterMidBundleDoesNotReachForward()
    {
        var options = new ParserOptions
        {
            GlobalOptions =
            [
                new OptionDescriptor { Name = "verbose", Short = 'v' },
                new OptionDescriptor
                {
                    Name = "output",
                    Short = 'o',
                    Arity = Arity.ExactlyOne,
                    ValueType = ValueTypeRef.Path,
                },
            ],
        };

        var route = await Route(CommandBuilder.Create("agreement.build", "build").Build(), options, "-ox", "build");

        // `-ox` already carries its value in the `x`, so `build` is the command. Only a cluster
        // ending in a value-taking letter reaches for the next token.
        Assert.Equal(["build"], route.Path);
        Assert.Equal(["-ox"], Texts(route.Remaining));
    }

    [Fact]
    public async Task AnOptionIsReadAgainstTheCommandItFollowsRatherThanTheOneBeforeIt()
    {
        var options = new ParserOptions
        {
            GlobalOptions = [new OptionDescriptor { Name = "verbose", Short = 'v' }],
        };

        var group = CommandBuilder.Create("agreement.run", "run")
            .Subcommand("agreement.run.deploy", "deploy", deploy => deploy
                .Option("target", option => option.Takes(ValueTypeRef.String))
                .Subcommand("agreement.run.deploy.staging", "staging"))
            .Build();

        var route = await Route(group, options, "run", "-v", "deploy", "--target", "staging");

        // `--target` is declared by `deploy`, not by `run`, and `staging` is one of deploy's own
        // subcommands. Whether it is a command name or the value of `--target` therefore depends on
        // which command's table the token is read against — and the walk must have moved on to
        // deploy's by the time it gets there. A table resolved once at the top would find no
        // `--target`, leave `staging` alone, and route it as a third command.
        Assert.Equal(["run", "deploy"], route.Path);
        Assert.Equal(["-v", "--target", "staging"], Texts(route.Remaining));
    }

    /// <summary>
    /// The property behind the fixtures: whatever the router stepped over as a value, the parser
    /// must also read as a value rather than as an operand of its own.
    /// </summary>
    /// <param name="seed">The fuzz seed.</param>
    /// <remarks>
    /// Checked by re-asking the resolved syntax about each token the router left behind: a token
    /// the syntax says is waiting for a value must be followed, in the remainder, by the token the
    /// router placed after it. Anything else means the router partitioned the line one way and the
    /// parse will read it another.
    /// </remarks>
    [Theory]
    [InlineData(3)]
    [InlineData(11)]
    [InlineData(404)]
    public async Task RoutingAndParsingAgreeOnEveryFuzzedLine(int seed)
    {
        string[] alphabet =
        [
            "-o", "-ox", "-v", "-vo", "-vox", "--output", "--out", "--no", "--nodes", "--no-color",
            "--output=x", "--", "-", "build", "run", "x", "",
        ];

        var options = new ParserOptions
        {
            GlobalOptions =
            [
                new OptionDescriptor { Name = "verbose", Short = 'v' },
                new OptionDescriptor { Name = "color", SupportsNegation = true },
                new OptionDescriptor
                {
                    Name = "output",
                    Short = 'o',
                    Arity = Arity.ExactlyOne,
                    ValueType = ValueTypeRef.Path,
                },
                new OptionDescriptor { Name = "nodes", Arity = Arity.ExactlyOne, ValueType = ValueTypeRef.String },
            ],
        };

        var catalog = await Catalog(
            CommandBuilder.Create("agreement.run", "run").Flag("output").Build(),
            CommandBuilder.Create("agreement.build", "build")
                .Subcommand("agreement.build.drill", "drill")
                .Build());

        var random = new Random(seed);

        for (var sample = 0; sample < 400; sample++)
        {
            var arguments = new string[random.Next(0, 7)];

            for (var index = 0; index < arguments.Length; index++)
            {
                arguments[index] = alphabet[random.Next(alphabet.Length)];
            }

            var route = CommandRouter.Route(catalog, arguments, options);
            var descriptor = route.Command?.Descriptor;

            if (descriptor is null)
            {
                continue;
            }

            var syntax = CommandSyntax.Create(descriptor, options);
            var remaining = route.Remaining;
            for (var index = 0; index < remaining.Length - 1; index++)
            {
                if (string.Equals(remaining[index].Text, "--", StringComparison.Ordinal))
                {
                    break;
                }

                if (syntax.PendingValueOption(remaining[index].Text, options.AllowAbbreviations) is null)
                {
                    continue;
                }

                // The parser will pair this token with whatever argument stood next to it on the
                // original line. It can only do that if the router kept the two adjacent — a name
                // routed out from between them would leave the parser reading a value that was
                // never offered as one. Compared by original index, not by text, because the same
                // spelling may occur twice.
                Assert.Equal(remaining[index].Index + 1, remaining[index + 1].Index);
                index++;
            }

            // The partition itself, restated per seed: a router that agreed about values while
            // losing a token would satisfy the loop above and still be wrong.
            Assert.Equal(arguments.Length, route.Path.Length + route.Remaining.Length);
        }
    }

    private static async Task<RouteResult> Route(
        CommandDescriptor command, ParserOptions options, params string[] arguments)
        => CommandRouter.Route(await Catalog(command), arguments, options);

    private static async Task<CommandCatalog> Catalog(params CommandDescriptor[] commands)
    {
        var registry = new CommandRegistry();

        foreach (var command in commands)
        {
            registry.Register(new CommandContribution { Descriptor = command, SourceId = "agreement" });
        }

        return await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
    }

    private static string[] Texts(ImmutableArray<InputToken> tokens)
        => [.. tokens.Select(token => token.Text)];
}
