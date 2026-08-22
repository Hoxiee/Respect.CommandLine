# Plugins

This is what the framework exists for: a command that arrives after the process has started, from
an assembly nobody referenced, and then behaves exactly like a built-in one — in routing, in help,
in `--json`, and in shell completion.

A plugin references `Respect.CommandLine.Abstractions` and nothing else.

## Writing one

One attribute, two interfaces, and one class may implement both:

```csharp
[assembly: PluginContract(ContractVersion.Current)]

public sealed class SamplePlugin : ICommandProvider, ICommandHandlerResolver
{
    public string SourceId => "sample-plugin";

    public ValueTask<IReadOnlyList<CommandContribution>> GetCommandsAsync(CancellationToken ct)
        => ValueTask.FromResult<IReadOnlyList<CommandContribution>>(
        [
            new CommandContribution
            {
                SourceId = SourceId,
                Descriptor = CommandBuilder.Create("sample.greet", "greet")
                    .Summary("Greet someone.")
                    .Option("loud", o => o.Summary("Shout it."))
                    .Argument("name", a => a.Optional())
                    .Build(),
            },
        ]);

    public bool TryResolve(CommandId commandId, out ICommandHandler? handler)
    {
        handler = commandId.Value == "sample.greet" ? new GreetHandler() : null;

        return handler is not null;
    }
}
```

`PluginContract` is how the assembly says which contract it was built against. It is an assembly
attribute rather than a member on the provider so that a host can read it without loading a type —
see *Loading one* below.

`ICommandProvider` says what commands exist — data, no delegates. `ICommandHandlerResolver` says
what runs them. They are separate interfaces because the answer to the second question may one day
be "another process", and the first half does not change when it is.

`GetCommandsAsync` is async and lazy: it is not called until somebody asks for a catalog, so a
plugin may do real work to find out what it offers.

## Mounting into somebody else's command

```csharp
new CommandContribution
{
    SourceId = SourceId,
    ParentPath = ["build"],                      // <- the host's `build', which this plugin never sees
    Descriptor = CommandBuilder.Create("sample.build.wasm", "wasm")
        .Summary("Build for WebAssembly.")
        .Option("optimize", o => o.Short('O').Takes(ValueTypeRef.Int32).ValueName("LEVEL"))
        .Build(),
}
```

`acme build wasm -O 2` now works. Note what did not have to happen: the plugin does not hold
`build`'s descriptor, does not know who declared it, and cannot have nested itself inside it
inline. `ParentPath` is a path, resolved against whatever catalog exists at the time.

An unresolvable path is `RCL2005` — reported, not thrown, because a host should start even when one
plugin expects a command that is no longer there.

## Loading one

The framework ships **no loader**, on purpose. It has no business deciding where plugins live, how
they are discovered, or whether they are trusted. It offers a registry that accepts contributions
whenever they arrive:

```csharp
var registration = registry.RegisterSource(provider);   // IDisposable
handlers.AddResolver(resolver);
```

`samples/Sample.Cli/PluginLoader.cs` is a complete loader — 239 lines, over half of them comments —
and the
integration tests drive that one rather than a simplified stand-in. Three details in it are worth
copying:

**Give each plugin its own collectible context, and share the contract assembly.**

```csharp
protected override Assembly? Load(AssemblyName assemblyName)
{
    if (assemblyName.Name is "Respect.CommandLine.Abstractions")
    {
        return null;    // defer to the default context — the host's copy
    }

    var path = _resolver.ResolveAssemblyToPath(assemblyName);

    return path is null ? null : LoadFromAssemblyPath(path);
}
```

Returning `null` for the contract assembly is not an optimization. Load a second copy and the
`ICommandProvider` the plugin implements is a *different type* from the one the host tests for: the
plugin loads successfully, contributes nothing, and reports no error. Everything else the plugin
brings should resolve inside its own context, which is what makes two plugins with incompatible
dependency versions possible.

**Check the contract version before touching the plugin's types.**

```csharp
var contract = assembly.GetCustomAttribute<PluginContractAttribute>();

if (contract is null || !ContractVersion.IsSupported(contract.Version)) { /* report and skip */ }
```

That turns a `TypeLoadException` deep inside a member access into one sentence the user can act on.
The answer comes out of assembly metadata, so nothing in the plugin has run when it is given — a
static member on the provider could not manage that, because reading one means loading the type
that declares it. No attribute at all is not version zero; it is an assembly whose contract is
unknown, and saying so is more use to its author than guessing.

**Report failure, never throw it.** A plugin that will not load is something to tell the user
about; it is not a reason for the program to refuse to run. Hand what the loader collected to
`ApplicationOptions.InitialDiagnostics` and the run reports it — same writer, same `--no-color`
decision, inside the `--json` envelope instead of in front of it.

## Unloading

Disposing the registrations removes the commands; unloading the context frees the code:

```csharp
foreach (var registration in registrations) registration.Dispose();
context.Unload();
```

After that, `acme greet` is an unknown command again and the plugin can be replaced without
restarting. `PluginTests` asserts the whole round trip, including — via a `WeakReference` and a few
forced collections — that the assembly is genuinely gone, not merely unregistered. Hold no plugin
type, instance, or `Type` object outside the context, or it will not collect.

Handlers are resolved *through* the plugin's resolver rather than copied out of it, so unloading is
a matter of forgetting one object. That is why `AddResolver` exists beside `Add`.

## Snapshots

`CommandRegistry` is mutable; `CommandCatalog` is an immutable snapshot taken from it. Every run
takes one snapshot and uses it throughout. So a plugin that loads while a command is executing
cannot change the tree under it, and a GUI shell can rebuild its palette from `CatalogChanged`
without racing anything.

## Native AOT

A plugin host cannot be published with native AOT: loading code from a file at run time is what AOT
removes. Commands can still be *declared* as data in an AOT binary — `samples/Sample.Aot` is one,
and CI publishes it on every push to keep the engine trim-clean — but a host that loads plugins
needs a JIT runtime.
