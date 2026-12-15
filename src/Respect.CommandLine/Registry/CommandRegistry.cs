using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Notifies that the set of registered commands changed.
/// </summary>
/// <remarks>
/// Carries the new version rather than the catalog, because raising the event must not force a
/// tree to be built — and building one may need to consult providers, which is asynchronous.
/// A subscriber that wants the tree calls
/// <see cref="CommandRegistry.GetCatalogAsync(CancellationToken)"/>.
/// </remarks>
public sealed class CatalogChangedEventArgs : EventArgs
{
    internal CatalogChangedEventArgs(long version) => Version = version;

    /// <summary>Gets the registry version after the change.</summary>
    public long Version { get; }
}

/// <summary>
/// The mutable, thread-safe set of commands an application knows about.
/// </summary>
/// <remarks>
/// <para>
/// This is where the compile-time binding is broken. Commands arrive as
/// <see cref="CommandContribution"/> values — data — so the host never needs to know a command
/// type, and a plugin loaded minutes into a session can add commands, mount subcommands inside
/// commands it did not write, and withdraw them again when it unloads.
/// </para>
/// <para>
/// The registry itself is never read during an invocation. Everything downstream — routing,
/// parsing, help, execution — works from an immutable <see cref="CommandCatalog"/> taken once,
/// so a plugin finishing its load mid-invocation cannot change the tree that invocation is being
/// resolved against. This split is the whole reason dynamic registration is safe rather than
/// merely possible.
/// </para>
/// <para>
/// All members are safe to call from any thread.
/// </para>
/// </remarks>
public sealed class CommandRegistry
{
    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];
    private readonly List<ProviderEntry> _providers = [];
    private readonly ConflictPolicy _policy;

    private long _version;
    private CommandCatalog? _catalog;
    private CommandCatalog? _lastCatalog;

    /// <summary>
    /// Initializes a new instance of the <see cref="CommandRegistry"/> class with default options.
    /// </summary>
    public CommandRegistry()
        : this(options: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CommandRegistry"/> class.
    /// </summary>
    /// <param name="options">How to resolve the tree, or <see langword="null"/> for the defaults.</param>
    public CommandRegistry(CommandRegistryOptions? options)
        => _policy = (options ?? new CommandRegistryOptions()).ConflictPolicy;

    /// <summary>
    /// Occurs after commands are registered, unregistered, or invalidated.
    /// </summary>
    /// <remarks>
    /// Raised outside the registry's lock, so a handler may call back into the registry. It is
    /// raised on whichever thread made the change; a GUI shell rebuilding a command palette is
    /// responsible for its own marshalling.
    /// </remarks>
    public event EventHandler<CatalogChangedEventArgs>? CatalogChanged;

    /// <summary>
    /// Gets the current version, incremented by every change.
    /// </summary>
    /// <remarks>
    /// Comparing this against <see cref="CommandCatalog.Version"/> is how a holder of a snapshot
    /// tells whether it is stale, without walking either tree.
    /// </remarks>
    public long Version
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    /// <summary>
    /// Registers one command.
    /// </summary>
    /// <param name="contribution">The command and where it mounts.</param>
    /// <returns>
    /// A token that unregisters the command when disposed. Disposing more than once is harmless.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="contribution"/> is <see langword="null"/>.</exception>
    /// <exception cref="CommandRegistrationException">
    /// The descriptor is invalid in itself. Conflicts with commands already registered are not
    /// reported here; see <see cref="CommandRegistrationException"/>.
    /// </exception>
    public IDisposable Register(CommandContribution contribution)
    {
        ArgumentNullException.ThrowIfNull(contribution);
        var validation = Validate(contribution);

        var entry = new Entry(contribution, validation);
        CommitEntries([entry]);

        return new RegistrationToken(this, entry);
    }

    /// <summary>
    /// Registers several commands as a unit.
    /// </summary>
    /// <param name="contributions">The commands, in the order they should appear.</param>
    /// <returns>A token that unregisters all of them when disposed.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="contributions"/>, or an element of it, is <see langword="null"/>.
    /// </exception>
    /// <exception cref="CommandRegistrationException">
    /// Any descriptor is invalid. Nothing is registered in that case: a plugin that got one of its
    /// commands wrong should not end up half-installed.
    /// </exception>
    /// <remarks>
    /// This is what a plugin host uses per plugin, so that unloading it is one dispose rather than
    /// a collection of tokens to keep track of.
    /// </remarks>
    public IDisposable Register(IEnumerable<CommandContribution> contributions)
    {
        ArgumentNullException.ThrowIfNull(contributions);

        var entries = new List<Entry>();

        foreach (var contribution in contributions)
        {
            ArgumentNullException.ThrowIfNull(contribution, nameof(contributions));
            entries.Add(new Entry(contribution, Validate(contribution)));
        }

        if (entries.Count == 0)
        {
            return NoOpRegistration.Instance;
        }

        CommitEntries(entries);

        return new RegistrationToken(this, entries);
    }

    /// <summary>
    /// Registers a source that will be asked for its commands when a catalog is next built.
    /// </summary>
    /// <param name="provider">The source.</param>
    /// <returns>A token that unregisters the source and its commands when disposed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="provider"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// <para>
    /// Nothing is asked of the provider here — registering it is cheap, so a CLI that must start
    /// in milliseconds can register every plugin it discovered without paying for any of them.
    /// The provider is consulted on the first <see cref="GetCatalogAsync(CancellationToken)"/>
    /// and its result is then reused until <see cref="Invalidate"/> is called or the token is
    /// disposed.
    /// </para>
    /// <para>
    /// A descriptor a provider returns is not validated by throwing — there is no caller to throw
    /// at — so an invalid one is dropped with an error in
    /// <see cref="CommandCatalog.Diagnostics"/>. A provider that throws rather than returning is
    /// treated the same way: it contributes nothing,
    /// <see cref="DiagnosticCodes.ProviderFailed"/> reports it, and the catalog is built out of
    /// everything else — one broken plugin does not cost the host its own commands. The failure
    /// is not remembered, so the next build asks the provider again. Every contribution is
    /// attributed to
    /// <see cref="ICommandProvider.SourceId"/> whatever it claims for itself, so a plugin cannot
    /// contribute commands in another plugin's name.
    /// </para>
    /// </remarks>
    public IDisposable RegisterSource(ICommandProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        var entry = new ProviderEntry(provider);
        long version;

        lock (_gate)
        {
            _providers.Add(entry);
            version = Invalidated();
        }

        try
        {
            RaiseChanged(version);
        }
        catch
        {
            long rolledBack;

            lock (_gate)
            {
                _providers.Remove(entry);
                rolledBack = Invalidated();
            }

            // A listener earlier in the invocation list already saw the add. The rollback is a
            // change too, so tell the listeners that remain; the original exception is the one
            // the caller needs, and a listener that throws on the rollback must not replace it.
            try
            {
                RaiseChanged(rolledBack);
            }
            catch
            {
                // Preserve the registration failure below.
            }

            throw;
        }

        return new Token(() =>
        {
            long removedAt;

            lock (_gate)
            {
                if (!_providers.Remove(entry))
                {
                    return;
                }

                removedAt = Invalidated();
            }

            try
            {
                RaiseChanged(removedAt);
            }
            catch (Exception)
            {
                // Dispose must not throw: the provider is already removed, and a failing listener
                // cannot undo that or be allowed to mask the caller's unload path.
            }
        });
    }

    /// <summary>
    /// Discards the cached catalog and everything providers have already produced.
    /// </summary>
    /// <remarks>
    /// For when a source's answer has changed without the registry being told: a plugin that
    /// generates commands from a config file that was just edited, for instance. Providers are
    /// consulted again on the next <see cref="GetCatalogAsync(CancellationToken)"/>.
    /// </remarks>
    public void Invalidate()
    {
        long version;

        lock (_gate)
        {
            foreach (var provider in _providers)
            {
                provider.Reset();
            }

            version = Invalidated();
        }

        RaiseChanged(version);
    }

    /// <summary>
    /// Takes an immutable snapshot of the command tree.
    /// </summary>
    /// <param name="cancellationToken">Abandons the build.</param>
    /// <returns>The catalog.</returns>
    /// <remarks>
    /// <para>
    /// Completes synchronously when the snapshot is already cached, which is every call after the
    /// first until something changes — so a hot path may await this without allocating.
    /// </para>
    /// <para>
    /// Asynchronous because <see cref="ICommandProvider"/> is: materializing a plugin's commands
    /// may mean reading a manifest or starting a process. With no providers registered, no
    /// asynchronous work is ever performed.
    /// </para>
    /// <para>
    /// Two threads asking at once, with an unmaterialized provider, may both cause it to be
    /// consulted; <see cref="ICommandProvider"/> requires idempotence for exactly this reason.
    /// Both receive a valid, consistent catalog.
    /// </para>
    /// </remarks>
    public ValueTask<CommandCatalog> GetCatalogAsync(CancellationToken cancellationToken = default)
    {
        long version = 0;
        CommandCatalog? previous = null;
        List<CommandContribution>? contributions = null;
        List<DescriptorValidationResult>? validations = null;

        lock (_gate)
        {
            if (_catalog is { } cached && cached.Version == _version)
            {
                return new ValueTask<CommandCatalog>(cached);
            }

            if (_providers.Count == 0)
            {
                version = _version;
                previous = _lastCatalog;
                contributions = new List<CommandContribution>(_entries.Count + 8);
                validations = new List<DescriptorValidationResult>(_entries.Count);

                foreach (var entry in _entries)
                {
                    contributions.Add(entry.Contribution);
                    validations.Add(entry.Validation);
                }
            }
        }

        if (contributions is not null)
        {
            var catalog = CatalogBuilder.Build(
                contributions,
                _policy,
                version,
                Array.Empty<Diagnostic>(),
                previous,
                validations);

            lock (_gate)
            {
                if (_version == version)
                {
                    _catalog = catalog;
                    _lastCatalog = catalog;
                }
            }

            return new ValueTask<CommandCatalog>(catalog);
        }

        return new ValueTask<CommandCatalog>(BuildAsync(cancellationToken));
    }

    private async Task<CommandCatalog> BuildAsync(CancellationToken cancellationToken)
    {
        long version;
        List<CommandContribution> contributions;
        List<DescriptorValidationResult> validations;
        ProviderEntry[] providers;
        CommandCatalog? previous;

        lock (_gate)
        {
            version = _version;
            previous = _lastCatalog;
            contributions = new List<CommandContribution>(_entries.Count + 8);
            validations = new List<DescriptorValidationResult>(_entries.Count);

            foreach (var entry in _entries)
            {
                contributions.Add(entry.Contribution);
                validations.Add(entry.Validation);
            }

            providers = [.. _providers];
        }

        var failures = new List<Diagnostic>();

        foreach (var provider in providers)
        {
            contributions.AddRange(await provider.GetAsync(failures, cancellationToken).ConfigureAwait(false));
        }

        var catalog = CatalogBuilder.Build(contributions, _policy, version, failures, previous, validations);

        lock (_gate)
        {
            // Discarded rather than cached if the registry moved on while providers were being
            // consulted. The caller still gets this catalog: it is internally consistent, which
            // is what it asked for, and it says which version it describes.
            // A provider failure is deliberately not frozen into the snapshot cache: the provider
            // promised the next catalog build would ask it again, and a cache hit would mean
            // there is no next build until somebody calls Invalidate(). Successful providers in
            // the same catalog are still cached by their own ProviderEntry.
            if (_version == version && failures.Count == 0)
            {
                _catalog = catalog;
                _lastCatalog = catalog;
            }
        }

        return catalog;
    }

    /// <summary>
    /// Adds entries and raises the change event as an all-or-nothing operation.
    /// </summary>
    /// <remarks>
    /// A listener that throws must not leave a contribution registered without the caller
    /// receiving its token, because nobody could then withdraw it. The rollback is itself a
    /// change, so the listeners that remain are told; a listener failing on the rollback must not
    /// replace the original exception.
    /// </remarks>
    private void CommitEntries(IReadOnlyList<Entry> entries)
    {
        long version;

        lock (_gate)
        {
            foreach (var entry in entries)
            {
                _entries.Add(entry);
            }

            version = Invalidated();
        }

        try
        {
            RaiseChanged(version);
        }
        catch
        {
            long rolledBack = version;
            var removed = false;

            lock (_gate)
            {
                foreach (var entry in entries)
                {
                    removed |= _entries.Remove(entry);
                }

                if (removed)
                {
                    rolledBack = Invalidated();
                }
            }

            if (removed)
            {
                try
                {
                    RaiseChanged(rolledBack);
                }
                catch
                {
                    // Preserve the registration failure below.
                }
            }

            throw;
        }
    }

    private static DescriptorValidationResult Validate(CommandContribution contribution)
    {
        if (contribution.Descriptor is null)
        {
            var diagnostic = Diagnostic.Error(
                DiagnosticCodes.InvalidDescriptor,
                $"A contribution from '{contribution.SourceId ?? "<unknown>"}' has no descriptor and was dropped.",
                contribution.SourceId);

            throw new CommandRegistrationException(
                $"A contribution from '{contribution.SourceId ?? "<unknown>"}' is not a valid command." +
                Environment.NewLine + "  RCL2001: " + diagnostic.Message,
                [diagnostic]);
        }

        var validation = DescriptorValidator.ValidateUncached(contribution.Descriptor);

        if (!validation.IsValid)
        {
            throw new CommandRegistrationException(
                $"'{contribution.Descriptor.Name}' from '{contribution.SourceId}' is not a valid command." +
                Environment.NewLine + validation.ToMessage(),
                validation.Diagnostics);
        }

        if (string.IsNullOrWhiteSpace(contribution.SourceId))
        {
            var diagnostic = Diagnostic.Error(
                DiagnosticCodes.InvalidDescriptor,
                $"Command '{contribution.Descriptor.Name}' has no source identifier and was dropped.",
                contribution.Descriptor.Name);

            throw new CommandRegistrationException(
                $"'{contribution.Descriptor.Name}' is not a valid contribution." +
                Environment.NewLine + "  RCL2001: " + diagnostic.Message,
                [diagnostic]);
        }

        return validation;
    }

    private void Remove(Entry entry)
    {
        long version;

        lock (_gate)
        {
            if (!_entries.Remove(entry))
            {
                return;
            }

            version = Invalidated();
        }

        try
        {
            RaiseChanged(version);
        }
        catch (Exception)
        {
            // The entry is already gone; a listener failure must not escape a Dispose call.
        }
    }

    private void Remove(List<Entry> entries)
    {
        long version;

        lock (_gate)
        {
            var removed = false;

            foreach (var entry in entries)
            {
                removed |= _entries.Remove(entry);
            }

            if (!removed)
            {
                return;
            }

            version = Invalidated();
        }

        try
        {
            RaiseChanged(version);
        }
        catch (Exception)
        {
            // The entries are already gone; a listener failure must not escape a Dispose call.
        }
    }

    /// <summary>
    /// Records a change. Must be called while holding the lock.
    /// </summary>
    /// <returns>The new version.</returns>
    private long Invalidated()
    {
        if (_catalog is not null)
        {
            _lastCatalog = _catalog;
        }

        _catalog = null;
        return ++_version;
    }

    private void RaiseChanged(long version)
        => CatalogChanged?.Invoke(this, new CatalogChangedEventArgs(version));

    /// <summary>
    /// One registered contribution, held by reference so that disposing a token removes the
    /// entry it was handed out for rather than an equal one registered elsewhere.
    /// </summary>
    private sealed class Entry(CommandContribution contribution, DescriptorValidationResult validation)
    {
        public CommandContribution Contribution { get; } = contribution;

        public DescriptorValidationResult Validation { get; } = validation;
    }

    private sealed class RegistrationToken : IDisposable
    {
        private CommandRegistry? _registry;
        private readonly Entry? _entry;
        private readonly List<Entry>? _entries;

        public RegistrationToken(CommandRegistry registry, Entry entry)
        {
            _registry = registry;
            _entry = entry;
        }

        public RegistrationToken(CommandRegistry registry, List<Entry> entries)
        {
            _registry = registry;
            _entries = entries;
        }

        public void Dispose()
        {
            var registry = Interlocked.Exchange(ref _registry, null);

            if (registry is null)
            {
                return;
            }

            if (_entries is not null)
            {
                registry.Remove(_entries);
            }
            else
            {
                registry.Remove(_entry!);
            }
        }
    }

    private sealed class NoOpRegistration : IDisposable
    {
        public static NoOpRegistration Instance { get; } = new();

        public void Dispose()
        {
        }
    }

    private sealed class Token(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }

    /// <summary>
    /// One registered provider, together with whatever it has already produced.
    /// </summary>
    private sealed class ProviderEntry(ICommandProvider provider)
    {
        private readonly object _gate = new();
        private ImmutableArray<CommandContribution> _materialized;
        private long _generation;

        /// <summary>
        /// Materializes this provider's commands, or explains why there are none.
        /// </summary>
        /// <param name="failures">Collects a diagnostic if the provider threw.</param>
        /// <param name="cancellationToken">Abandons the build.</param>
        /// <returns>The attributed contributions, empty if the provider failed.</returns>
        public async ValueTask<ImmutableArray<CommandContribution>> GetAsync(
            List<Diagnostic> failures,
            CancellationToken cancellationToken)
        {
            ImmutableArray<CommandContribution> cached;
            long generation;

            lock (_gate)
            {
                cached = _materialized;
                generation = _generation;
            }

            if (!cached.IsDefault)
            {
                return cached;
            }

            // Everything that touches the provider is inside: reading SourceId, awaiting the call,
            // and walking what came back. The walk matters as much as the call — a provider may
            // hand back a lazily-materialized list whose enumerator is what actually goes looking
            // for a manifest, and a throw from there is the same failure arriving later.
            try
            {
                var sourceId = provider.SourceId;

                if (string.IsNullOrWhiteSpace(sourceId))
                {
                    throw new InvalidOperationException(
                        "The command provider did not report a source identifier.");
                }

                var produced = await provider.GetCommandsAsync(cancellationToken).ConfigureAwait(false);
                var result = ImmutableArray<CommandContribution>.Empty;

                if (produced is { Count: > 0 })
                {
                    var attributed = ImmutableArray.CreateBuilder<CommandContribution>(produced.Count);

                    foreach (var contribution in produced)
                    {
                        if (contribution is null)
                        {
                            continue;
                        }

                        // Attribution is a security boundary, not a rewrite: a contribution that
                        // already names this provider is its own immutable record and can be
                        // reused as-is instead of copied.
                        attributed.Add(string.Equals(contribution.SourceId, sourceId, StringComparison.Ordinal)
                            ? contribution
                            : contribution with { SourceId = sourceId });
                    }

                    result = attributed.ToImmutable();
                }

                // Invalidate() may have run while the provider was being awaited. Its generation
                // is the promise that this result describes the state the next build wants; a
                // result produced for the old state must not repopulate the cache after a reset.
                lock (_gate)
                {
                    if (_generation == generation)
                    {
                        _materialized = result;
                    }
                }

                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The caller abandoned the build. That is not a plugin failure, and reporting it
                // as one would blame a plugin for doing exactly what it was asked.
                throw;
            }
            catch (Exception exception)
            {
                // Nothing is written to _materialized, so the next build asks again: a provider
                // that failed on a transient condition — an unreachable manifest, a file being
                // written — is not amputated for the lifetime of the process. The registry's
                // version check is what keeps this from meaning a rebuild per invocation.
                var sourceId = Name();

                failures.Add(Diagnostic.Error(
                    DiagnosticCodes.ProviderFailed,
                    $"'{sourceId}' failed when it was asked for its commands, so none of them are " +
                    $"available: {exception.GetType().Name}: {exception.Message}",
                    sourceId));

                return [];
            }
        }

        /// <summary>
        /// Names the provider for a diagnostic, without trusting it to answer.
        /// </summary>
        /// <remarks>
        /// Only ever reached from a catch, where the provider has already misbehaved once. A
        /// <see cref="ICommandProvider.SourceId"/> that throws as well must not replace the
        /// diagnostic explaining the first failure with an exception from the reporting path.
        /// </remarks>
        private string Name()
        {
            try
            {
                var sourceId = provider.SourceId;
                return string.IsNullOrWhiteSpace(sourceId) ? provider.GetType().Name : sourceId;
            }
            catch (Exception)
            {
                return provider.GetType().Name;
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _generation++;
                _materialized = default;
            }
        }
    }
}
