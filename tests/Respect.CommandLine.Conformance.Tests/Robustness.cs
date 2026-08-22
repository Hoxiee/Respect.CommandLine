using System.Collections.Immutable;
using System.Diagnostics;
using Xunit;

namespace Respect.CommandLine.Conformance;

/// <summary>
/// Proves the parser and the router never crash and never hang on arbitrary input.
/// </summary>
/// <remarks>
/// <para>
/// The conformance suite pins what the parser <em>should</em> do; this suite pins what it must
/// <em>never</em> do. A parser that survives junk is a parser you can feed the output of a
/// completion script or a shell's globbing without a try/catch around the call.
/// </para>
/// <para>
/// Determinism is what makes the rest worth asserting: a parser whose behaviour depended on a
/// hash seed or a wall clock could not be fuzzed at all, because a failure would not reproduce.
/// Every seed is fixed and every rendering is a pure function of the input, so a red run here
/// names the exact line that broke it.
/// </para>
/// </remarks>
public sealed class Robustness
{
    /// <summary>
    /// A sentinel that only exists to stand in for the 10000-character token in
    /// <see cref="PathologicalTokensNeverThrow"/>: an attribute argument must be a constant, and a
    /// ten thousand <c>x</c>s are not one. The NUL characters make it impossible to collide with
    /// any real token in the same table.
    /// </summary>
    private const string LongTokenMarker = "\0LONG\0";

    /// <summary>
    /// The command every unqualified case below is parsed and routed against.
    /// </summary>
    /// <remarks>
    /// Covers each arity the parser distinguishes — flags to bundle, a required value, a
    /// repeatable option, a multi-value option, and a variadic positional argument — so that a
    /// crash on one shape does not hide behind a fixture that never exercised it.
    /// </remarks>
    private static readonly CommandDescriptor Fixture = CommandBuilder.Create("robustness.probe", "probe")
        .Flag("verbose", 'v')
        .Flag("quiet", 'q')
        .Option("output", option => option.Short('o').Takes(ValueTypeRef.Path))
        .Option("tag", option => option.Takes(ValueTypeRef.String).Repeatable())
        .Option("exclude", option => option.TakesMany(ValueTypeRef.String))
        .Argument("file", argument => argument.Many(0))
        .Build();

    /// <summary>
    /// The tokens a fuzzed line is drawn from: every pathological token above plus the plausible
    /// ones a real command line is made of. A fuzz that only threw garbage would miss the bugs
    /// that need a plausible prefix before the junk to trigger.
    /// </summary>
    private static readonly string[] Alphabet =
    [
        "-", "--", "---", "--=", "--=x", "-=", "--a=b=c", "-o", "--no-", "--no-=", "",
        "-vvvvvvvvvvvvvvvvvvvv", new string('x', 10000), "--опция=значение", "--😀",
        "-v", "-q", "-vq", "--tag", "a", "--output", "x,y", "-12",
    ];

    /// <summary>
    /// Each of these single tokens must parse, whatever it is. The shapes that used to crash
    /// parsers are the obvious ones — a dash with nothing after it, a <c>--</c> with a dangling
    /// <c>=</c>, a negatable option's empty <c>no-</c> form — and the ones that crash the parser
    /// that sees everything else fine: the huge token, non-ASCII text, an emoji.
    /// </summary>
    /// <param name="token">The single argument.</param>
    [Theory]
    [InlineData("-")]
    [InlineData("--")]
    [InlineData("---")]
    [InlineData("--=")]
    [InlineData("--=x")]
    [InlineData("-=")]
    [InlineData("--a=b=c")]
    [InlineData("-o")]
    [InlineData("--no-")]
    [InlineData("--no-=")]
    [InlineData("")]
    [InlineData("-vvvvvvvvvvvvvvvvvvvv")]
    [InlineData("\0LONG\0")]
    [InlineData("--опция=значение")]
    [InlineData("--😀")]
    public void PathologicalTokensNeverThrow(string token)
    {
        ArgumentParser.Parse(Fixture, [token == LongTokenMarker ? new string('x', 10000) : token]);
    }

    /// <summary>
    /// A batch of randomly assembled lines, per fixed seed, checked against every invariant below
    /// on both the parser and the router.
    /// </summary>
    /// <param name="seed">The random seed; fixed so a failure reproduces.</param>
    /// <remarks>
    /// <para>
    /// A fixed seed is the whole point: <see cref="Random(int)"/> is deterministic, so the same 500
    /// lines are generated on every run, and a red run can be replayed. <c>Random.Shared</c> would
    /// make the suite pass differently every time — impossible to debug, worthless as a regression
    /// guard.
    /// </para>
    /// <para>
    /// Termination is asserted once per seed's whole batch, not per parse: a per-parse timing is
    /// hostage to whatever else the machine is doing, and a single generous budget on the batch
    /// catches a hang without being flaky.
    /// </para>
    /// </remarks>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(12345)]
    public async Task FuzzedLinesNeverCrashLoseTokensOrHang(int seed)
    {
        var random = new Random(seed);
        var catalog = await BuildCatalog();
        var stopwatch = Stopwatch.StartNew();

        for (var sample = 0; sample < 500; sample++)
        {
            var arguments = new string[random.Next(0, 13)];

            for (var index = 0; index < arguments.Length; index++)
            {
                arguments[index] = Alphabet[random.Next(Alphabet.Length)];
            }

            CheckParserInvariants(arguments);
            CheckRouterInvariants(catalog, arguments);
        }

        stopwatch.Stop();
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(30),
            $"Seed {seed} took {stopwatch.Elapsed} for 500 parses; something hung.");
    }

    /// <summary>
    /// The parser-side invariants that must hold for every generated line.
    /// </summary>
    /// <param name="args">The arguments.</param>
    /// <remarks>
    /// Parsed twice so that determinism is checked against a fresh result rather than a cached
    /// one — a parser that mutated its first result would pass a single-parse check.
    /// </remarks>
    private static void CheckParserInvariants(string[] args)
    {
        var first = ArgumentParser.Parse(Fixture, args);
        AssertAllTokenIndicesInBounds(first, args.Length);

        var second = ArgumentParser.Parse(Fixture, args);
        Assert.Equal(Render(first), Render(second));

        var anyError = false;

        foreach (var diagnostic in first.Diagnostics)
        {
            Assert.False(string.IsNullOrEmpty(diagnostic.Code), "A diagnostic must carry a code.");
            Assert.False(string.IsNullOrEmpty(diagnostic.Message), "A diagnostic must carry a message.");

            if (diagnostic.Severity == DiagnosticSeverity.Error)
            {
                anyError = true;
            }
        }

        // HasErrors is the observable contract of the parse, so it must agree with what the
        // diagnostics themselves say: a line that reports an error yet is marked clean would let a
        // caller execute it.
        Assert.Equal(anyError, first.HasErrors);
    }

    /// <summary>
    /// Every token index the result carries must point back into the array that produced it.
    /// </summary>
    /// <param name="result">The parse.</param>
    /// <param name="length">The argument count, as bound on the original array.</param>
    /// <remarks>
    /// A stale index — pointing past the end, or at a position the argument never occupied — is a
    /// bug of the worst kind: it does not throw, it lies, and the lie later shows up as a renderer
    /// highlighting the wrong token.
    /// </remarks>
    private static void AssertAllTokenIndicesInBounds(ParseResult result, int length)
    {
        foreach (var option in result.Options)
        {
            foreach (var occurrence in option.Occurrences)
            {
                Assert.InRange(occurrence.TokenIndex, 0, length - 1);

                foreach (var value in occurrence.Values)
                {
                    Assert.InRange(value.TokenIndex, 0, length - 1);
                }
            }
        }

        foreach (var argument in result.Arguments)
        {
            foreach (var value in argument.Values)
            {
                Assert.InRange(value.TokenIndex, 0, length - 1);
            }
        }

        foreach (var diagnostic in result.Diagnostics)
        {
            if (diagnostic.TokenIndex is int index)
            {
                Assert.InRange(index, 0, length - 1);
            }
        }
    }

    /// <summary>
    /// The router must not lose or duplicate a token on any branch.
    /// </summary>
    /// <param name="catalog">The catalog to route against.</param>
    /// <param name="args">The arguments.</param>
    /// <remarks>
    /// Routing partitions the line into command names and leftovers; anything it is not a partition
    /// of is a bug. A token that vanished would have been silently eaten by a walk that stopped one
    /// step late, and a line twice the size it started as would mean the walk re-read a name.
    /// </remarks>
    private static void CheckRouterInvariants(CommandCatalog catalog, string[] args)
    {
        var route = CommandRouter.Route(catalog, args);
        Assert.Equal(args.Length, route.Path.Length + route.Remaining.Length);
    }

    /// <summary>
    /// Builds the small catalog both routing branches of the fuzz walk against.
    /// </summary>
    /// <returns>The catalog.</returns>
    /// <remarks>
    /// One group with a child, so both the "this token names a subcommand" and the "this token is
    /// an operand, stop walking" branches are exercised by the same fuzz.
    /// </remarks>
    private static async Task<CommandCatalog> BuildCatalog()
    {
        var registry = new CommandRegistry();
        using var registration = registry.Register([
            CommandBuilder.Create("robustness.build", "build").ToContribution("robustness"),
            CommandBuilder.Create("robustness.build.drill", "drill").ToContribution("robustness", "build")]);

        return await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Renders a parse as one deterministic string, for the equality that proves a re-parse
    /// produces the same result.
    /// </summary>
    /// <param name="result">The parse.</param>
    /// <returns>The rendering.</returns>
    /// <remarks>
    /// Purely a fingerprint: it only has to be stable, not to match the conformance suite's
    /// rendering, and it is deliberately flat — option count, values, arguments, tail and
    /// diagnostics, joined in a fixed order — so that two results that differ anywhere render
    /// differently.
    /// </remarks>
    private static string Render(ParseResult result)
    {
        var parts = new List<string>();

        foreach (var option in result.Options)
        {
            var values = string.Join('|', option.Values.Select(value => value.Text));
            parts.Add($"--{option.Name}:{option.Count}:{values}");
        }

        foreach (var argument in result.Arguments)
        {
            var values = string.Join('|', argument.Values.Select(value => value.Text));
            parts.Add($"<{argument.Name}>:{values}");
        }

        parts.Add("tail:" + string.Join('|', result.UnparsedTokens));

        foreach (var diagnostic in result.Diagnostics)
        {
            parts.Add($"{diagnostic.Code}:{diagnostic.Message}:{diagnostic.TokenIndex?.ToString() ?? "-"}");
        }

        return string.Join(' ', parts);
    }
}
