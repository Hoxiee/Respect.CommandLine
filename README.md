# Respect.CommandLine

**A declarative command-line framework for .NET where commands are data.**

[![CI](https://github.com/Hoxiee/Respect.CommandLine/actions/workflows/ci.yml/badge.svg)](https://github.com/Hoxiee/Respect.CommandLine/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/Respect.CommandLine?label=nuget)](https://www.nuget.org/packages/Respect.CommandLine)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/Hoxiee/Respect.CommandLine/blob/master/LICENSE)
[![.NET 8 | 10](https://img.shields.io/badge/net-8.0%20%7C%2010.0-512BD4.svg)](https://github.com/Hoxiee/Respect.CommandLine/blob/master/Directory.Build.props)
[![Native AOT ready](https://img.shields.io/badge/Native%20AOT-ready-brightgreen.svg)](https://github.com/Hoxiee/Respect.CommandLine/tree/master/samples/Sample.Aot)
[![Docs](https://img.shields.io/badge/docs-hoxiee.github.io-2ea44f.svg)](https://hoxiee.github.io/Respect.CommandLine/)

Respect.CommandLine is a small, dependency-free CLI framework for .NET 8 and .NET 10. Describe each command
once with `CommandBuilder`; that immutable declaration drives routing, POSIX/GNU parsing, typed
binding, generated help, diagnostics, shell completion, and `--json` output.

Start with a conventional static CLI. If the host later needs runtime modules or plugins, the same
model extends to them without rewriting command declarations or changing how handlers execute.

> **One model, every surface.** Parsing, help, completion, JSON introspection, and GUI command
> palettes all read the same command tree. Handlers stay separate, keyed by stable `CommandId`.

## Contents

- [Why Respect?](#why-respect)
- [Quick start](#quick-start)
- [What you get](#what-you-get)
- [Packages](#packages)
- [Runtime-extensible hosts](#runtime-extensible-hosts)
- [Performance](#performance)
- [Documentation](#documentation)
- [Project status](#project-status)
- [Contributing and security](#contributing-and-security)
- [License](#license)

## Why Respect?

Most CLI frameworks make the command declaration and its execution one object. Respect keeps them
apart:

- **Commands are data.** `CommandDescriptor` is immutable and contains no delegates and no
  `System.Type`. It can be serialized, inspected, diffed, and passed across a process boundary.
- **Handlers live beside the model.** They are registered by `CommandId`, so renaming a command or
  resolving a name collision never changes which code runs.
- **Every surface shares one tree.** Routing, parsing, validation, help, completion, and `--json`
  all read the same catalog.
- **Runtime extensibility is a seam, not the default.** A static CLI uses
  `StaticCommandLineApplication`, whose command tree is sealed at build time and has no mutation
  API. A host that needs modules or plugins opts in to `CommandLineApplication`, providers,
  immutable snapshots, and deterministic conflict policies.
- **AI-agent native.** The optional MCP package projects the same catalog as a Model Context
  Protocol server over stdio, with an ASP.NET Core Streamable HTTP transport in
  `Respect.CommandLine.Mcp.AspNetCore` — tools with generated JSON Schemas and annotations,
  resources with the command model, and the same structured result envelope and diagnostics that
  `--json` emits. Its security layer, confirmation, progress, and redacted audit log apply to both
  transports. External conformance is checked by a pinned official SDK harness.
- **Deployment stays boring.** The packages target .NET 8 and .NET 10, depend only on the BCL, and are
  trimming-safe and Native AOT compatible. There is no reflection on the command path.

**A good fit when you want:**

- a polished CLI with conventional POSIX/GNU behavior, useful diagnostics, and readable help;
- typed values with clear precedence across command line, environment, configuration, and defaults;
- structured `--json` output and shell completion from the same declaration;
- a host that can add or remove commands at runtime without changing in-flight invocations;
- a trimmed or Native AOT deployment with no third-party runtime dependencies.

**Different by design:** Respect.CommandLine owns the command contract, not full-screen terminal
rendering. If you need tables, layouts, live progress, or rich widgets, pair it with a console UI
library. If you prefer attribute/reflection-first discovery, System.CommandLine or
Spectre.Console.Cli may fit your style more directly.

## Quick start

Create a .NET 8 or .NET 10 console app and add the package:

```sh
dotnet new console -n acme
cd acme
dotnet add package Respect.CommandLine
```

Replace `Program.cs` with:

```csharp
using Respect.CommandLine;

var application = StaticCommandLineApplication.Create("acme", "1.0.0", "Acme developer tools.")
    .Command(
        "acme.build",
        build => build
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
                .Summary("Project to compile.")
                .CompletesFiles("*.csproj")),
        context =>
        {
            var project = context.Values.GetValueOrDefault<string>("project");
            var jobs = context.Values.GetValueOrDefault<int>("jobs");

            context.Output.WriteLine($"Building {project} with {jobs} jobs.");
            context.Output.AddData("project", project);
            context.Output.AddData("jobs", jobs);

            return 0;
        })
    .Build();

return await application.RunAsync(args);
```

The examples below use `acme` as the installed executable name; while trying it locally,
`dotnet run --` works in its place. That is the whole program: parsing, help, validation,
structured output, and completion all come from the declaration above.

```console
$ acme build src/App.csproj -j 4
Building src/App.csproj with 4 jobs.

$ acme build --help
USAGE
  acme build [OPTIONS] <PROJECT>

DESCRIPTION
  Compile a project.

ARGUMENTS
  PROJECT    Project to compile.

OPTIONS
  -j, --jobs=N    Number of parallel jobs. [default: 1]

GLOBAL OPTIONS
  -h, --help        Show help and exit.
      --version     Show the version and exit.
      --json        Write a machine-readable result envelope on standard output.
      --no-color    Disable ANSI styling.

EXIT STATUS
  0      The command succeeded.
  1      The command ran and reported a failure.
  2      The command line was not understood; nothing ran.
  130    Interrupted before finishing.

$ acme build src/App.csproj -j nope
error RCL1006: Invalid value for 'jobs': 'nope' is not a whole number.

USAGE
  acme build [OPTIONS] <PROJECT>

Try 'acme build --help' for more information.

$ echo $?
2

$ acme build src/App.csproj -j 4 --json | jq '.data'
{
  "project": "src/App.csproj",
  "jobs": 4
}
```

The same declaration also drives shell completion once you reference the optional completion
package: add `.AddCompletion()` to the builder chain before `.Build()`. To expose the same commands
to AI agents, reference `Respect.CommandLine.Mcp` and add `.AddMcp()` before `.Build()`; run
`acme mcp serve` over stdio or `acme mcp describe` to inspect the generated tool and resource
manifest. See [MCP server](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/mcp.md).

To start from a working host, scaffold one:

```sh
dotnet new install Respect.CommandLine.Templates
dotnet new respect-cli -n MyCli
```

For an existing System.CommandLine project, install the scanner and produce a migration report:

```sh
dotnet tool install --global Respect.CommandLine.Migration
respect-migrate scan . --format markdown --output migration-report.md
```

The static facade is closed by construction. `StaticCommandLineApplication` exposes only
`Options`, the immutable `Catalog`, and `RunAsync`; it has no registry, handler registry, provider
seam, or invoker list to attach to. `Build()` validates the whole tree, fails on declaration or
name errors, copies the handlers, and seals the application. Mutating the builder afterwards cannot
change what was built, and there is no ambient discovery or loading path for a plugin to find. For
same-process code, reflection is still possible; process isolation remains the security boundary.

Continue with [Getting started](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/getting-started.md)
for subcommands, environment and configuration fallbacks, custom validations, and completion.

## What you get

| Area | Included |
|---|---|
| Parsing | POSIX/GNU conventions: short-option bundles, `--name=value`, `--`, GNU prefix matching, operands after options, and `POSIXLY_CORRECT`; recursive options, opt-in unmatched-token passthrough, a shell-independent command-line splitter, and bounded `@file` response files. |
| Binding | Typed options and arguments with `command line > environment > configuration > default` precedence; handlers can inspect which source won, and host validators run on the bound values before invocation. |
| Security | Secret-marked options/arguments plus `SecretRedactor` redact prose, diagnostics, JSON data, envelopes and completion contexts; confined completion file I/O resists symlink/FIFO/parent-swap races. |
| Help | Deterministic text help in display-cell widths, optional colour, compact policies, metadata annotations/groups, and machine-readable `--help --json`. |
| Diagnostics | Stable `RCL` codes, did-you-mean suggestions, remedies and structured next-command hints, one diagnostic per mistake, and the command's usage block on errors. |
| Output | A versioned `--json` envelope (contract 2) with structured data, per-command payload JSON Schemas, optional handler progress, and next-command hints, prose on standard error, and GNU exit codes. |
| Observability | BCL-based `ActivitySource` spans and `Meter` metrics for command executions under `Respect.CommandLine`, compatible with OpenTelemetry listeners. |
| Migration | Optional `respect-migrate` dotnet tool scans C# sources for System.CommandLine constructs and reports file/line mappings in text, JSON, or Markdown, with CI `--fail-on` thresholds; `Respect.CommandLine.Analyzers` adds in-IDE diagnostics and safe code fixes. |
| Completion | bash, zsh, fish, and PowerShell scripts generated from the catalog, custom value providers, and an optional cached frontend. |
| Extensibility | Runtime registration and removal, immutable catalog snapshots, conflict policies, an optional plugin contract, an optional out-of-process transport, and an in-process testing host with assertions. |
| AI agents | `Respect.CommandLine.Mcp` serves every visible leaf command as an MCP tool over stdio, with generated input and per-command output schemas, annotations from `ReadOnly`/`Effects`, structured result envelopes, diagnostics, progress notifications, dynamic `tools/list_changed`, `respect://` resources, allowlist/denylist/read-only policy, destructive confirmation via host or MCP elicitation, redacted JSON Lines audit logging, and `mcp serve` security flags. `Respect.CommandLine.Mcp.AspNetCore` exposes the same server over Streamable HTTP with origin/Host checks, authorization hooks, SSE, and legacy sessions. |
| Deployment | .NET 8 and .NET 10, BCL-only dependencies, trim-safe and Native AOT compatible, shipped with README and source-linked symbol packages. |

By default an application injects `--help`, `--version`, `--json`, and `--no-color`. A host that
has no version to report, or owns one of those spellings itself, selects the subset it wants with
`ApplicationOptions.StandardOptions`. See
[Help output](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/help-output.md) for
the ownership rules.

## Packages

| Package | Install | Use it for |
|---|---|---|
| `Respect.CommandLine` | `dotnet add package Respect.CommandLine` | Applications and hosts: registration, parsing, binding, help, diagnostics, output, and execution. |
| `Respect.CommandLine.Completion` | `dotnet add package Respect.CommandLine.Completion` | Optional bash, zsh, fish, and PowerShell completion. |
| `Respect.CommandLine.Process` | `dotnet add package Respect.CommandLine.Process` | Optional out-of-process command transport over stdio. |
| `Respect.CommandLine.Typed` | `dotnet add package Respect.CommandLine.Typed` | Optional attribute-declared typed command contracts with a trim/AOT-safe source-generated descriptor, binder, enum/converter mapping and completion provider registration. |
| `Respect.CommandLine.Mcp` | `dotnet add package Respect.CommandLine.Mcp` | Optional Model Context Protocol server generation: `mcp serve` over stdio, generated tool schemas/annotations, progress, dynamic tool lists, `respect://` resources, structured results and diagnostics, security policy/confirmation/audit, and runtime security flags. |
| `Respect.CommandLine.Mcp.AspNetCore` | `dotnet add package Respect.CommandLine.Mcp.AspNetCore` | Optional Streamable HTTP MCP transport for ASP.NET Core minimal APIs: `POST`/`GET`/`DELETE`, JSON or SSE responses, modern stateless requests, legacy `Mcp-Session-Id`, origin/Host checks, authorization hooks, and the same policy/progress/audit engine. |
| `Respect.CommandLine.Analyzers` | `dotnet add package Respect.CommandLine.Analyzers` | Optional Roslyn analyzer and code-fix package for in-IDE System.CommandLine migration guidance (`RCLM001`–`RCLM024`) and safe code fixes. |
| `Respect.CommandLine.Testing` | `dotnet add package Respect.CommandLine.Testing` | In-process `CommandTestHost` and framework-agnostic assertions over captured command results. |
| `Respect.CommandLine.Templates` | `dotnet new install Respect.CommandLine.Templates` | `dotnet new respect-cli` template: a runnable CLI with an output schema, `--json`, MCP commands, and a greet command. |
| `Respect.CommandLine.Migration` | `dotnet tool install --global Respect.CommandLine.Migration` | `respect-migrate scan`: syntax-only System.CommandLine migration report with concrete Respect equivalents, text/JSON/Markdown output, and CI thresholds. |
| `Respect.CommandLine.Abstractions` | `dotnet add package Respect.CommandLine.Abstractions` | Plugin and shared-contract projects that must not depend on the engine. Applications receive it transitively. |

The eight library packages target .NET 8 and .NET 10, ship with their README and a `.snupkg` symbol package,
and have no runtime dependencies outside the BCL; `Respect.CommandLine.Analyzers` is a build-time
analyzer package (no runtime dependency or symbol package), `Respect.CommandLine.Templates` is a
`dotnet new` template package, and `Respect.CommandLine.Migration` is a `dotnet tool`. A normal CLI needs only `Respect.CommandLine`; add
`Respect.CommandLine.Completion` when you want shell completion, `Respect.CommandLine.Process`
when commands run in a worker process, `Respect.CommandLine.Typed` for typed declarations whose
descriptor/binder are generated at build time, `Respect.CommandLine.Mcp` to expose the same
command catalog to AI agents, or `Respect.CommandLine.Testing` for in-process command tests. There
is no plugin loader or assembly discovery involved.

## Runtime-extensible hosts

`StaticCommandLineApplication` has no registration or provider surface at all. When a host wants
modules or plugins, use the mutable `CommandLineApplication` and `CommandRegistry` directly:

```csharp
var registry = new CommandRegistry();
var application = new CommandLineApplication(registry, options);
```

A plugin references the same model through `Respect.CommandLine.Abstractions`, receives
descriptors from an `ICommandProvider`, and resolves handlers separately through
`ICommandHandlerResolver`:

```csharp
var commands = registry.RegisterSource(provider);
var handlers = application.Handlers.AddResolver(resolver);
```

The host decides what to load and from where; Respect.CommandLine never scans a directory or loads
an assembly on its own. Every invocation runs against an immutable catalog snapshot, so registering
or removing a command cannot change an in-flight route. Name conflicts are deterministic: built-in
commands can keep their names with `BuiltInPriority`, and losing contributions remain available as
`source:name` unless the host chooses another `ConflictPolicy`.

A loaded in-process plugin runs with the host process's permissions; `AssemblyLoadContext` isolates
versions and enables unloading, but it is not a security sandbox. A worker process has the same
trust requirement and is not a sandbox either. See
[Plugins](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/plugins.md) for the loading
contract, unload rules, and trust boundary,
[Out-of-process commands](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/out-of-process.md)
for the stdio transport, and
[SECURITY.md](https://github.com/Hoxiee/Respect.CommandLine/blob/master/SECURITY.md) for the
security policy. Runtime assembly loading requires a JIT runtime; static command registration
remains Native AOT compatible.

## Performance

Representative results from the repository's 1.1.0 optimization snapshot on .NET 10.0.13, against
System.CommandLine 3.0.1 and Spectre.Console.Cli 0.57.2, on a shared 12-logical-core host. Each
comparison builds the same command shape for every framework, including 1-command and 1000-command
cases, and discards handler output. Allocation counts are deterministic; timings vary with load.

**In-process** (time / allocations):

| Scenario | Respect.CommandLine | System.CommandLine | Spectre.Console.Cli |
|---|---:|---:|---:|
| Cold, 1 command + invoke | 0.014 ms / 8.52 KB | 0.008 ms / 8.68 KB | 0.141 ms / 110.9 KB |
| Cold, 1000 commands + invoke | 2.74 ms / 2.46 MB | 1.50 ms / 2.42 MB | 24.85 ms / 10.49 MB |
| Warm invoke, 1000 commands | 0.007 ms / 2.38 KB | 0.081 ms / 146.1 KB | 28.34 ms / 9.99 MB |
| Root `--help`, 1000 commands | 2.62 ms / 2.01 MB | 2.34 ms / 2.51 MB | 49.84 ms / 21.18 MB |

**Real process startup** (fresh OS process per sample, ordinary Release apphosts):

| Scenario | Respect.CommandLine | System.CommandLine | Spectre.Console.Cli |
|---|---:|---:|---:|
| Startup + 1 command + invoke | 63.7 ms | 35.6 ms | 77.0 ms |
| Startup + 1000 commands + invoke | 67.1 ms | 37.6 ms | 101.3 ms |
| Startup + 1000 commands + `--help` | 78.0 ms | 63.0 ms | 183.0 ms |

Warm invocation is dramatically faster with far fewer allocations; cold model construction,
validation, and catalog building remain the gap to System.CommandLine (about 1.8x on the 1000-command
cold path). The 1.1.0 work cut plain process startup for 1/1000 commands from 73.7/78.6 ms to
63.7/67.1 ms and made the MCP 1000-tool `tools/list` hot path serve cached UTF-8 from ~20 ms /
25.9 MB per request to ~0.004 ms / 4.1 KB. See [Benchmarks](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/benchmarks.md)
for the full methodology, MCP results, and caveats.

For a latency-sensitive CLI, publish with ReadyToRun (`-p:PublishReadyToRun=true`, optionally with
`--self-contained false` and a target RID). A paired 1000-command ReadyToRun run on the shared host
measured **39.5 ms for Respect vs 24.7 ms for System.CommandLine** (an earlier quieter run measured
32.8 ms vs 22.6 ms). Native AOT removes host/JIT startup almost entirely (the `Sample.Aot` binary
starts in about 2–3 ms), with the restriction that dynamic plugin loading requires a JIT runtime.

See [Benchmarks](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/benchmarks.md) for
the full methodology, deployment guidance, caveats, and reproduction commands.

## Documentation

The guides are also published as a static site at <https://hoxiee.github.io/Respect.CommandLine/>.

| Guide | What it covers |
|---|---|
| [Showcase](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/showcase.md) | Runnable first-party examples, what each demonstrates, and how real users can be listed. |
| [Roadmap](https://github.com/Hoxiee/Respect.CommandLine/blob/master/ROADMAP.md) | Current release preparation, adoption status, and planned directions. |
| [Getting started](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/getting-started.md) | Build a CLI, add subcommands, validate input, use configuration, enable completion, and declare typed commands. |
| [System.CommandLine compatibility](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/system-command-line-compatibility.md) | Concept mapping, covered features, safety differences, and deliberate CLI-syntax deviations for teams migrating from System.CommandLine. |
| [Migration tool](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/migration-tool.md) | `respect-migrate scan`: install, options, rule map, report shape, and limitations. |
| [Roslyn analyzers](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/analyzers.md) | `Respect.CommandLine.Analyzers` rules `RCLM001`–`RCLM024`, supported code fixes, and limitations. |
| [Architecture](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/architecture.md) | Commands as data, immutable catalog snapshots, and the execution pipeline. |
| [Help output](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/help-output.md) | Text and JSON help, colours, compact layouts, and global option ownership. |
| [Machine-readable output](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/json-output.md) | The versioned `--json` envelope and structured handler data. |
| [Diagnostics](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/diagnostics.md) | Stable diagnostic codes and their remedies. |
| [Shell completion](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/completion.md) | Installation, completion sources, custom providers, and limits. |
| [Cached completion](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/completion-cache.md) | A static frontend, its input manifest, and freshness rules. |
| [Completion internals](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/completion-internals.md) | Shell-specific notes for script authors and maintainers. |
| [Plugins](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/plugins.md) | The optional plugin contract, loading, unloading, and trust boundary. |
| [Out-of-process commands](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/out-of-process.md) | Process workers, descriptor discovery, the stdio protocol, and limits. |
| [MCP server](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/mcp.md) | MCP tool and resource generation over stdio, schema and annotation mapping, progress, dynamic tool lists, security/confirmation/audit, dual modern/legacy protocol support, and limits. |
| [MCP over Streamable HTTP](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/mcp-http.md) | ASP.NET Core endpoint, JSON/SSE responses, sessions, origin/Host/auth guards, configuration, and limits. |
| [MCP conformance](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/mcp-conformance.md) | Official SDK harness, covered protocol behavior, manual client matrix, and CI conformance job. |
| [Cookbook](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/cookbook.md) | Runnable recipes for static and dynamic CLIs, typed commands, completion, MCP, testing, observability, plugins, and migration. |
| [Testing commands](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/testing.md) | The in-process test host, assertions, and captured execution options. |
| [Observability](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/observability.md) | Activity spans, metrics, tags, and OpenTelemetry listener setup. |
| [JSON Schema](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/schema/README.md) | Draft 2020-12 schema for command descriptors read or declared outside .NET. |
| [Versioning](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/versioning.md) | Compatibility guarantees for APIs, plugins, JSON, and diagnostics. |
| [Benchmarks](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/benchmarks.md) | Methodology, full tables, caveats, and reproduction commands. |
| [Releasing](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/releasing.md) | Signed package workflow, SBOM/provenance, maintainer checklist, and rollback notes. |

## Project status

`1.0.0` is the latest published stable release. This tree is prepared for `1.1.0` — version,
shipped public API baselines, changelog, package gates, and dry-run release automation are in
place; publishing requires the signing secrets and NuGet Trusted Publishing policy described in
[Releasing](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/releasing.md). The
engine is covered by unit, conformance, completion, integration, .NET 8, and Native AOT build
tests. The public API, plugin ABI, JSON envelope and diagnostic codes follow the versioning
policy: compatible additions require a minor release, breaking changes a major release, and every
change is recorded in the changelog.

Current limits:

- the process transport runs one worker per invocation over stdio; it does not pool or multiplex
  workers, and custom converter value types do not cross the boundary;
- the JSON Schema describes the descriptor wire shape, not the runtime validation rules;
- runtime plugin loading requires a JIT runtime; Native AOT supports static command registration;
- the MCP packages do not implement prompts, completions, resource subscriptions, logging, or
  tasks; Streamable HTTP sessions are process-local and the transport package does not configure
  CORS, TLS termination, or rate limiting;
- the migration analyzer's automatic code fixes cover `CommandLineParser.SplitCommandLine` and a
  deliberately narrow top-level `RootCommand` program shape; other constructs remain diagnostic-
  only for manual migration or `respect-migrate scan`.

See [Versioning](https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/versioning.md) and
[CHANGELOG.md](https://github.com/Hoxiee/Respect.CommandLine/blob/master/CHANGELOG.md) for the
compatibility policy and release notes.

## Contributing and security

Contributions are welcome. See
[CONTRIBUTING.md](https://github.com/Hoxiee/Respect.CommandLine/blob/master/CONTRIBUTING.md) for
build, test, and API-baseline rules. For security issues, report privately through GitHub's
vulnerability reporting flow; see
[SECURITY.md](https://github.com/Hoxiee/Respect.CommandLine/blob/master/SECURITY.md) for the scope
and the plugin trust boundary.

## License

[MIT](https://github.com/Hoxiee/Respect.CommandLine/blob/master/LICENSE) © Respect contributors.
