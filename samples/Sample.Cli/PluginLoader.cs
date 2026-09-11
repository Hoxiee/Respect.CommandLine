using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using Respect.CommandLine;

namespace Sample.Cli;

/// <summary>
/// Loads plugin assemblies at run time and registers what they contribute.
/// </summary>
/// <remarks>
/// <para>
/// This class is host code, not framework code, and that is the point: the framework has no
/// opinion about where plugins live or how they are found. It offers a registry that accepts
/// contributions whenever they arrive, and a handler registry keyed by identifier. Discovery is
/// forty lines of <see cref="AssemblyLoadContext"/> that any host can write differently.
/// </para>
/// <para>
/// The context is collectible and each plugin gets its own, so <see cref="Dispose"/> both
/// unregisters the commands and unloads the code — which is what makes a plugin replaceable
/// without restarting the process.
/// </para>
/// </remarks>
public sealed class PluginLoader : IDisposable
{
    private readonly object _gate = new();
    private readonly List<Loaded> _loaded = [];
    private readonly List<Diagnostic> _diagnostics = [];
    private readonly HashSet<int> _loadingThreads = [];
    private bool _disposed;
    private int _loading;

    /// <summary>Gets what went wrong, for a host that wants to report it.</summary>
    public IReadOnlyList<Diagnostic> Diagnostics
    {
        get
        {
            lock (_gate)
            {
                return _diagnostics.ToArray();
            }
        }
    }

    /// <summary>
    /// Loads every assembly in a directory, ignoring one that turns out not to be a plugin.
    /// </summary>
    /// <param name="directory">The directory to scan; a missing one is not an error.</param>
    /// <param name="registry">The registry to contribute to.</param>
    /// <param name="handlers">The handler registry to add handlers to.</param>
    /// <returns>How many plugins were loaded.</returns>
    public int LoadDirectory(string directory, CommandRegistry registry, CommandHandlerRegistry handlers)
    {
        ArgumentNullException.ThrowIfNull(directory);

        if (!Directory.Exists(directory))
        {
            return 0;
        }

        var count = 0;

        foreach (var path in Directory.EnumerateFiles(directory, "*.dll").Order(StringComparer.Ordinal))
        {
            count += Load(path, registry, handlers) ? 1 : 0;
        }

        return count;
    }

    /// <summary>
    /// Loads one plugin assembly.
    /// </summary>
    /// <param name="assemblyPath">The assembly to load.</param>
    /// <param name="registry">The registry to contribute to.</param>
    /// <param name="handlers">The handler registry to add handlers to.</param>
    /// <returns><see langword="true"/> if the assembly contributed at least one provider.</returns>
    /// <remarks>
    /// Failure is reported as a diagnostic and never thrown. A plugin that will not load is a
    /// plugin the user is told about; it is not a reason for the program to refuse to run, which
    /// is the same rule the registry follows for conflicting registrations.
    /// </remarks>
    public bool Load(string assemblyPath, CommandRegistry registry, CommandHandlerRegistry handlers)
    {
        ArgumentNullException.ThrowIfNull(assemblyPath);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(handlers);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _loading++;
            _loadingThreads.Add(Environment.CurrentManagedThreadId);
        }

        string name;
        Loaded? loaded = null;

        try
        {
            name = Path.GetFileNameWithoutExtension(assemblyPath);
            var fullPath = Path.GetFullPath(assemblyPath);
            loaded = new Loaded(new PluginContext(fullPath));
            var assembly = loaded.Context.LoadFromAssemblyPath(fullPath);

            // Both checks read metadata, so both happen before a single one of the plugin's types
            // is touched. That ordering is the difference between a sentence the user can act on
            // and a TypeLoadException from the middle of GetExportedTypes.
            if (assembly.GetCustomAttribute<PluginContractAttribute>() is not { } contract)
            {
                Report(name, "it declares no plugin contract version, so what its types mean is " +
                    "unknown. A plugin adds [assembly: PluginContract(ContractVersion.Current)].");
                loaded.Dispose();

                return false;
            }

            if (!ContractVersion.IsSupported(contract.Version))
            {
                Report(name, $"contract version {contract.Version} is not supported (this host " +
                    $"speaks {ContractVersion.MinimumSupported}-{ContractVersion.Current}).");
                loaded.Dispose();

                return false;
            }

            var providers = 0;

            foreach (var type in assembly.GetExportedTypes())
            {
                if (type.IsAbstract || !typeof(ICommandProvider).IsAssignableFrom(type))
                {
                    continue;
                }

                if (Activator.CreateInstance(type) is not ICommandProvider provider)
                {
                    continue;
                }

                loaded.Providers.Add(provider);
                loaded.Registrations.Add(registry.RegisterSource(provider));
                providers++;

                if (provider is ICommandHandlerResolver resolver)
                {
                    loaded.ResolverBuilder.Add(resolver);
                }
            }

            if (providers == 0)
            {
                Report(name, "no command providers found.");
                loaded.Dispose();

                return false;
            }

            // Handlers are resolved through the plugin's own resolver rather than copied out of
            // it: the plugin stays the authority on what runs its commands, and unloading is a
            // matter of forgetting one object. Keep the removal token in that object as well;
            // otherwise the registry itself keeps the collectible context alive.
            loaded.SetResolvers();
            loaded.HandlerRegistration = handlers.AddResolver(loaded);

            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _loaded.Add(loaded);
            }

            return true;
        }
        catch (Exception exception) when (IsPluginLoadFailure(exception))
        {
            return RollBack(assemblyPath, loaded, exception);
        }
        catch (Exception exception)
        {
            _ = RollBack(assemblyPath, loaded, exception);
            ExceptionDispatchInfo.Capture(PluginException(exception)).Throw();
            throw;
        }
        finally
        {
            lock (_gate)
            {
                _loading--;
                _loadingThreads.Remove(Environment.CurrentManagedThreadId);
                Monitor.PulseAll(_gate);
            }
        }
    }

    private bool RollBack(string assemblyPath, Loaded? loaded, Exception exception)
    {
        var name = SafePluginName(assemblyPath);
        var message = PluginLoadFailureMessage(exception);

        try
        {
            loaded?.Dispose();
        }
        catch (Exception rollbackFailure)
        {
            message += $" Rollback also failed: {PluginLoadFailureMessage(rollbackFailure)}";
        }

        Report(name, message);
        return false;
    }

    private static string SafePluginName(string path)
    {
        try
        {
            return Path.GetFileNameWithoutExtension(path);
        }
        catch (Exception exception) when (IsPluginLoadFailure(exception))
        {
            return "<unknown>";
        }
    }

    private static Exception PluginException(Exception exception)
    {
        while (exception is TargetInvocationException { InnerException: { } inner })
        {
            exception = inner;
        }

        return exception;
    }

    private static bool IsPluginLoadFailure(Exception exception)
        => PluginException(exception) is not (OperationCanceledException or OutOfMemoryException);

    private static string PluginLoadFailureMessage(Exception exception)
    {
        exception = PluginException(exception);

        return $"{exception.GetType().Name}: {exception.Message}";
    }

    /// <summary>The code this host stamps on a plugin that would not load.</summary>
    /// <remarks>
    /// A code of the host's own, not one of the framework's <c>RCL</c> codes: loading plugins is
    /// something this host does, so naming the failure is its job too. Codes are plain strings
    /// for exactly this reason.
    /// </remarks>
    public const string PluginLoadFailed = "ACME1001";

    private void Report(string plugin, string message)
    {
        lock (_gate)
        {
            _diagnostics.Add(
                Diagnostic.Warning(PluginLoadFailed, $"Plugin '{plugin}': {message}", plugin));
        }
    }

    /// <summary>Unregisters every loaded plugin and unloads its code.</summary>
    public void Dispose()
    {
        Loaded[] loaded;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (_loadingThreads.Contains(Environment.CurrentManagedThreadId))
            {
                throw new InvalidOperationException(
                    "A plugin load callback cannot dispose its own loader before Load returns.");
            }

            _disposed = true;

            while (_loading != 0)
            {
                Monitor.Wait(_gate);
            }

            loaded = _loaded.ToArray();
            _loaded.Clear();
        }

        List<Exception>? failures = null;

        foreach (var plugin in loaded)
        {
            try
            {
                plugin.Dispose();
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (failures is not null)
        {
            throw new AggregateException("One or more plugins could not be unloaded cleanly.", failures);
        }
    }

    /// <summary>One plugin: its registrations, its resolvers, and its load context.</summary>
    private sealed class Loaded(PluginContext context) : ICommandHandlerResolver, IDisposable
    {
        private ImmutableArray<ICommandHandlerResolver> _resolvers = [];
        private int _disposed;

        public PluginContext Context => context;

        public List<IDisposable> Registrations { get; } = [];

        public List<ICommandHandlerResolver> ResolverBuilder { get; } = [];

        public List<object> Providers { get; } = [];

        public IDisposable? HandlerRegistration { get; set; }

        public void SetResolvers()
        {
            _resolvers = [.. ResolverBuilder];
            ResolverBuilder.Clear();
        }

        public bool TryResolve(CommandId commandId, out ICommandHandler? handler)
        {
            foreach (var resolver in _resolvers)
            {
                if (resolver.TryResolve(commandId, out handler))
                {
                    return true;
                }
            }

            handler = null;

            return false;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            List<Exception>? failures = null;

            Release(HandlerRegistration);
            HandlerRegistration = null;

            foreach (var registration in Registrations)
            {
                Release(registration);
            }

            Registrations.Clear();
            _resolvers = [];
            ResolverBuilder.Clear();

            foreach (var provider in Providers)
            {
                if (provider is IDisposable disposable)
                {
                    Release(disposable);
                }
            }

            Providers.Clear();
            context.Unload();

            if (failures is not null)
            {
                throw new AggregateException("The plugin did not release all of its resources.", failures);
            }

            void Release(IDisposable? disposable)
            {
                try
                {
                    disposable?.Dispose();
                }
                catch (Exception exception)
                {
                    (failures ??= []).Add(exception);
                }
            }
        }
    }

    /// <summary>
    /// A collectible context that resolves the plugin's own dependencies but shares the
    /// contract assembly with the host.
    /// </summary>
    /// <remarks>
    /// Sharing is not an optimization: if the plugin loaded its own copy of
    /// <c>Respect.CommandLine.Abstractions</c>, the <see cref="ICommandProvider"/> it implements
    /// would be a different type from the one the host tests for, and the plugin would load
    /// successfully and contribute nothing. Returning <see langword="null"/> from
    /// <see cref="Load"/> defers to the default context, which is what shares it.
    /// </remarks>
    private sealed class PluginContext(string assemblyPath) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver _resolver = new(assemblyPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name is "Respect.CommandLine.Abstractions")
            {
                return null;
            }

            var path = _resolver.ResolveAssemblyToPath(assemblyName);

            return path is null ? null : LoadFromAssemblyPath(path);
        }
    }
}
