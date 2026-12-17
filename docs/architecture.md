# Architecture

Respect.CommandLine has a small core for ordinary, statically composed CLIs. Runtime registration
and plugins use the same seams, but are optional. The framework performs no discovery or dynamic
loading; the catalog changes only when application code registers or removes contributions.

There are two public application front doors over the same pipeline:

- `StaticCommandLineApplication` is closed by construction. Its builder validates root descriptors
  once, compiles an immutable `CommandCatalog`, copies the handlers, and returns an object with no
  registry, provider, or invoker registration surface. It is the default choice for an ordinary
  CLI.
- `CommandLineApplication` is the open host. It owns a mutable `CommandRegistry`, exposes handlers
  and invokers, and accepts providers for runtime modules and plugins.

The central model is simple: **a command is data.** `CommandDescriptor` is an immutable record
holding a name, options, arguments, help text, and metadata. It holds no delegate and no
`System.Type`, so it can be serialized and inspected without loading executable code.

```
Respect.CommandLine.Abstractions   shared model, contracts, builders, DisplayText, redaction, and diagnostics.
Respect.CommandLine                the engine. Registry, parser, binder, help, output, execution.
Respect.CommandLine.Completion     the completion engine and the shell scripts.
Respect.CommandLine.Process        the optional stdio transport and worker host.
Respect.CommandLine.Typed          optional attributed contracts + build-time source generator + typed application fast path.
Respect.CommandLine.Mcp            optional MCP server generation over stdio (tools and resources).
Respect.CommandLine.Mcp.AspNetCore optional Streamable HTTP MCP transport on ASP.NET Core.
Respect.CommandLine.Analyzers      optional Roslyn analyzer/code fixes for System.CommandLine migration.
Respect.CommandLine.Testing        optional in-process test host and assertions.
Respect.CommandLine.Templates      dotnet new project templates (template package, no runtime code).
tools/Respect.CommandLine.Migration dotnet tool (`respect-migrate`) for System.CommandLine scan reports.
```

Eight library packages multi-target .NET 8 and .NET 10 (the source generator stays netstandard2.0),
keep the optional contract surface separate from the engine, and the Templates package provides the
`dotnet new respect-cli` scaffold. The Analyzers package is a netstandard2.0 build-time analyzer
and code-fix package, and the Migration tool lives under `tools/`, targets `net8.0` with
roll-forward, and is packed as a `dotnet tool` rather than a library. An ordinary application
references `Respect.CommandLine` (which brings in the model transitively); a plugin or shared
contract project can reference only `Respect.CommandLine.Abstractions`. The Typed package ships a
build-time Roslyn generator as an analyzer asset, not a runtime dependency, and references the
engine for its generated host/fast-path helpers.

Each project's public surface is tracked in `PublicAPI.Shipped.txt` and
`PublicAPI.Unshipped.txt`. An analyzer fails the build when the code and baseline differ, keeping
API changes visible in review.

## The pipeline

`CommandLineApplication.RunAsync` is the whole program, and each step is a separate, testable
piece:

```
args ─► expand/text split ─► catalog snapshot ─► route ─► parse ─► bind ─► validate ─► invoke ─► render ─► exit code
```

- **Expand.** `RunAsync` expands bounded `@file` response files (or splits one command-line string
  with `CommandLineTokenizer`) before prescanning standard flags. Response-file diagnostics are
  input errors and fail before help, version, or a handler can hide them.
- **Snapshot.** For a dynamic host, `CommandRegistry` is mutable and thread-safe and
  `CommandCatalog` is an immutable tree taken from it. Routing, parsing, help, and execution work
  only on a snapshot, so registering a plugin mid-run cannot change an invocation already in
  progress. A `StaticCommandLineApplication` has no registry: its one catalog is compiled by the
  builder and used for every run.
- **Route** walks the tree consuming leading non-option tokens (`acme repo sync`), and returns the
  command plus the arguments left over.
- **Parse** is a pure function: `(descriptor, args) → ParseResult`. No I/O, no environment, no
  clock. POSIX bundling, GNU long options and abbreviation, `--`, permutation. Being pure is why
  the same parser drives completion — completing a half-typed line is parsing a line that has not
  been submitted yet.
- **Bind** applies the CLIG precedence chain — command line, then environment variable, then an
  `IConfigurationSource`, then the declared default — and records which one won, so a handler can
  tell an explicit `--jobs 1` from a default of `1`.
- **Validate** runs registered `ICommandValidator` instances on the fully bound invocation before
  invocation. A validator error becomes `RCL1017` (exit `2`) and skips the handler; a warning is
  reported and invocation continues. Recursive options inherited from ancestors are already part of
  the resolved syntax, and a command with `AllowUnmatchedTokens` carries unrecognized tokens in
  `UnparsedTokens`.
- **Invoke** goes through `ICommandInvoker`. `InProcessInvoker` looks the handler up by
  `CommandId`; the optional `Respect.CommandLine.Process` package supplies a stdio invoker that
  speaks the same interface, and nothing above it changes. A static application installs its
  in-process invoker at construction and exposes no API to append another.

Handlers live in `CommandHandlerRegistry`, keyed by `CommandId`, entirely beside the descriptors.
That separation is what lets a descriptor stay serializable — and it means a declared command with
no handler is a diagnostic ([`RCL3001`](diagnostics.md)), not a crash.

## Structured invocation

A host that already has a descriptor or catalog snapshot can bind a JSON object directly through
`StructuredInvocation.Bind` instead of synthesizing argv. The structured converter turns declared
property names into the same internal parser/binder inputs the command line uses, so flags,
positional arguments, allowed values, defaults, conflicts, dependencies, passthrough, and stable
`RCL` diagnostics stay identical; the MCP projection uses the same converter for tool calls.
Arguments own their property names: an injected, global, or inherited option sharing an argument
name does not make the command invalid, while a descriptor declaring both on the command itself
still reports `RCL2001`. Duplicate raw JSON properties follow argv repetition rules, including
`StrictRepeats` for non-repeatable options and accumulation for repeatable ones.
`CommandLineApplication.ExecuteAsync` and `StaticCommandLineApplication.ExecuteAsync` also accept a
command identifier plus a structured object and route through the normal pipeline, returning the
same `OutputEnvelope` as an equivalent argv invocation, including cancelled results and early
secret-registration failures.

## Offline catalog snapshots

`CommandCatalogSnapshot` lets a host serialize a resolved command surface and render help or
completion later without constructing an application or loading handlers. It embeds the visible
descriptor tree in the canonical `CommandModelJson` shape — the same shape as `--help --json` —
beside host help metadata and a snapshot format/model version. It is not a second descriptor or
completion model format.

- `Capture` records a live `CommandLineApplication` catalog (or a sealed
  `StaticCommandLineApplication`), including the effective parser options that carry injected
  standard global options and POSIX mode.
- `Create` builds a snapshot directly from descriptors and `ApplicationOptions` for a host that has
  no application yet, validating the parser's global options with the same option rules as command
  descriptors.
- `Serialize`/`Deserialize`/`TryDeserialize` write and load the JSON. `application.rootCommandId`
  is required. Loading rebuilds an immutable `CommandCatalog` and validates the descriptors and
  global options through the normal validator rules; malformed snapshots and invalid global options
  report `RCL2009`, and invalid descriptors report the usual `RCL2xxx` codes.
- `CreateHelpRequest` resolves a command path or argv tokens against the snapshot and assembles the
  same `HelpRequest` a live application builds, including invocation spelling, aliases, recursive
  options, and hidden handling. A path that routes with errors — including a resolved parent
  followed by an unknown child — throws `ArgumentException`. Existing `HelpModel`,
  `TextHelpRenderer`, and `JsonHelpRenderer` do the rendering.
- Completion uses the rebuilt `Catalog` and the snapshot's effective `Parser` with the existing
  `CompletionRequest.ForLine` / `CompletionEngine` (or `CompletionService` with host providers).
  Structured invocation uses `StructuredInvocation.Bind(snapshot, ...)`, which applies the
  snapshot's effective parser and global options by default; binding `snapshot.Catalog` directly
  requires passing `Parser = snapshot.Parser` in `StructuredInvocationOptions`.

A snapshot stores descriptors only: no handlers, providers, or invoker bindings, and no host-owned
scope, catalog generation, build version, trust mode, or freshness policy. Those compatibility and
security rules stay in the host that stores and selects the snapshot. The completion package's
`CompletionSnapshot` remains a separate completion-only disposable cache with declared build
inputs; `CommandCatalogSnapshot` is the full descriptor surface for passive help, completion, and
structure-aware hosts.

The document shape is fixed around the shared descriptor model:

```json
{
  "formatVersion": 1,
  "modelVersion": 1,
  "application": {
    "name": "acme",
    "summary": "Acme developer tools.",
    "description": null,
    "rootCommandId": "root",
    "parser": {
      "posixlyCorrect": false,
      "allowAbbreviations": true,
      "strictRepeats": false,
      "enableSuggestions": true,
      "maxSuggestions": 3,
      "globalOptions": [{ "name": "help", "short": "h" }]
    }
  },
  "commands": [
    { "id": "acme.build", "name": "build", "summary": "Compile a project." }
  ]
}
```

Each `commands` entry validates against
[`command-descriptor.schema.json`](schema/command-descriptor.schema.json), and `globalOptions`
entries use the schema's option definition. `application.parser` records the effective parser
options; absent parser members take `ParserOptions` defaults, and host metadata is otherwise just
`name`, `summary`, `description`, and the required `rootCommandId`.

Because a snapshot serializes the descriptor projection, dynamically shadowed commands (which a
descriptor cannot represent) are omitted from it; a host that needs collision-qualified passive
behaviour must keep that policy in its host-owned projection or fall back to the live catalog.

## Two ways to nest

Both exist because they answer different questions.

- `Subcommands` **inside a descriptor** is a self-contained tree. It serializes whole, which is
  what an out-of-process or non-.NET command needs.
- `CommandContribution.ParentPath` **in the registry** mounts a command inside a command the
  contributor has never seen. `ParentPath = ["build"]` gives you `acme build wasm` without holding
  `build`'s descriptor, or knowing who declared it. This is a dynamic-host mechanism; a static
  application declares its trees inline and seals them.

## Host hooks

Two extension seams stay outside the command model:

- `HelpOptions.Renderer` receives a `HelpRenderContext` (request, model, output, catalog, root and
  explicit-help flags) and can replace the human-readable page without bypassing routing or the
  machine-readable `--help --json` contract.
- `GlobalOptionParser.Parse` reads the parser's declared global options before the catalog exists,
  using the application parser's own option rules; the original arguments still go to
  `CommandLineApplication.RunAsync`.

## Output

A handler never touches `Console`. It writes prose through `IOutput.WriteLine` and structured data
through `AddData`/`SetData`, and the framework decides where each goes: under `--json`, prose is
redirected to standard error and standard output carries exactly one envelope. A handler that obeys
this is reusable by a GUI shell, which is the reason for the rule.

`ConsoleOutput` is also the single redaction boundary: a per-run `SecretRedactor` (seeded from
`ApplicationOptions.Redaction`, descriptor `Secret` flags and `context.Redaction.AddSecret(...)`)
streams prose writes with bounded lookahead, redacts diagnostics and JSON data/envelopes, and never
splits a secret across chunk boundaries. `DisplayText` supplies grapheme-aware cell width,
truncation and wrapping for help and host renderers; `CommandResult.Data`/`NextCommands` and
`Diagnostic.Remedy`/`NextCommand`/`Details` carry structured continuations, guidance, and
host-defined JSON evidence through text, JSON and the process transport without prose scraping.

Interactive prompts are deliberately outside the command model. A descriptor says what a command
accepts; whether a missing value is asked for, how a confirmation is rendered, and where the answer
travels are host policy. That keeps a descriptor serializable and lets a terminal and a GUI host
share the same command surface while implementing prompting differently.

See [json-output.md](json-output.md) for the envelope, [plugins.md](plugins.md) for the optional
loading boundary, [out-of-process.md](out-of-process.md) for the worker transport,
[completion.md](completion.md) for the completion protocol,
[system-command-line-compatibility.md](system-command-line-compatibility.md) for the feature map,
and [versioning.md](versioning.md) for compatibility promises.
