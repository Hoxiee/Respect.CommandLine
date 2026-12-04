using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers how a flat set of contributions becomes a command tree.
/// </summary>
/// <remarks>
/// <para>
/// These tests go through <see cref="CommandRegistry"/> rather than the internal builder, because
/// the resolution rules are a public contract: a plugin author needs to know what happens when
/// their command's name is already taken, and a host needs to know what it can rely on. Testing
/// the seam a plugin actually uses keeps that contract honest.
/// </para>
/// <para>
/// The recurring theme is that a broken or greedy contribution costs its author a command and
/// nothing else. A CLI that stops working because one plugin is wrong is not a plugin host.
/// </para>
/// </remarks>
public sealed class CommandCatalogTests
{
    [Fact]
    public async Task RootCommandsKeepTheirRegistrationOrder()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("host.build", "build").ToContribution("host"),
            CommandBuilder.Create("host.test", "test").ToContribution("host"));

        // Order is a declaration, not an accident: it is the order help lists commands in.
        Assert.Equal(["build", "test"], catalog.Roots.Select(command => command.Name));
        Assert.Empty(catalog.Diagnostics);
    }

    [Fact]
    public async Task InlineSubcommandsBecomeChildren()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("host.build", "build")
                .Subcommand("host.build.wasm", "wasm")
                .ToContribution("host"));

        Assert.True(catalog.TryGetByPath(["build", "wasm"], out var wasm));
        Assert.Equal(new CommandId("host.build.wasm"), wasm!.Id);
        Assert.Equal(2, catalog.Count);
    }

    [Fact]
    public async Task ParentPathMountsIntoACommandTheContributorNeverSaw()
    {
        // The requirement the whole design exists for. The plugin has no access to the host's
        // descriptor and could not have declared this relationship inline.
        var catalog = await Resolve(
            CommandBuilder.Create("host.build", "build").ToContribution("host"),
            CommandBuilder.Create("acme.build.wasm", "wasm").ToContribution("acme", "build"));

        Assert.True(catalog.TryGetByPath(["build", "wasm"], out var wasm));
        Assert.Equal("acme", wasm!.SourceId);
        Assert.Equal("host", Assert.Single(catalog.Roots).SourceId);
    }

    [Fact]
    public async Task AChildMayBeRegisteredBeforeItsParent()
    {
        // A host cannot control the order plugins finish loading in, so mounting cannot depend
        // on it.
        var catalog = await Resolve(
            CommandBuilder.Create("acme.build.wasm", "wasm").ToContribution("acme", "build"),
            CommandBuilder.Create("host.build", "build").ToContribution("host"));

        Assert.True(catalog.TryGetByPath(["build", "wasm"], out _));
        Assert.Empty(catalog.Diagnostics);
    }

    [Fact]
    public async Task ACommandMayBeMountedUnderOneThatWasItselfMounted()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("c.deep", "deep").ToContribution("c", "build", "wasm"),
            CommandBuilder.Create("b.wasm", "wasm").ToContribution("b", "build"),
            CommandBuilder.Create("a.build", "build").ToContribution("a"));

        Assert.True(catalog.TryGetByPath(["build", "wasm", "deep"], out var deep));
        Assert.Equal("build wasm deep", string.Join(' ', deep!.Path));
        Assert.Empty(catalog.Diagnostics);
    }

    [Fact]
    public async Task MountingResolvesAgainstAliasesToo()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("host.build", "build").Alias("compile").ToContribution("host"),
            CommandBuilder.Create("acme.wasm", "wasm").ToContribution("acme", "compile"));

        // The path is matched the way a user types it, and an alias is something a user types.
        Assert.True(catalog.TryGetByPath(["build", "wasm"], out _));
    }

    [Fact]
    public async Task AnUnknownParentPathCostsOnlyThatCommand()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("host.build", "build").ToContribution("host"),
            CommandBuilder.Create("acme.wasm", "wasm").ToContribution("acme", "deploy"));

        var diagnostic = Only(catalog, DiagnosticCodes.UnknownParentPath);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("deploy", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal("build", Assert.Single(catalog.Roots).Name);
    }

    [Fact]
    public async Task MutuallyDependentMountsAreReportedRatherThanLoopingForever()
    {
        // Neither can be placed, and the round-based resolution has to notice that instead of
        // deferring them at each other indefinitely.
        var catalog = await Resolve(
            CommandBuilder.Create("a.one", "one").ToContribution("a", "two"),
            CommandBuilder.Create("b.two", "two").ToContribution("b", "one"));

        Assert.Empty(catalog.Roots);
        Assert.Equal(2, catalog.Diagnostics.Count(d => d.Code == DiagnosticCodes.UnknownParentPath));
    }

    [Fact]
    public async Task TwoContributionsCannotShareAnIdentifier()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("host.build", "build").ToContribution("host"),
            CommandBuilder.Create("host.build", "assemble").ToContribution("acme"));

        var diagnostic = Only(catalog, DiagnosticCodes.DuplicateCommandId);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("Replace", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal("build", Assert.Single(catalog.Roots).Name);
    }

    [Fact]
    public async Task ReplaceOverridesTheEarlierCommandAndKeepsItsPlace()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("host.build", "build").ToContribution("host"),
            CommandBuilder.Create("host.test", "test").ToContribution("host"),
            CommandBuilder.Create("host.build", "build").Summary("Replaced").ToContribution("acme") with
            {
                Replace = true,
            });

        // Standing in for a command means standing in its position too, so overriding a built-in
        // does not silently reorder the help listing.
        Assert.Equal(["build", "test"], catalog.Roots.Select(command => command.Name));
        Assert.Equal("acme", catalog.Roots[0].SourceId);
        Assert.Equal("Replaced", catalog.Roots[0].Descriptor.Summary);

        // Replace is reported rather than done silently, so a host diagnosing why a command
        // changed behaviour can learn who stood in for whom. Informational, not a warning: the
        // host asked for the override, so there is nothing to complain about.
        var diagnostic = Only(catalog, DiagnosticCodes.DuplicateCommandId);

        Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
        Assert.Contains("host", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("acme", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnIdentifierTakenByAnInlineSubcommandIsStillTaken()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("host.build", "build")
                .Subcommand("host.wasm", "wasm")
                .ToContribution("host"),
            CommandBuilder.Create("host.wasm", "publish").ToContribution("acme"));

        Assert.Equal(DiagnosticSeverity.Error, Only(catalog, DiagnosticCodes.DuplicateCommandId).Severity);
        Assert.False(catalog.TryGetRoot("publish", out _));
    }

    [Fact]
    public async Task PriorityDecidesWhoAnswersToAContestedName()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("acme.build", "build").ToContribution("acme"),
            CommandBuilder.Create("host.build", "build").ToContribution("host") with
            {
                Priority = CommandContribution.BuiltInPriority,
            });

        Assert.True(catalog.TryGetRoot("build", out var winner));
        Assert.Equal(new CommandId("host.build"), winner!.Id);
        Assert.False(winner.IsShadowed);
    }

    [Fact]
    public async Task TheLoserOfANameConflictStaysReachable()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("acme.build", "build").ToContribution("acme"),
            CommandBuilder.Create("host.build", "build").ToContribution("host") with
            {
                Priority = CommandContribution.BuiltInPriority,
            });

        Assert.True(catalog.TryGetRoot("acme:build", out var shadowed));
        Assert.Equal(new CommandId("acme.build"), shadowed!.Id);
        Assert.True(shadowed.IsShadowed);

        // Nothing was lost, so this is a warning: the CLI is usable and both commands work.
        var diagnostic = Only(catalog, DiagnosticCodes.CommandNameConflict);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("acme:build", diagnostic.Message, StringComparison.Ordinal);
        Assert.False(catalog.HasErrors);
        Assert.Equal(2, catalog.Count);
    }

    [Fact]
    public async Task EqualPriorityLeavesTheNameWhereItAlreadyIs()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("first.build", "build").ToContribution("first"),
            CommandBuilder.Create("second.build", "build").ToContribution("second"));

        // Registration order breaks the tie, so the result does not depend on how a host happened
        // to enumerate its plugins — and a plugin cannot take a name by loading later.
        Assert.True(catalog.TryGetRoot("build", out var winner));
        Assert.Equal(new CommandId("first.build"), winner!.Id);
    }

    [Fact]
    public async Task AShadowedCommandKeepsItsSubcommandsAndIsTypedByItsQualifiedName()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("acme.build", "build")
                .Subcommand("acme.build.wasm", "wasm")
                .ToContribution("acme"),
            CommandBuilder.Create("host.build", "build").ToContribution("host") with
            {
                Priority = CommandContribution.BuiltInPriority,
            });

        Assert.True(catalog.TryGetByPath(["acme:build", "wasm"], out var wasm));
        Assert.True(catalog.TryGetRoot("acme:build", out var shadowed));

        // The route is what a user types, which is why it is computed after every conflict is
        // settled rather than while the command is being placed — for the whole subtree, not just
        // the command that lost its name.
        Assert.Equal("acme:build", string.Join(' ', shadowed!.Path));
        Assert.Equal("acme:build wasm", string.Join(' ', wasm!.Path));
    }

    [Fact]
    public async Task AQualifiedNameWorksEvenWithoutAConflict()
    {
        var catalog = await Resolve(CommandBuilder.Create("acme.build", "build").ToContribution("acme"));

        // So that a script written while a conflict existed keeps working after it is resolved.
        Assert.True(catalog.TryGetRoot("acme:build", out var command));
        Assert.False(command!.IsShadowed);
        Assert.Equal("acme:build", command.QualifiedName);
    }

    [Fact]
    public async Task OneSourceCannotContributeTwoCommandsWithOneName()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("acme.build", "build").ToContribution("acme"),
            CommandBuilder.Create("acme.build2", "build").ToContribution("acme"));

        // Not a conflict between plugins that a policy could arbitrate: the qualified name that
        // would rescue the loser is already taken by the winner, so this is a mistake to report.
        var diagnostic = Only(catalog, DiagnosticCodes.CommandNameConflict);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(1, catalog.Count);
    }

    [Fact]
    public async Task FirstWinsDropsTheNewcomerWithoutPrintingAnything()
    {
        var catalog = await Resolve(
            ConflictPolicy.FirstWins,
            CommandBuilder.Create("first.build", "build").ToContribution("first"),
            CommandBuilder.Create("second.build", "build").ToContribution("second") with
            {
                Priority = CommandContribution.BuiltInPriority,
            });

        Assert.Equal(new CommandId("first.build"), Assert.Single(catalog.Roots).Id);
        Assert.False(catalog.TryGetRoot("second:build", out _));

        // Hidden rather than absent: the policy asks for a quiet CLI, not for the fact to be
        // unrecoverable when someone asks why their command vanished.
        Assert.Equal(DiagnosticSeverity.Hidden, Only(catalog, DiagnosticCodes.CommandNameConflict).Severity);
        Assert.False(catalog.HasErrors);
    }

    [Fact]
    public async Task FailReportsAnErrorAndDropsTheNewcomer()
    {
        var catalog = await Resolve(
            ConflictPolicy.Fail,
            CommandBuilder.Create("first.build", "build").ToContribution("first"),
            CommandBuilder.Create("second.build", "build").ToContribution("second"));

        Assert.Equal(new CommandId("first.build"), Assert.Single(catalog.Roots).Id);
        Assert.Equal(DiagnosticSeverity.Error, Only(catalog, DiagnosticCodes.CommandNameConflict).Severity);

        // The catalog is still built and still usable; refusing to run is the host's call to make.
        Assert.True(catalog.HasErrors);
    }

    [Fact]
    public async Task AnAliasIsNeverTakenFromWhoeverHoldsIt()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("host.build", "build").Alias("b").ToContribution("host"),
            CommandBuilder.Create("acme.bundle", "bundle").Alias("b").ToContribution("acme") with
            {
                Priority = CommandContribution.BuiltInPriority,
            });

        // Even with the higher priority: moving an alias silently would change what an existing
        // script means. Only the alias is lost, and the command keeps its own name.
        Assert.True(catalog.TryGetRoot("b", out var holder));
        Assert.Equal(new CommandId("host.build"), holder!.Id);
        Assert.True(catalog.TryGetRoot("bundle", out _));

        var diagnostic = Only(catalog, DiagnosticCodes.CommandNameConflict);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Equal("b", diagnostic.Target);
    }

    [Fact]
    public async Task LookupByIdReachesEveryDepth()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("host.build", "build")
                .Subcommand("host.build.wasm", "wasm", wasm => wasm.Subcommand("host.build.wasm.aot", "aot"))
                .ToContribution("host"));

        Assert.True(catalog.TryGetById(new CommandId("host.build.wasm.aot"), out var aot));
        Assert.Equal("build wasm aot", string.Join(' ', aot!.Path));
        Assert.Equal(3, catalog.Count);
        Assert.False(catalog.TryGetById(new CommandId("host.absent"), out _));
    }

    [Fact]
    public async Task EnumerateAllWalksTheWholeTreeDepthFirst()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("host.build", "build")
                .Subcommand("host.build.wasm", "wasm")
                .ToContribution("host"),
            CommandBuilder.Create("host.test", "test").ToContribution("host"));

        Assert.Equal(["build", "wasm", "test"], catalog.EnumerateAll().Select(command => command.Name));
    }

    [Fact]
    public async Task TheComposedTreeProjectsBackIntoSerializableDescriptors()
    {
        // The payoff of keeping the model free of delegates and CLR types: a tree assembled at
        // runtime out of three separate plugins comes back out as plain data that survives a
        // round trip, which is what --help --json emits and what an out-of-process command or a
        // GUI shell would consume.
        var catalog = await Resolve(
            CommandBuilder.Create("host.build", "build").Summary("Compiles").ToContribution("host"),
            CommandBuilder.Create("acme.wasm", "wasm").ToContribution("acme", "build"),
            CommandBuilder.Create("zeta.aot", "aot").ToContribution("zeta", "build", "wasm"));

        var descriptor = Assert.Single(catalog.ToDescriptors());
        var wasm = Assert.Single(descriptor.Subcommands);

        Assert.Equal("wasm", wasm.Name);
        Assert.Equal("aot", Assert.Single(wasm.Subcommands).Name);
        Assert.Equal(descriptor, CommandModelJson.Deserialize(CommandModelJson.Serialize(descriptor)));
    }

    [Fact]
    public async Task ProjectionKeepsWhatWasDeclaredSeparateFromWhatWasMounted()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("host.build", "build").ToContribution("host"),
            CommandBuilder.Create("acme.wasm", "wasm").ToContribution("acme", "build"));

        var build = Assert.Single(catalog.Roots);

        // Descriptor stays exactly as its author wrote it — the mounted child is not smuggled
        // into it — while ToDescriptor is the composed view.
        Assert.Empty(build.Descriptor.Subcommands);
        Assert.Single(build.Children);
        Assert.Single(build.ToDescriptor().Subcommands);
    }

    [Fact]
    public async Task ProjectionOmitsShadowedCommands()
    {
        var catalog = await Resolve(
            CommandBuilder.Create("acme.build", "build").ToContribution("acme"),
            CommandBuilder.Create("host.build", "build").ToContribution("host") with
            {
                Priority = CommandContribution.BuiltInPriority,
            });

        // A descriptor cannot express two subcommands with one name, and 'acme:build' is not a
        // legal name — so the shadowed command is reachable but not part of the projection.
        Assert.Equal(new CommandId("host.build"), Assert.Single(catalog.ToDescriptors()).Id);
        Assert.Equal(2, catalog.EnumerateAll().Count());
    }

    [Fact]
    public async Task AnInvalidDescriptorFromAProviderIsDroppedWithADiagnostic()
    {
        // A provider's descriptors cannot be rejected by throwing — there is no caller to throw
        // at — so this is the path where validation turns into a diagnostic instead.
        var provider = new StubProvider(
            "acme",
            new CommandContribution
            {
                SourceId = "acme",
                Descriptor = new CommandDescriptor
                {
                    Id = new CommandId("acme.broken"),
                    Name = "broken",
                    Options = [new OptionDescriptor { Name = "Not A Name" }],
                },
            },
            CommandBuilder.Create("acme.fine", "fine").ToContribution("acme"));

        var registry = new CommandRegistry();
        using var token = registry.RegisterSource(provider);
        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        var diagnostic = Only(catalog, DiagnosticCodes.InvalidDescriptor);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("acme", diagnostic.Message, StringComparison.Ordinal);

        // The plugin's other command is unaffected, which is the whole point.
        Assert.Equal("fine", Assert.Single(catalog.Roots).Name);
    }

    [Fact]
    public async Task ANullDescriptorFromAProviderIsDroppedWithoutCrashingTheCatalog()
    {
        // `required` is a compile-time promise; a provider is untrusted runtime input. A malformed
        // element must cost its own source its commands, not abort the build for every other
        // provider with an ArgumentNullException from the validator.
        var provider = new StubProvider(
            "bad",
            new CommandContribution { SourceId = "bad", Descriptor = null! },
            CommandBuilder.Create("acme.fine", "fine").ToContribution("bad"));

        var registry = new CommandRegistry();
        using var token = registry.RegisterSource(provider);
        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        Assert.Equal("fine", Assert.Single(catalog.Roots).Name);
        Assert.Equal(DiagnosticCodes.InvalidDescriptor, Only(catalog, DiagnosticCodes.InvalidDescriptor).Code);
    }

    [Fact]
    public async Task ValidationWarningsTravelWithTheCatalog()
    {
        // A warning does not stop registration, so if the catalog did not carry it there would be
        // nowhere for a host to read it and no way for a plugin author to be told.
        var catalog = await Resolve(new CommandContribution
        {
            SourceId = "acme",
            Descriptor = new CommandDescriptor
            {
                Id = new CommandId("acme.old"),
                Name = "old",
                Visibility = CommandVisibility.Deprecated,
            },
        });

        Assert.Equal(DiagnosticSeverity.Warning, Only(catalog, DiagnosticCodes.InvalidDescriptor).Severity);
        Assert.False(catalog.HasErrors);
        Assert.Single(catalog.Roots);
    }

    [Fact]
    public async Task ATreeNestedAbsurdlyDeepIsDroppedRatherThanOverflowingTheStack()
    {
        // Descriptors are data and can arrive from a manifest or over a wire, so depth is input
        // to be bounded, not a property of the code that wrote it. The validator refuses the
        // whole descriptor at registration with a message naming the offending path; through a
        // provider — the route a manifest takes — the same tree is dropped from the catalog
        // rather than taking the process down.
        var leaf = new CommandDescriptor { Id = new CommandId("deep.d40"), Name = "d40" };

        for (var level = 39; level >= 0; level--)
        {
            leaf = new CommandDescriptor
            {
                Id = new CommandId($"deep.d{level}"),
                Name = $"d{level}",
                Subcommands = [leaf],
            };
        }

        var validation = DescriptorValidator.Validate(leaf);
        var diagnostic = Assert.Single(validation.Diagnostics);

        Assert.False(validation.IsValid);
        Assert.Equal(DiagnosticCodes.InvalidDescriptor, diagnostic.Code);
        Assert.Contains("more than 32 deep", diagnostic.Message, StringComparison.Ordinal);

        var registry = new CommandRegistry();
        registry.RegisterSource(new StubProvider("deep", new CommandContribution
        {
            Descriptor = leaf,
            SourceId = "deep",
        }));

        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        Assert.True(catalog.HasErrors);
        Assert.Empty(catalog.Roots);
    }

    [Fact]
    public void AnEmptyCatalogIsUsableWithoutBeingBuilt()
    {
        var catalog = CommandCatalog.Empty;

        Assert.Empty(catalog.Roots);
        Assert.Empty(catalog.Diagnostics);
        Assert.Empty(catalog.EnumerateAll());
        Assert.Empty(catalog.ToDescriptors());
        Assert.Equal(0, catalog.Count);
        Assert.False(catalog.HasErrors);
        Assert.False(catalog.TryGetRoot("build", out _));
        Assert.False(catalog.TryGetById(new CommandId("host.build"), out _));
        Assert.False(catalog.TryGetByPath([], out _));
    }

    [Fact]
    public async Task LookupsRefuseNonsenseInsteadOfThrowing()
    {
        var catalog = await Resolve(CommandBuilder.Create("host.build", "build").ToContribution("host"));
        var build = Assert.Single(catalog.Roots);

        Assert.False(catalog.TryGetRoot(null!, out _));
        Assert.False(build.TryGetChild(null!, out _));
        Assert.False(catalog.TryGetByPath(default, out _));
        Assert.False(catalog.TryGetByPath(["build", "absent"], out _));
        Assert.False(build.HasChildren);
    }

    [Fact]
    public async Task ManyLegalContributionsTogetherStopAtTheCatalogsSizeLimit()
    {
        // Each contribution is validated on its own, so the validator's size bound cannot see a
        // total: three trees of four thousand commands are each perfectly legal and together are
        // not. The catalog is what every consumer walks, so the aggregate is bounded here, and the
        // commands that fit are still placed — a host whose fourth plugin is absurd keeps the
        // three that were not.
        var catalog = await Resolve(
            Fanned("one", 4000),
            Fanned("two", 4000),
            Fanned("three", 4000));

        var diagnostic = Only(catalog, DiagnosticCodes.CommandTreeTooLarge);

        Assert.Equal(10_000, catalog.Count);
        Assert.Contains("10000 commands", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);

        // The first two trees are whole, which is what makes the partial catalog usable rather
        // than merely non-empty.
        Assert.True(catalog.TryGetByPath(["one", "c0"], out _));
        Assert.True(catalog.TryGetByPath(["two", "c3999"], out _));
    }

    /// <summary>
    /// A root with <paramref name="children"/> subcommands, every identifier distinct.
    /// </summary>
    private static CommandContribution Fanned(string name, int children)
    {
        var subcommands = new CommandDescriptor[children];

        for (var index = 0; index < children; index++)
        {
            subcommands[index] = new CommandDescriptor
            {
                Id = new CommandId($"host.{name}.c{index}"),
                Name = "c" + index,
            };
        }

        return new CommandContribution
        {
            SourceId = "host",
            Descriptor = new CommandDescriptor
            {
                Id = new CommandId("host." + name),
                Name = name,
                Subcommands = [.. subcommands],
            },
        };
    }

    private static Task<CommandCatalog> Resolve(params CommandContribution[] contributions)
        => Resolve(ConflictPolicy.PriorityThenQualify, contributions);

    private static async Task<CommandCatalog> Resolve(
        ConflictPolicy policy,
        params CommandContribution[] contributions)
    {
        var registry = new CommandRegistry(new CommandRegistryOptions { ConflictPolicy = policy });
        using var token = registry.Register(contributions);

        return await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
    }

    private static Diagnostic Only(CommandCatalog catalog, string code) => CatalogAssert.Only(catalog, code);
}
