# Respect.CommandLine

> [!WARNING]
> **This project is not ready for use in real-world projects.** The API is unstable and may
> change without notice. Use at your own risk.

[![CI](https://github.com/Hoxiee/Respect.CommandLine/actions/workflows/ci.yml/badge.svg)](https://github.com/Hoxiee/Respect.CommandLine/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/net-10.0-512BD4.svg)](Directory.Build.props)

A declarative CLI framework for .NET where **a command is data, not a class**.

> **Respect for POSIX, for the person typing, and for the plugin that arrives after you shipped.**
>
> Every CLI framework says it respects POSIX. This one keeps a table of tests next to the table of
> rules.

Which looks like this from the outside — a mistyped command, a value that knows what came before
it, and a pipe that gets JSON and nothing else:

```console
$ acme buld
error RCL1001: Unknown command 'buld'.
  did you mean: build?
Usage: acme [options]
   or: acme COMMAND [ARGS]...
Try 'acme --help' for more information.
$ echo $?
2                              # usage error, not 1 — the GNU convention

$ acme repo sync origin -b <TAB>
main  develop  release/0.1
$ acme repo sync upstream -b <TAB>
main  next                     # the completion provider was told which remote

$ acme build app.csproj -j4 --json | jq -c '.status, .data.values.jobs.value'
"Success"                      # .status is the envelope's; .data is what the handler put there
4                              # progress and logs went to stderr; stdout is only the envelope
```

And like this from the inside:

```csharp
var build = CommandBuilder.Create("acme.build", "build")
    .Summary("Compile the project.")
    .Option("jobs", o => o.Short('j').Takes(ValueTypeRef.Int32).ValueName("N").Summary("Parallel jobs."))
    .Argument("project", a => a.Required().OfType(ValueTypeRef.Path).CompletesFiles("*.csproj"))
    .Build();
```

`CommandDescriptor` is an immutable, serializable record — a name, options, arguments and help
text, with no delegates and no `System.Type` anywhere in it. Three things follow, and they are
the reason this exists next to `System.CommandLine` and `Spectre.Console.Cli`:

1. **Commands register at run time.** The command set is not fixed when the host is compiled, so
   a plugin can add one as it loads — including *inside* a command it has never seen.
2. **Declaration is decoupled from execution.** Handlers are resolved by `CommandId` through a
   registry, so a descriptor can travel over IPC and be run by another process without the core
   changing.
3. **Introspection is free.** `--help --json` serializes the command tree, because the model is
   already serializable, and a command is named there the way the parser resolves it. A GUI can
   build a command palette from the same registry the CLI parses from.

Conformance targets: POSIX Utility Conventions, GNU long options,
[Command Line Interface Guidelines](https://clig.dev), machine-readable `--json`, and semver
enforced by an analyzer rather than by memory.

## Hello, world

```csharp
var registry = new CommandRegistry();
using var _ = registry.Register(new CommandContribution { Descriptor = build, SourceId = "acme" });

var app = new CommandLineApplication(registry, new ApplicationOptions { Name = "acme", Version = "1.0.0" });
app.Handlers.Add(build.Id, new BuildHandler());
app.AddCompletion();

return await app.RunAsync(args);
```

A handler never touches `Console`, so the same command runs unchanged behind a GUI or over a pipe:

```csharp
public sealed class BuildHandler : ICommandHandler
{
    public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var jobs = context.Values.GetValueOrDefault<int>("jobs");

        context.Output.WriteLine($"Building with {jobs} jobs.");   // suppressed under --json
        context.Output.AddData("jobs", jobs);                       // the --json envelope

        return ValueTask.FromResult(CommandResult.Success);
    }
}
```

## Plugins

The point of the whole design. A plugin references only `Respect.CommandLine.Abstractions`,
is compiled separately, and is loaded after the host has started:

```csharp
public sealed class SamplePlugin : ICommandProvider, ICommandHandlerResolver
{
    public string SourceId => "sample-plugin";

    public ValueTask<IReadOnlyList<CommandContribution>> GetCommandsAsync(CancellationToken ct) =>
        new([new CommandContribution
        {
            Descriptor = wasm,
            SourceId = SourceId,
            ParentPath = ["build"],   // mounted inside the host's `build`, which it cannot edit
        }]);
}
```

`acme build wasm` now works, appears in `--help`, and completes in the shell — with nothing
regenerated and no restart. Unregistering is `Dispose()`, and the load context is collectible,
so a rebuilt plugin can replace itself in a running process.

`samples/Sample.Plugin` is that plugin, `samples/Sample.Cli/PluginLoader.cs` is a complete
host-side loader in under 250 lines, and `tests/Respect.CommandLine.Integration.Tests` proves
the round trip — including that the assembly is really unloaded. See [docs/plugins.md](docs/plugins.md).

## Packages

| Package | Reference it from |
|---|---|
| `Respect.CommandLine.Abstractions` | Plugins. The command model, the contracts, and the builders. Nothing else. |
| `Respect.CommandLine` | The host. Registry, router, parser, binder, help, output, execution. |
| `Respect.CommandLine.Completion` | The host, if you want tab completion. Separate because it is optional. |

All three are `net10.0`, BCL-only, trimmable, and native-AOT clean — `samples/Sample.Aot`
publishes as a native binary in CI with trim warnings as errors.

## Status

**0.1.0-preview.1.** The engine is complete and covered by 789 tests, including a POSIX/GNU
conformance suite and fuzzing. Known limits, stated rather than discovered later:

- Completion scripts for **fish and PowerShell are preview** — generated by the same engine as
  bash and zsh, but never run against those shells. Using one prints `RCL3005` to stderr.
- Out-of-process execution is designed for, not implemented: `ICommandInvoker` is the seam.
- `docs/schema/command-descriptor.schema.json` is not written yet, so declaring a command from
  a language other than C# means writing the JSON by hand against the model.

## Documentation

| | |
|---|---|
| [architecture.md](docs/architecture.md) | How the pieces fit, and why they are separate. |
| [plugins.md](docs/plugins.md) | Writing a plugin, and loading one. |
| [completion.md](docs/completion.md) | The completion engine, protocol, and shell scripts. |
| [help-output.md](docs/help-output.md) | Help layout rules, and `--help --json`. |
| [json-output.md](docs/json-output.md) | The `--json` envelope: the contract a script depends on. |
| [diagnostics.md](docs/diagnostics.md) | Every `RCL` code, what it means, and what to do about it. |
| [versioning.md](docs/versioning.md) | What breaks when, and how the guard works. |
| `src/*/PublicAPI.Shipped.txt` | The exact public surface, one line per member. The API reference of record. |

Also: [CONTRIBUTING.md](CONTRIBUTING.md) · [CHANGELOG.md](CHANGELOG.md) ·
[SECURITY.md](SECURITY.md) — which is worth two minutes if you plan to load plugins.

## License

MIT. Respect is mutual.
