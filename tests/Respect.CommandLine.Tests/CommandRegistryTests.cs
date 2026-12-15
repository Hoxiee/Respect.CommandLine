using System.Collections.Concurrent;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers the registry's promises: laziness, snapshot isolation, unregistration, and thread safety.
/// </summary>
/// <remarks>
/// <para>
/// The registry is the only mutable thing in the framework, and it is mutable because a plugin
/// can load at any moment. Every test here is about one of the two consequences: that a change
/// must be visible to whoever asks next, and that it must be invisible to whoever already asked.
/// </para>
/// <para>
/// The tree-shaping rules live in <see cref="CommandCatalogTests"/>; this file is about the
/// registry as a lifetime and concurrency boundary.
/// </para>
/// </remarks>
public sealed class CommandRegistryTests
{
    [Fact]
    public async Task ARegisteredCommandAppearsInTheNextSnapshot()
    {
        var registry = new CommandRegistry();
        using var token = registry.Register(Command("host.build", "build"));

        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        Assert.Equal("build", Assert.Single(catalog.Roots).Name);
        Assert.Equal(registry.Version, catalog.Version);
    }

    [Fact]
    public async Task DisposingTheTokenUnregistersTheCommand()
    {
        // What a plugin host needs in order to unload a plugin: the commands go away without the
        // registry knowing anything about plugins.
        var registry = new CommandRegistry();
        var token = registry.Register(Command("acme.build", "build"));

        Assert.Single((await registry.GetCatalogAsync(TestContext.Current.CancellationToken)).Roots);

        token.Dispose();

        Assert.Empty((await registry.GetCatalogAsync(TestContext.Current.CancellationToken)).Roots);
    }

    [Fact]
    public async Task DisposingATokenTwiceDoesNotRemoveALaterRegistration()
    {
        var registry = new CommandRegistry();
        var first = registry.Register(Command("acme.build", "build"));
        first.Dispose();

        using var second = registry.Register(Command("acme.build", "build"));

        // A host that unloads a plugin twice, or a stray using block, must not take out whatever
        // registered the same command afterwards.
        first.Dispose();

        Assert.Single((await registry.GetCatalogAsync(TestContext.Current.CancellationToken)).Roots);
    }

    [Fact]
    public async Task RegisteringAGroupTakesOneTokenForAllOfIt()
    {
        var registry = new CommandRegistry();
        var token = registry.Register([Command("acme.build", "build"), Command("acme.test", "test")]);

        Assert.Equal(2, (await registry.GetCatalogAsync(TestContext.Current.CancellationToken)).Roots.Length);

        token.Dispose();

        Assert.Empty((await registry.GetCatalogAsync(TestContext.Current.CancellationToken)).Roots);
    }

    [Fact]
    public void RegisteringAGroupIsAllOrNothing()
    {
        var registry = new CommandRegistry();

        Assert.Throws<CommandRegistrationException>(() => registry.Register(
        [
            Command("acme.build", "build"),
            Malformed("acme.broken", "broken"),
        ]));

        // A plugin that got one of its commands wrong should not end up half-installed, with a
        // command set nobody designed.
        Assert.Equal(0, registry.Version);
    }

    [Fact]
    public async Task AThrowingChangeListenerRollsBackTheWholeRegistration()
    {
        var registry = new CommandRegistry();
        EventHandler<CatalogChangedEventArgs> failing = (_, _) => throw new InvalidOperationException("listener failed");
        registry.CatalogChanged += failing;

        try
        {
            Assert.Throws<InvalidOperationException>(() => registry.Register(
            [
                Command("acme.build", "build"),
                Command("acme.test", "test"),
            ]));
        }
        finally
        {
            registry.CatalogChanged -= failing;
        }

        // A caller that never got a token must not leave a contribution behind it cannot withdraw.
        var afterFailure = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
        Assert.Empty(afterFailure.Roots);
        using var token = registry.Register(Command("acme.clean", "clean"));
        var afterRetry = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
        Assert.Equal("clean", Assert.Single(afterRetry.Roots).Name);
    }

    [Fact]
    public void RegisteringNothingChangesNothing()
    {
        var registry = new CommandRegistry();
        using var token = registry.Register([]);

        Assert.Equal(0, registry.Version);
    }

    [Fact]
    public void AnInvalidDescriptorIsRejectedAtTheCallSite()
    {
        var registry = new CommandRegistry();

        // Throwing here is deliberate: the mistake is in the code that wrote the descriptor, and
        // the stack trace points at it. Conflicts between plugins are handled the other way.
        var exception = Assert.Throws<CommandRegistrationException>(
            () => registry.Register(Malformed("acme.broken", "broken")));

        var diagnostic = Assert.Single(exception.Diagnostics);

        Assert.Equal(DiagnosticCodes.InvalidDescriptor, diagnostic.Code);
        Assert.Contains("broken", exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, registry.Version);
    }

    [Fact]
    public void RegisteringNullIsRejected()
    {
        var registry = new CommandRegistry();

        Assert.Throws<ArgumentNullException>(() => registry.Register((CommandContribution)null!));
        Assert.Throws<ArgumentNullException>(() => registry.Register((IEnumerable<CommandContribution>)null!));
        Assert.Throws<ArgumentNullException>(() => registry.Register([null!]));
        Assert.Throws<ArgumentNullException>(() => registry.RegisterSource(null!));
    }

    [Fact]
    public async Task ASnapshotIsUnaffectedByWhatHappensAfterItIsTaken()
    {
        // The invariant the whole mutable/immutable split exists for: a command executing while a
        // plugin finishes loading resolves against the tree it started with.
        var registry = new CommandRegistry();
        using var first = registry.Register(Command("host.build", "build"));

        var before = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        using var second = registry.Register(Command("host.test", "test"));
        var after = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        Assert.Single(before.Roots);
        Assert.Equal(2, after.Roots.Length);
        Assert.NotSame(before, after);
        Assert.True(after.Version > before.Version);
    }

    [Fact]
    public async Task TheSameSnapshotIsHandedOutUntilSomethingChanges()
    {
        var registry = new CommandRegistry();
        using var token = registry.Register(Command("host.build", "build"));

        var first = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
        var pending = registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        // Resolving the tree is not free, and help rendering and routing both want it, so a
        // repeat request must not rebuild — nor allocate a state machine.
        Assert.True(pending.IsCompleted);
        Assert.Same(first, await pending);
    }

    [Fact]
    public async Task VersionAdvancesOnEveryChange()
    {
        var registry = new CommandRegistry();
        Assert.Equal(0, registry.Version);

        var token = registry.Register(Command("acme.build", "build"));
        Assert.Equal(1, registry.Version);

        registry.Invalidate();
        Assert.Equal(2, registry.Version);

        token.Dispose();
        Assert.Equal(3, registry.Version);

        // Stamped onto the snapshot, so a GUI shell holding a rendered palette can tell it is
        // stale by comparing two numbers instead of two trees.
        Assert.Equal(3, (await registry.GetCatalogAsync(TestContext.Current.CancellationToken)).Version);
    }

    [Fact]
    public void ChangesRaiseTheEventWithTheNewVersion()
    {
        var registry = new CommandRegistry();
        var seen = new List<long>();

        registry.CatalogChanged += (_, args) => seen.Add(args.Version);

        var token = registry.Register(Command("acme.build", "build"));
        registry.Invalidate();
        token.Dispose();
        token.Dispose();

        // Four calls, three changes: disposing twice is not a change.
        Assert.Equal([1, 2, 3], seen);
    }

    [Fact]
    public void AHandlerMayRegisterFromInsideTheEvent()
    {
        // The event is raised outside the registry's lock so that a host can react to a plugin's
        // commands by contributing its own — a natural thing to do, and a deadlock if the lock
        // were still held.
        var registry = new CommandRegistry();
        var reentered = false;

        registry.CatalogChanged += (_, _) =>
        {
            if (reentered)
            {
                return;
            }

            reentered = true;
            registry.Register(Command("host.extra", "extra"));
        };

        registry.Register(Command("acme.build", "build"));

        Assert.True(reentered);
        Assert.Equal(2, registry.Version);
    }

    [Fact]
    public async Task AThrowingChangeListenerRollsBackAProviderRegistration()
    {
        var registry = new CommandRegistry();
        var provider = new StubProvider("acme", Command("acme.build", "build"));
        registry.CatalogChanged += (_, _) => throw new InvalidOperationException("listener failed");

        Assert.Throws<InvalidOperationException>(() => registry.RegisterSource(provider));

        Assert.Empty((await registry.GetCatalogAsync(TestContext.Current.CancellationToken)).Roots);
    }

    [Fact]
    public void AProviderIsNotConsultedUntilACatalogIsWanted()
    {
        // Why the contract is asynchronous and pull-based: a CLI that must start in milliseconds
        // registers every plugin it discovered and materializes none of them when the invocation
        // turns out to be --version.
        var registry = new CommandRegistry();
        var provider = new StubProvider("acme", Command("acme.build", "build"));

        using var token = registry.RegisterSource(provider);

        Assert.Equal(0, provider.Calls);
        Assert.Equal(1, registry.Version);
    }

    [Fact]
    public async Task AProviderIsConsultedOnceAndThenReused()
    {
        var registry = new CommandRegistry();
        var provider = new StubProvider("acme", Command("acme.build", "build"));
        using var token = registry.RegisterSource(provider);

        await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
        await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        // Materializing may mean reading a manifest or starting a process, so it must not happen
        // once per snapshot.
        Assert.Equal(1, provider.Calls);

        using var unrelated = registry.Register(Command("host.test", "test"));
        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        // Nor again merely because something else changed.
        Assert.Equal(1, provider.Calls);
        Assert.Equal(2, catalog.Roots.Length);
    }

    [Fact]
    public async Task InvalidateMakesProvidersSpeakAgain()
    {
        var registry = new CommandRegistry();
        var provider = new StubProvider("acme", Command("acme.build", "build"));
        using var token = registry.RegisterSource(provider);

        await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
        registry.Invalidate();
        await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, provider.Calls);
    }

    [Fact]
    public async Task DisposingASourceRemovesItsCommands()
    {
        var registry = new CommandRegistry();
        var provider = new StubProvider("acme", Command("acme.build", "build"));
        var token = registry.RegisterSource(provider);

        Assert.Single((await registry.GetCatalogAsync(TestContext.Current.CancellationToken)).Roots);

        token.Dispose();
        token.Dispose();

        Assert.Empty((await registry.GetCatalogAsync(TestContext.Current.CancellationToken)).Roots);
    }

    [Fact]
    public async Task AProvidersCommandsAreAttributedToItWhateverTheyClaim()
    {
        var registry = new CommandRegistry();
        var provider = new StubProvider("acme", Command("acme.build", "build", source: "host"));
        using var token = registry.RegisterSource(provider);

        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        // Attribution decides qualified names and who is blamed in a conflict, so a plugin must
        // not be able to contribute commands in another plugin's name.
        Assert.Equal("acme", Assert.Single(catalog.Roots).SourceId);
    }

    [Fact]
    public async Task AProviderReturningNothingIsNotAProblem()
    {
        var registry = new CommandRegistry();
        var provider = new StubProvider("acme")
        {
            Behaviour = _ => new ValueTask<IReadOnlyList<CommandContribution>>((IReadOnlyList<CommandContribution>)null!),
        };

        using var token = registry.RegisterSource(provider);
        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        // Contract says "the contributions, or an empty list"; a plugin returning null instead is
        // not worth taking a CLI down for.
        Assert.Empty(catalog.Roots);
        Assert.Empty(catalog.Diagnostics);
    }

    [Fact]
    public async Task AnAbandonedBuildLeavesTheRegistryUsable()
    {
        using var abandoned = new CancellationTokenSource();
        var provider = new StubProvider("acme")
        {
            Behaviour = token =>
            {
                // Cancelled while the provider is being consulted, which is the only shape of
                // cancellation a provider can actually observe.
                abandoned.Cancel();
                token.ThrowIfCancellationRequested();

                return new ValueTask<IReadOnlyList<CommandContribution>>(new[] { Command("acme.build", "build") });
            },
        };

        var registry = new CommandRegistry();
        using var token = registry.RegisterSource(provider);

        // Cancellation is the caller withdrawing the question, not the provider failing to answer
        // it, so it propagates instead of becoming RCL2007.
        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await registry.GetCatalogAsync(abandoned.Token));

        // Nothing was cached from the failed attempt, so the next caller gets a real catalog
        // rather than an empty one remembered from a build that never finished.
        Assert.Single((await registry.GetCatalogAsync(TestContext.Current.CancellationToken)).Roots);
    }

    [Fact]
    public async Task AProviderThatThrowsCostsOnlyItsOwnCommands()
    {
        var registry = new CommandRegistry();
        using var host = registry.Register(Command("acme.build", "build", source: "acme"));
        using var plugin = registry.RegisterSource(new StubProvider("broken-plugin")
        {
            Behaviour = _ => throw new InvalidOperationException("its manifest is unreadable"),
        });

        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        // The whole point: a third-party plugin blew up and the host's own commands are still
        // there to run. Before this, every invocation of the program died with it.
        Assert.Equal("build", Assert.Single(catalog.Roots).Name);
        Assert.True(catalog.HasErrors);

        var diagnostic = CatalogAssert.Only(catalog, DiagnosticCodes.ProviderFailed);

        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("broken-plugin", diagnostic.Target);

        // Naming the source and the exception is what turns this from "something went wrong" into
        // a line whoever ships the plugin can act on.
        Assert.Contains("broken-plugin", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("its manifest is unreadable", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TwoFailingProvidersAreBothReported()
    {
        var registry = new CommandRegistry();
        using var first = registry.RegisterSource(new StubProvider("first")
        {
            Behaviour = _ => throw new InvalidOperationException("no"),
        });
        using var second = registry.RegisterSource(new StubProvider("second")
        {
            Behaviour = _ => throw new IOException("also no"),
        });

        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        // One failure must not stop the rest from being consulted, and each is named separately:
        // "a plugin failed" is not something a user can do anything with.
        Assert.Equal(2, catalog.Diagnostics.Length);
        Assert.Equal("first", catalog.Diagnostics[0].Target);
        Assert.Equal("second", catalog.Diagnostics[1].Target);
        Assert.All(catalog.Diagnostics, diagnostic
            => Assert.Equal(DiagnosticCodes.ProviderFailed, diagnostic.Code));
    }

    [Fact]
    public async Task AProviderThatFailedIsConsultedAgain()
    {
        var attempts = 0;
        var provider = new StubProvider("plugin")
        {
            Behaviour = _ => ++attempts == 1
                ? throw new IOException("the file was still being written")
                : new ValueTask<IReadOnlyList<CommandContribution>>(new[] { Command("plugin.greet", "greet") }),
        };

        var registry = new CommandRegistry();
        using var token = registry.RegisterSource(provider);

        Assert.True((await registry.GetCatalogAsync(TestContext.Current.CancellationToken)).HasErrors);

        // A failed provider is not frozen into the snapshot cache. The registry version has not
        // changed, but the next call must still ask the provider again so a transient failure —
        // a half-written file, an unreachable manifest — does not amputate the plugin for the
        // lifetime of the process. No Invalidate() is needed to make that happen.
        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        Assert.Equal("greet", Assert.Single(catalog.Roots).Name);
        Assert.Empty(catalog.Diagnostics);
    }

    [Fact]
    public async Task InvalidateDuringAProviderCallIsNotOverwrittenByTheLateResult()
    {
        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new StubProvider("slow")
        {
            Behaviour = async _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    started.SetResult();
                    await release.Task;
                    return [Command("slow.old", "old")];
                }

                return [Command("slow.fresh", "fresh")];
            },
        };
        var registry = new CommandRegistry();
        using var token = registry.RegisterSource(provider);

        var first = registry.GetCatalogAsync(TestContext.Current.CancellationToken).AsTask();
        await started.Task;

        // The build that is in flight was started for the old state. Its completion must not
        // repopulate the provider cache after the reset, or the next snapshot would silently keep
        // the old command set and the provider would never be asked again.
        registry.Invalidate();
        release.SetResult();
        await first;

        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, calls);
        Assert.Equal("fresh", Assert.Single(catalog.Roots).Name);
    }

    [Fact]
    public async Task AProviderCancellingOnItsOwnIsAFailureLikeAnyOther()
    {
        var registry = new CommandRegistry();
        using var token = registry.RegisterSource(new StubProvider("plugin")
        {
            Behaviour = _ => throw new OperationCanceledException(),
        });

        // Nobody asked for cancellation, so this is the provider giving up rather than the caller
        // withdrawing the question. Propagating it would abandon a run that was never abandoned.
        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);

        Assert.Equal("plugin", CatalogAssert.Only(catalog, DiagnosticCodes.ProviderFailed).Target);
    }

    [Fact]
    public async Task SnapshotsStayConsistentWhileTheRegistryChangesUnderThem()
    {
        // The scenario the design is for: commands arriving and leaving on background threads
        // while invocations are being resolved. Every snapshot must describe some coherent state
        // — never a half-applied one.
        const int Rounds = 25;

        var registry = new CommandRegistry();
        var kept = new ConcurrentBag<IDisposable>();
        var cancellationToken = TestContext.Current.CancellationToken;

        var writers = Enumerable.Range(0, 4).Select(writer => Task.Run(
            () =>
            {
                for (var round = 0; round < Rounds; round++)
                {
                    var name = $"w{writer}c{round}";
                    var token = registry.Register(Command($"acme.{name}", name, source: $"acme{writer}"));

                    if (round % 2 == 0)
                    {
                        token.Dispose();
                    }
                    else
                    {
                        kept.Add(token);
                    }
                }
            },
            cancellationToken));

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(
            async () =>
            {
                var highest = 0L;

                for (var round = 0; round < Rounds; round++)
                {
                    var catalog = await registry.GetCatalogAsync(cancellationToken);

                    // A snapshot built from a torn view of the registry would show a command
                    // twice, and every name here is unique, so any duplicate becomes a
                    // diagnostic rather than passing unnoticed.
                    Assert.Empty(catalog.Diagnostics);
                    Assert.Equal(catalog.Count, catalog.EnumerateAll().Count());

                    foreach (var command in catalog.EnumerateAll())
                    {
                        Assert.True(catalog.TryGetById(command.Id, out var byId));
                        Assert.Same(command, byId);
                        Assert.True(catalog.TryGetByPath(command.Path, out var byPath));
                        Assert.Same(command, byPath);
                    }

                    highest = Math.Max(highest, catalog.Version);
                }

                return highest;
            },
            cancellationToken));

        var highestSeen = await Task.WhenAll(readers);
        await Task.WhenAll(writers);

        var final = await registry.GetCatalogAsync(cancellationToken);

        Assert.Equal(kept.Count, final.Count);
        Assert.All(highestSeen, version => Assert.True(version <= final.Version));
    }

    [Fact]
    public async Task ConcurrentFirstRequestsAllGetACatalog()
    {
        var registry = new CommandRegistry();
        var provider = new StubProvider("acme", Command("acme.build", "build"));
        using var token = registry.RegisterSource(provider);

        var cancellationToken = TestContext.Current.CancellationToken;
        var requests = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(async () => await registry.GetCatalogAsync(cancellationToken), cancellationToken));

        // A provider may be consulted more than once here — the contract asks implementations to
        // be idempotent for exactly this reason — but every caller must come away with a complete,
        // consistent catalog.
        foreach (var catalog in await Task.WhenAll(requests))
        {
            Assert.Equal("build", Assert.Single(catalog.Roots).Name);
        }
    }

    private static CommandContribution Command(string id, string name, string source = "test")
        => CommandBuilder.Create(id, name).ToContribution(source);

    /// <summary>
    /// A contribution whose descriptor cannot be parsed against, whatever the arguments.
    /// </summary>
    private static CommandContribution Malformed(string id, string name)
        => new()
        {
            SourceId = "acme",
            Descriptor = new CommandDescriptor
            {
                Id = new CommandId(id),
                Name = name,
                Options = [new OptionDescriptor { Name = "Not A Name" }],
            },
        };
}
