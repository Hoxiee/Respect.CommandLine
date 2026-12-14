# Respect.CommandLine

> [!WARNING]
> Respect.CommandLine is an early preview. The API may change before 1.0.

[![CI](https://github.com/Hoxiee/Respect.CommandLine/actions/workflows/ci.yml/badge.svg)](https://github.com/Hoxiee/Respect.CommandLine/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/net-10.0-512BD4.svg)](Directory.Build.props)

A declarative command-line framework for .NET. Build a conventional CLI, a runtime-extensible
host, or both from the same command model.

Respect.CommandLine gives an ordinary application the pieces expected from an alternative to
`System.CommandLine` or `Spectre.Console.Cli`:

- POSIX/GNU parsing, including short-option bundles, `--name=value`, `--`, and
  `POSIXLY_CORRECT`;
- typed options and arguments with command-line, environment, configuration, and default-value
  precedence;
- generated help, diagnostics with stable codes, shell completion, and version handling, with one
  diagnostic per mistake and did-you-mean suggestions;
- a versioned `--json` result envelope that keeps machine output separate from prose;
- BCL-only packages that are trimming-safe and Native AOT compatible.

Commands are immutable data rather than classes or delegates. That also lets applications add
commands at runtime, serialize the command tree, or execute a command through another invoker.
Those capabilities are available when needed; they do not require an application to support
third-party plugins.

## Install

For a normal CLI:

```sh
dotnet add package Respect.CommandLine
```

Add completion only when you want it:

```sh
dotnet add package Respect.CommandLine.Completion
```

For a normal CLI, there is no plugin package or loader involved. Plugin authors reference
`Respect.CommandLine.Abstractions` instead of the engine.

## A regular CLI

Define a command, register its handler, and run the application:

```csharp
using Respect.CommandLine;

var build = CommandBuilder.Create("acme.build", "build")
    .Summary("Compile a project.")
    .Option("jobs", option => option
        .Short('j')
        .Takes(ValueTypeRef.Int32)
        .Default(1)
        .ValueName("N")
        .Summary("Number of parallel jobs."))
    .Argument("project", argument => argument
        .Required()
        .OfType(ValueTypeRef.Path)
        .CompletesFiles("*.csproj"))
    .Build();

var registry = new CommandRegistry();
using var registration = registry.Register(new CommandContribution
{
    Descriptor = build,
    SourceId = "acme",
});

var application = new CommandLineApplication(registry, new ApplicationOptions
{
    Name = "acme",
    Version = "1.0.0",
});

application.Handlers.Add(build.Id, context =>
{
    var project = context.Values.GetValueOrDefault<string>("project");
    var jobs = context.Values.GetValueOrDefault<int>("jobs");

    context.Output.WriteLine($"Building {project} with {jobs} jobs.");
    context.Output.AddData("project", project);
    context.Output.AddData("jobs", jobs);

    return 0;
});

return await application.RunAsync(args);
```

The same declaration drives parsing, help, and JSON. The optional completion package reads it too:

```console
$ acme build src/App.csproj -j 4
Building src/App.csproj with 4 jobs.

$ acme build --help
USAGE
  acme build [OPTIONS] <PROJECT>

DESCRIPTION
  Compile a project.

$ acme build src/App.csproj -j nope
error RCL1006: Invalid value for 'jobs': 'nope' is not a whole number.
$ echo $?
2

$ acme build src/App.csproj -j 4 --json | jq '.data.jobs'
4
```

This application performs no assembly scanning or plugin discovery. Only the command registered
by its own code is available. See [Getting started](docs/getting-started.md) for subcommands,
validation, configuration, and optional completion.

### Standard options

`--help`, `--version`, `--json`, and `--no-color` are injected as global options by default. A host
that owns one of those spellings, or has no version to report, selects the rest:

```csharp
new ApplicationOptions
{
    StandardOptions = StandardOptions.Help | StandardOptions.Version,
}
```

`StandardOptions.All` is the default. `InjectStandardOptions = false` remains the legacy off switch
and forces `StandardOptions.None`. A spelling that is not injected is not special: it is parsed as
an ordinary unknown option, with the usual diagnostic and suggestions. A host global option under
one of those names keeps it either way. At the command level, `help` and `version` remain reserved;
`json` and `no-color` can be declared locally and then shadow the global spelling.

## If you are coming from another CLI framework

The day-to-day workflow stays familiar:

| Need | Respect.CommandLine |
|---|---|
| Declare a command | `CommandBuilder` → immutable `CommandDescriptor` |
| Attach behavior | `application.Handlers.Add(commandId, handler)` |
| Parse and validate | `ValueTypeRef`, `AllowedValues`, arity, conflicts, dependencies |
| Render help | `--help` or `--help --json` from the same declaration |
| Add completion | Reference `Respect.CommandLine.Completion`, then call `AddCompletion()` |
| Add plugins | Optional: implement your own loader and call `RegisterSource()` |

You can start with the static path above and adopt runtime registration later without rewriting
the command declarations.

## Optional: runtime-extensible hosts

A host may accept commands after startup through the same registry. A plugin references only
`Respect.CommandLine.Abstractions` and contributes descriptors through `ICommandProvider`:

```csharp
[assembly: PluginContract(ContractVersion.Current)]

public sealed class WasmPlugin : ICommandProvider, ICommandHandlerResolver
{
    public string SourceId => "wasm";

    public ValueTask<IReadOnlyList<CommandContribution>> GetCommandsAsync(
        CancellationToken cancellationToken)
        => ValueTask.FromResult<IReadOnlyList<CommandContribution>>
        ([
            new CommandContribution
            {
                SourceId = SourceId,
                ParentPath = ["build"],
                Descriptor = CommandBuilder.Create("wasm.build", "wasm")
                    .Summary("Build for WebAssembly.")
                    .Build(),
            },
        ]);

    public bool TryResolve(CommandId commandId, out ICommandHandler? handler)
    {
        handler = commandId.Value == "wasm.build" ? new WasmHandler() : null;
        return handler is not null;
    }
}
```

The host chooses whether and how to discover that assembly, then opts in explicitly:

```csharp
var commandRegistration = registry.RegisterSource(provider);
var handlerRegistration = application.Handlers.AddResolver(resolver);
```

Respect.CommandLine never scans a directory or loads an assembly on its own. The host owns its
allowlist, signatures, manifests, and load locations. A loaded in-process plugin has the process's
permissions; `AssemblyLoadContext` is not a security sandbox. See [Plugins](docs/plugins.md) and
the [security policy](SECURITY.md) before accepting third-party code.

Name conflicts are deterministic. Built-in commands can receive `BuiltInPriority`; losing plugin
commands remain available as `source:name` under the default policy. Curated hosts can instead
select `ConflictPolicy.Fail` and reject catalogs with errors. `Priority` and `Replace` are catalog
inputs, not permissions: a host accepting third-party contributions should normalize priorities
and reject replacements unless its own policy explicitly allows them.

## Why commands are data

`CommandDescriptor` contains names, options, arguments, help text, and metadata. It contains no
delegate and no `System.Type`. Execution is registered separately by stable `CommandId`.

That separation provides three useful properties without changing the basic CLI workflow:

| Property | What it enables |
|---|---|
| One immutable command model | Parsing, help, completion, JSON introspection, and GUI command palettes use the same tree. |
| Handlers resolved by ID | Commands can be renamed or qualified after a collision without changing which code runs. |
| Runtime registration | Trusted application modules or optional plugins can add and remove commands without rebuilding the host. |

Every invocation uses an immutable catalog snapshot. Loading or unloading a command while another
command is running cannot change that invocation's route or syntax.

## Packages

| Package | Use it for |
|---|---|
| `Respect.CommandLine` | Applications and hosts: registration, parsing, binding, help, output, and execution. |
| `Respect.CommandLine.Completion` | Optional bash, zsh, fish, and PowerShell completion. |
| `Respect.CommandLine.Abstractions` | Plugin or shared-contract projects that must not depend on the engine. Applications receive it transitively. |

All packages target .NET 10 and have no runtime dependencies outside the BCL.

Every package includes its README and a `.snupkg` symbol package, so a debugger can step into the
framework rather than guess from a stack trace. `scripts/verify-pack.sh` is the release gate: it
packs the solution into a temporary directory and refuses a release with a missing package, a
package without its README, or a dependency on a project that was not packed.

Completion answers are capped at 1000 candidates by default, so a runaway provider cannot flood a
shell menu. Pass `maxItems` to `AddCompletion`; `0` means no limit. A cached snapshot records the
same limit.

## Benchmarks

The in-process microbenchmark lives in `benchmarks/Respect.CommandLine.Benchmarks`; the separate
process-startup benchmark lives in `benchmarks/Respect.CommandLine.ProcessBenchmarks`. All three
libraries build the same command shape: `cmd-0` … `cmd-999`, each with `--kind` (`fast`/`safe`),
`--verbose`, and an optional `target` argument, with handlers reading the bound values and output
discarded. `cold` constructs the command model and invokes one leaf; `warm` reuses an already
constructed app; `--help` renders root help for 1000 commands. This measures framework work, not
process startup.

Measured on .NET 10.0.13, 12 logical cores, Release, median of three runs pinned to one core
(`taskset -c 11`), against System.CommandLine 3.0.1 and Spectre.Console.Cli 0.57.2:

| Scenario | Respect.CommandLine | System.CommandLine | Spectre.Console.Cli |
|---|---:|---:|---:|
| Cold, 1 command + invoke | 0.012 ms / 6.9 KB | 0.008 ms / 8.7 KB | 0.130 ms / 110.0 KB |
| Cold, 1000 commands + invoke | 1.65 ms / 1.35 MB | 1.23 ms / 2.42 MB | 20.0 ms / 10.47 MB |
| Warm invoke, 1000 commands | 0.005 ms / 1.88 KB | 0.059 ms / 146 KB | 19.5 ms / 9.98 MB |
| Root `--help`, 1000 commands | 0.174 ms / 518 KB | 2.19 ms / 2.51 MB | 47.8 ms / 21.19 MB |

On the 1000-command cold path Respect is 1.34x System.CommandLine (1.65 ms vs 1.23 ms) while
allocating less (1.35 MB vs 2.42 MB). Single-command cold is 12 µs vs 8 µs (1.5x), again with
fewer allocations; that fixed startup overhead is the remaining gap. Warm invocation and help are
faster, with far fewer allocations. Spectre.Console.Cli is substantially slower on both cold and
warm paths in this harness. The cold gap is the price of validating every descriptor and building
an immutable, versioned catalog; in exchange, the same catalog lets `CommandRegistry` add and
remove commands at runtime, resolve handler IDs separately from names, and expose one model to
help, completion, and `--json`. For a static CLI, System.CommandLine has less upfront work; for
repeated invocations or a host that extends its command tree, Respect does not redo that work per
run.

Reproduce:

```sh
dotnet run --project benchmarks/Respect.CommandLine.Benchmarks -c Release
```

On Linux, pinning the process to a core (`taskset -c <n> ...`) reduces scheduler noise.

### Real process startup

`benchmarks/Respect.CommandLine.ProcessBenchmarks` builds three standalone Release apphosts and
spawns a fresh OS process for every sample. Each sample includes the .NET host/runtime, model
construction, JIT, one invocation or root help, and process exit; stdout and stderr are drained,
and the three frameworks are interleaved. Medians of 11 processes after 2 warmups on .NET 10.0.13,
12 logical cores:

| Scenario | Respect.CommandLine | System.CommandLine | Spectre.Console.Cli |
|---|---:|---:|---:|
| Startup + 1 command + invoke | 54.4 ms | 33.1 ms | 75.3 ms |
| Startup + 1000 commands + invoke | 58.2 ms | 36.0 ms | 99.8 ms |
| Startup + 1000 commands + `--help` | 60.3 ms | 61.8 ms | 180.5 ms |

Process startup is dominated by the .NET host and runtime/JIT rather than command parsing. Going
from 1 to 1000 commands adds about 4 ms for Respect and 3 ms for System.CommandLine. Respect's
plain invocation is about 22 ms slower than System.CommandLine in this framework-dependent
deployment, but root help is at parity or slightly faster because System.CommandLine spends more
on that path. These numbers are ordinary Release apphosts, not ReadyToRun or Native AOT; the latter
are a different deployment and deserve their own measurement.

Reproduce:

```sh
dotnet run --project benchmarks/Respect.CommandLine.ProcessBenchmarks/Runner -c Release
```

The runner accepts `--iterations N` and `--warmup N` when a narrower sample is useful.

## Project status

The current version is `0.1.0`, the first non-preview release. The engine is covered by unit,
conformance, completion, integration, and Native AOT build tests. The public API follows the
versioning policy below: it may still change before 1.0, but a breaking change requires a minor
release and a changelog entry.

Current limitations:

- the public API may change before 1.0;
- fish and PowerShell completion scripts are preview; their generated scripts are parsed in CI (fish on Linux, PowerShell on Windows), but not exercised interactively;
- `ICommandInvoker` provides the extension point for out-of-process execution, but no transport
  ships yet;
- the JSON Schema for declaring descriptors outside .NET is available in
  [docs/schema](docs/schema/README.md); it covers the wire shape, not the runtime validation rules.

## Documentation

| Guide | Contents |
|---|---|
| [Getting started](docs/getting-started.md) | Build a static CLI, add subcommands, validate input, and enable completion. |
| [Architecture](docs/architecture.md) | Command data, catalog snapshots, and the execution pipeline. |
| [Help output](docs/help-output.md) | Text and JSON help contracts. |
| [Machine-readable output](docs/json-output.md) | The versioned `--json` envelope. |
| [JSON Schema](docs/schema/README.md) | Draft 2020-12 schema for command descriptors read or declared outside .NET. |
| [Shell completion](docs/completion.md) | Installation, completion sources, and custom providers. |
| [Cached completion](docs/completion-cache.md) | A static frontend, its input manifest, and freshness rules. |
| [Plugins](docs/plugins.md) | The optional plugin contract, loading, unloading, and trust boundary. |
| [Diagnostics](docs/diagnostics.md) | Stable diagnostic codes and their remedies. |
| [Versioning](docs/versioning.md) | Compatibility guarantees for APIs, plugins, JSON, and diagnostics. |

See [CONTRIBUTING.md](CONTRIBUTING.md) to build and test the repository.

## License

[MIT](LICENSE)
