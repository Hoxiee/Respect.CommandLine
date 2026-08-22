using System.Reflection;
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
    private readonly List<Loaded> _loaded = [];

    /// <summary>Gets what went wrong, for a host that wants to report it.</summary>
    public IReadOnlyList<Diagnostic> Diagnostics => _diagnostics;

    private readonly List<Diagnostic> _diagnostics = [];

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

        var name = Path.GetFileNameWithoutExtension(assemblyPath);
        var context = new PluginContext(assemblyPath);
        var loaded = new Loaded(context);

        try
        {
            var assembly = context.LoadFromAssemblyName(new AssemblyName(name));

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

                loaded.Registrations.Add(registry.RegisterSource(provider));
                providers++;

                if (provider is ICommandHandlerResolver resolver)
                {
                    loaded.Resolvers.Add(resolver);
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
            // matter of forgetting one object.
            _loaded.Add(loaded);
            handlers.AddResolver(loaded);

            return true;
        }
        catch (Exception exception) when (exception is BadImageFormatException or FileLoadException
            or FileNotFoundException or ReflectionTypeLoadException or MissingMethodException
            or TypeLoadException)
        {
            Report(name, exception.Message);
            loaded.Dispose();

            return false;
        }
    }

    /// <summary>The code this host stamps on a plugin that would not load.</summary>
    /// <remarks>
    /// A code of the host's own, not one of the framework's <c>RCL</c> codes: loading plugins is
    /// something this host does, so naming the failure is its job too. Codes are plain strings
    /// for exactly this reason.
    /// </remarks>
    public const string PluginLoadFailed = "ACME1001";

    private void Report(string plugin, string message)
        => _diagnostics.Add(Diagnostic.Warning(PluginLoadFailed, $"Plugin '{plugin}': {message}", plugin));

    /// <summary>Unregisters every loaded plugin and unloads its code.</summary>
    public void Dispose()
    {
        foreach (var loaded in _loaded)
        {
            loaded.Dispose();
        }

        _loaded.Clear();
    }

    /// <summary>One plugin: its registrations, its resolvers, and its load context.</summary>
    private sealed class Loaded(PluginContext context) : ICommandHandlerResolver, IDisposable
    {
        public List<IDisposable> Registrations { get; } = [];

        public List<ICommandHandlerResolver> Resolvers { get; } = [];

        public bool TryResolve(CommandId commandId, out ICommandHandler? handler)
        {
            foreach (var resolver in Resolvers)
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
            foreach (var registration in Registrations)
            {
                registration.Dispose();
            }

            Registrations.Clear();
            Resolvers.Clear();
            context.Unload();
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
