# Changelog

Notable changes per release. This project follows [semver](docs/versioning.md) — which here covers
the .NET API, the plugin ABI, the `--json` envelope and the diagnostic codes.

## 1.1.1 - 2027-01-01

### Fixed

- **Unix completion snapshots.** Confined snapshot reads still open non-blocking so a FIFO cannot
  stall completion, then clear `O_NONBLOCK` on the validated regular-file descriptor before
  `FileStream` takes ownership. On .NET 11 a leftover non-blocking flag made the stream sequential,
  so a seek back into the buffered snapshot header failed and `CompletionSnapshot.TryComplete`
  returned false for a just-written snapshot.

## 1.1.0 - 2026-12-17

### Added

- **Structured invocation.** `StructuredInvocation.Bind` converts a JSON object to the same
  parser/binder inputs as argv, preserving flags, negatable flags, repeatable and multi-value
  options, optional-value options (`Arity.ZeroOrOne`, including an empty array for the bare
  option), positional arguments, allowed values, defaults, conflicts, dependencies, passthrough,
  and stable `RCL` diagnostics. An argument may share a name with an injected, global, or
  inherited option; the argument owns the property and binds the value, matching live argv's
  separate namespaces and the MCP projection's reserved-name resolution, while a descriptor that
  declares an option and an argument with the same name itself still reports `RCL2001`. Duplicate
  properties in raw `JsonElement` input follow argv repetition rules: repeatable options
  accumulate, a non-repeatable option last-wins or reports `RCL1011` under `StrictRepeats`, and
  duplicate unknown names are reported once. Repeatable multi-value options check occurrence
  feasibility before splitting values, so every mathematically valid range partitions.
  `CommandLineApplication.ExecuteAsync` and `StaticCommandLineApplication.ExecuteAsync` accept a
  `CommandId` plus structured input and run through the normal pipeline, including redaction and
  host/catalog/route diagnostics on early failures; cancelled preflight or catalog retrieval
  returns the same cancelled result as argv (`RCL3003`, exit 130), and failed early secret
  registration fails closed with `RCL1019` without emitting input-derived diagnostics.
  `StructuredInvocation.Bind(CommandCatalogSnapshot, ...)` applies a snapshot's captured parser
  and global options by default. The MCP tool projection shares the same converter.
- **Diagnostic details.** `Diagnostic.Details` carries optional machine-readable `JsonElement`
  evidence into JSON envelopes and the process transport without defining a schema. Details are
  cloned on assignment, recursively redacted alongside diagnostic text (including deep values and
  duplicate keys), ignored by text rendering, and compared structurally with order-independent
  object equality and hashing. Redaction, equality, hashing, and envelope JSON serialization walk
  deep host-parsed details iteratively rather than failing or overflowing at the descriptor model's
  old depth limit. Process frames retain their 128-level JSON depth bound; details too deep for a
  frame produce a typed transport failure rather than being truncated.
- **Offline catalog snapshots (`CommandCatalogSnapshot`).** Capture a live catalog or create one
  from descriptors and `ApplicationOptions`, serialize it in the canonical descriptor shape with
  format/model versions and required root metadata, and load it later to rebuild an immutable
  `CommandCatalog`. Snapshots validate embedded descriptors and parser global options with the
  normal validator rules, bound hostile command counts before allocation, report malformed or
  invalid snapshots as `RCL2009`, and support passive help (`CreateHelpRequest`), completion, and
  structured invocation without loading handlers. See `docs/architecture.md` and
  `docs/cookbook.md`.
- **Streamable HTTP MCP transport (`Respect.CommandLine.Mcp.AspNetCore`).** An optional ASP.NET
  Core minimal-API package that serves the same MCP catalog, resources, security policy,
  confirmation, audit, progress, and schemas over Streamable HTTP (`POST`/`GET`/`DELETE`):
  JSON or SSE responses, batches, notification `202` handling, modern stateless requests,
  legacy `Mcp-Session-Id` sessions, elicitation over SSE, `notifications/tools/list_changed`
  streams, Host/Origin allowlists, request body limits, authorization hook, and disconnect
  cancellation. The MCP core gained a transport-neutral dispatcher/message parser seam; stdio
  behavior and public API are unchanged. See `docs/mcp-http.md`.
- **Roslyn migration analyzers and code fixes (`Respect.CommandLine.Analyzers`).** An optional
  netstandard2.0 analyzer package with stable `RCLM001`–`RCLM024` diagnostics over semantic
  System.CommandLine symbols (aliases, qualified names, 2.x and 3.x APIs) and compile-safe code
  fixes for `CommandLineParser.SplitCommandLine` and a narrow top-level `RootCommand` program
  shape. Packs analyzer and code-fix assemblies under `analyzers/dotnet/cs` with no runtime
  dependency. See `docs/analyzers.md`.
- **External MCP conformance harness.** `scripts/mcp-conformance/` drives the real sample server
  over stdio with the pinned official TypeScript MCP SDK plus raw modern/legacy JSON-RPC frames,
  covering tools, schemas, resources, security/confirmation, audit, and client config;
  `scripts/mcp-conformance/run.sh --strict` and `.github/workflows/mcp-conformance.yml` run it.
  See `docs/mcp-conformance.md`. The official SDK's error-result schema validation path is now
  covered end to end.
- **MCP benchmarks.** `benchmarks/Respect.CommandLine.McpBenchmarks` measures manifest
  projection, in-process `tools/list`/`tools/call` streams, and cold process startup with and
  without MCP; results and reproduction commands are in `docs/benchmarks.md`.
- **Release and supply-chain automation.** `.github/workflows/release.yml` runs tests, format,
  package verification, tag/version and payload preflight (`scripts/release-preflight.sh`), SBOM
  generation, build provenance attestations, NuGet Trusted Publishing (OIDC), and GitHub release
  upload. `ci.yml` is branch/PR verification only, so tags have one release path. See
  `docs/releasing.md`.
- **Documentation site and cookbook.** A dependency-free static site generator
  (`scripts/build-docs-site.mjs`) renders the Markdown guides into `docs-site/_site`, and
  `docs/cookbook.md` plus `samples/Sample.Cookbook` provide compiled, runnable recipes across
  CLI, typed commands, MCP, testing, observability, plugins, and migration.
- **System.CommandLine migration scanner (`Respect.CommandLine.Migration`).** A `dotnet tool`
  (`respect-migrate scan PATH`) with a syntax-only Roslyn scan of C# projects, 25 stable `SCL`
  rules mapping `RootCommand`, `Command`, `Option<T>`, `Argument<T>`, 3.x collection/`Add` APIs,
  `SetAction`/`SetHandler`, validators, completions, parser calls, directives, `ParserConfiguration`,
  `CustomParser`, property assignments, and builder middleware to concrete Respect equivalents.
  Reports text, JSON, or Markdown with deterministic ordering, relative paths, `--output`
  (refusing overwrite without `--force` and never following symlinks), `--fail-on
  never|blockers|warnings`, and a `skippedFiles` list for symlink/oversized/unreadable files.
  Directives are token-matched (prose is ignored); scan failures use Respect diagnostics `RCL1006`/
  `RCL3002` and cancellation propagates as `RCL3003`. See `docs/migration-tool.md`.
- **NET 8 and .NET 10 multi-targeting.** All library packages now ship `net8.0` and `net10.0`
  assets; the source generator stays `netstandard2.0`. The completion snapshot source generation
  uses the runtime-appropriate `JsonSourceGenerationOptions` shape, and
  `dotnet new respect-cli --Framework net8.0` scaffolds a .NET 8 project.
- **MCP server generation (`Respect.CommandLine.Mcp`).** A new optional package that projects the
  command catalog as a Model Context Protocol server over stdio. `.AddMcp()` on either application
  adds `mcp serve` and `mcp describe` (alias `manifest`). Every visible leaf command becomes a tool
  named by its stable `CommandId`, with an input JSON Schema generated from options/arguments
  (types, bounds, choices, defaults, arity, recursion, hidden/secret handling, passthrough), a
  shared output schema for the Respect result envelope, and annotations derived from `ReadOnly`,
  `Effects`. Tool calls convert JSON arguments into literal command-line
  tokens, preserve binding precedence, and return the standard envelope in `structuredContent`
  with prose, formatted diagnostics, `nextCommands`, redaction, and `isError` on failure. Resources
  expose `respect://commands`, per-command descriptors, and `respect://schema/output`; dynamic
  registry changes are read per request; cancellation notifications cancel in-flight calls;
  concurrent calls are supported. The server is dual-era: stateless MCP 2026-07-28
  (`server/discover`, per-request `_meta`, `resultType`, caching fields) and legacy
  initialization-handshake revisions 2025-11-25, 2025-06-18, 2025-03-26, and 2024-11-05, with
  feature shapes gated per revision. See `docs/mcp.md`.
- **Payload output schemas.** `CommandDescriptor.OutputSchema` stores a JSON Schema for a
  command's structured `data` payload. `CommandBuilder.OutputSchema(string)` accepts JSON text,
  `OutputSchema<T>(JsonTypeInfo<T>)` builds a trim-safe schema through source-generated metadata
  (`JsonSchemaBuilder`), and typed commands can declare `[Command(OutputType = typeof(T))]` to emit
  a schema at build time (camelCase, honoring `[JsonPropertyName]` and `[JsonIgnore]`). MCP embeds
  the schema at `outputSchema.properties.data` for each tool.
- **Progress and dynamic tool catalogs in MCP.** `IProgressReporter`/`CommandContext.Progress`
  plus `CommandExecutionOptions.Progress` let handlers report progress; MCP maps
  `tools/call` `progressToken` updates to `notifications/progress` notifications. Mutable
  `CommandLineApplication` hosts advertise `tools.listChanged` and emit
  `notifications/tools/list_changed` on registry changes. `mcp serve` gained `--read-only`,
  `--allow`, `--deny`, `--confirm`, and `--audit FILE` runtime security flags. `mcp config`
  prints a client configuration snippet for Claude/Cursor (`mcpServers`) or VS Code (`servers`),
  resolving the current executable or an explicit `--command` path.
- **Built-in observability.** `RespectDiagnostics` exposes a `Respect.CommandLine`
  `ActivitySource` (`respect.command` span with command id/path/status/exit code tags) and `Meter`
  (`respect.command.executions` counter and `respect.command.duration` histogram), with no
  listener cost when unused.
- **Project templates (`Respect.CommandLine.Templates`).** `dotnet new respect-cli -n MyCli`
  scaffolds a runnable host with a `greet` command, output schema, standard flags, and `.AddMcp()`.
  Install with `dotnet new install Respect.CommandLine.Templates`.
- **Testing package (`Respect.CommandLine.Testing`).** `CommandTestHost` runs static or dynamic
  applications in-process through captured execution; `CommandResultAssertions` provide
  framework-agnostic `AssertSuccess`/`AssertFailure`/`AssertExitCode`/`AssertDiagnostic`/`AssertNoErrors`
  checks and `CommandAssertionException`.
- **MCP security layer.** `McpSecurityOptions` adds allowlist/denylist tool patterns, read-only
  mode, destructive confirmation with host handlers or MCP client elicitation (legacy `elicitation/create`
  and modern 2026-07-28 `InputRequiredResult` with signed single-use `requestState`), fail-closed
  timeouts, redacted `McpAuditEvent` records, and the built-in `McpJsonLinesAuditSink`. Policies
  apply to listings, resources, and calls; pre-execution audit failures refuse execution with
  `RCL4005`, and policy/confirmation refusals use the `RCL4001`–`RCL4005` diagnostics. See
  `docs/mcp.md#security`.
- **Captured command execution.** `CommandLineApplication.ExecuteAsync` and
  `StaticCommandLineApplication.ExecuteAsync` run the ordinary pipeline in machine-readable mode
  on private writers and return a `CommandExecutionResult` containing the exit code, redacted
  `OutputEnvelope`, and human text. Arguments are literal tokens without response-file expansion;
  the configured standard writers are untouched.
- **`ConsoleOutput` envelope suppression.** An internal seam used by protocol-owning commands such
  as `mcp serve` so the global `--json` cannot append an envelope after a raw standard-output
  stream.
- **CI and release coverage.** A dedicated .NET 8 runtime test job runs the full suite on the
  `net8.0` target; the MCP conformance workflow also runs the Streamable HTTP harness; the pack and
  release verification jobs run `scripts/smoke-install.sh` against only the packed packages with an
  isolated NuGet cache and CLI home.
- **Generated typed application host (`Respect.CommandLine.Typed`).** `[TypedHandler]` names the
  parameterless (or open generic) handler for a `[Command]` type, and `[TypedApplication]` on a
  partial class generates `CreateBuilder()`, `Build()`, and `RunAsync()` over every `[Command]`
  in the compilation. `RunAsync()` resolves a packed compile-time route table, executes simple
  typed invocations through `TypedCommandFastPath` (no catalog, parser, binder, or invoker
  pipeline), and falls back to the complete generated static application before a handler runs for
  help, `--json`, MCP, response files, defaults, environment variables, collections, secrets,
  negation, duplicates, unknown options, and diagnostics. See `docs/benchmarks.md` and
  `docs/getting-started.md`.

### Performance

- **MCP hot path.** Tool metadata, annotations, output schemas, protocol-era tool arrays,
  `tools/list` results, and the manifest are cached as immutable UTF-8 slices per catalog snapshot;
  stdio and HTTP emit cached result bytes directly without rebuilding JSON nodes or strings.
  `McpLineReader`/`McpFrameWriter` reuse buffers and pool serialization memory. In the 1000-tool
  benchmark `tools/list` drops from ~20.3 ms / 25.9 MB per request to **~0.004 ms / 4.1 KB**
  (>99.9% less allocation), warm `mcp describe` allocations drop **61%**, cold describe **45%**,
  and `tools/call` about **20%**. See `docs/benchmarks.md`.
- **CLI cold startup and invocation.** `RespectDiagnostics` defers loading
  `System.Diagnostics.DiagnosticSource` and creating its `ActivitySource`, `Meter`, counter, and
  histogram until telemetry is actually present; plain invocations take a synchronous fast path
  without an async state machine, `InProcessInvoker` completes synchronous handlers without a state
  machine, root leaf routing skips the full router, telemetry path formatting is deferred, and the
  default converter registry is built in one dictionary pass. On the shared benchmark host process
  startup for 1/1000 commands improved from 73.7/78.6 ms to 63.7/67.1 ms (~14%) and in-process cold
  1000-command work from 3.54 ms to 2.74 ms, while keeping the dynamic catalog and all diagnostics.
  ReadyToRun/Native AOT guidance remains in `docs/benchmarks.md`.
- **Generated typed host fast path and cross-framework benchmarks.** The compiled typed host
  routes 1000 commands without constructing the runtime catalog: in-process cold/warm invocation
  measures **0.003 ms / 744 B** per operation against **6.103 ms / 2.50 MB** cold and
  **0.027 ms / 2.34 KB** warm for the dynamic host, and real 1000-command process startup measures
  **27.6 ms** against **66.2 ms** dynamic Respect, **37.0 ms** System.CommandLine, **24.6 ms**
  ConsoleAppFramework 5.8.1, and **100.3 ms** Spectre.Console.Cli on the shared host. The
  benchmark fixtures and comparison rows are reproducible from
  `scripts/generate-typed-bench-fixture.mjs` and `docs/benchmarks.md`.

### Fixed

- **MCP failure results validate against the advertised output schema.** When a command declares
  a payload schema, the tool's `outputSchema` now applies it to `data` only when `status` is
  `Success` via an `if/then` conditional while leaving `properties.data` open for error results
  (`null` or partial diagnostic data). Strict official MCP SDK clients accept both success and
  failure results without rejecting error diagnostics client-side.

## 1.0.0 - 2026-12-15

The first stable release. The public API, plugin ABI, JSON envelope (contract 2) and diagnostic
codes are now covered by the semantic versioning policy in [docs/versioning.md](docs/versioning.md).
The five packages ship from the same 1.0.0 tag and lockstep version line.

### Added

- **Secret-aware descriptors and redaction.** `OptionDescriptor.Secret`, `ArgumentDescriptor.Secret`,
  `ApplicationOptions.Redaction`, `CommandContext.Redaction`, `SecretRedactor` and
  `SecretRedactionSession` redact diagnostics, prose chunks (including secrets split across writes
  or worker frames), JSON data, envelopes and completion-provider contexts. Binding diagnostics for
  malformed secret values mask the raw token. Worker input values stay raw so handlers still work.
- **Structured result and guidance.** `CommandResult.Data`, `CommandResult.NextCommands`,
  `NextCommand`, and `Diagnostic.Remedy`/`NextCommand` flow through text output, JSON envelopes
  (`contractVersion` 2, fixed `nextCommands` key), process result frames and help. Workers carry
  data/next commands and diagnostics; the host applies and redacts them.
- **Descriptor metadata.** Commands expose `Group`, `Order`, `PayloadType`, `Execution` and `Effects`;
  options and arguments expose `Secret` and `Effects`, with builder methods and schema entries. Help
  renders the annotations, orders grouped siblings, and redacts secret defaults; `--help --json`
  carries the fields and completion keeps offering declared names.
- **Typed attributed commands (`Respect.CommandLine.Typed`).** Optional runtime package plus a
  Roslyn incremental generator: attributed partial classes generate a pure `CommandDescriptor`,
  reflection-free `ITypedCommand<T>` binder, enum/`[Value]` mapping, custom `[ValueConverter]`
  instances, `[Completion]`/`[CompletionProvider]` registration, passthrough tokens, and descriptor
  metadata (`Secret`, `Effects`, `Group`/`Order`, `PayloadType`, `ReadOnly`, recursive options).
  Generator diagnostics `RCLT001`–`RCLT009` reject malformed declarations; the generator is packed
  under `analyzers/dotnet/cs` and has no runtime dependency. `samples/Sample.Typed` is published
  with Native AOT in CI.
- **Terminal text primitives.** `DisplayText` measures grapheme-aware cell width (ANSI-aware),
  truncates without splitting clusters, and wraps prose or literal text with boundary preference;
  help layout measures tags and words in cells.
- **Confined completion file I/O.** `ConfinedFile` anchors Linux/macOS directory descriptors and
  Windows directory handles, refuses symlinks/reparse points/FIFOs/devices and lexical path
  escapes, stages atomic writes and deletes without path-based truncation; snapshot read/write/
  invalidation and completion script installation use it. Supported-platform P/Invoke failures and
  unsupported platforms fail closed (reads miss, writes and deletes return false).

### Security hardening

- **Redaction invariants.** The replacement marker is chosen so that inserting it between
  surrounding text cannot recreate another registered secret, streaming redaction refreshes secrets
  added between chunks, JSON object keys are redacted alongside values, diagnostics re-redact on
  read, oversized secrets fail closed with `RCL1019` before a handler runs, and batch seeding avoids
  quadratic snapshot rebuilds.
- **Secret help output.** `--help --json` masks secret option and argument defaults throughout the
  projected command tree, including descendants and shadowed commands.
- **Deep catalog trees.** Mounted contributions that exceed the 32-level depth bound are dropped
  with `RCL2001`, and help serialization failures are caught and emitted as a valid envelope.
- **Completion execution boundaries.** Bash escapes command-kind candidates; zsh refuses file
  patterns containing control characters or parentheses before passing them to `_path_files`;
  descriptor validation, snapshot parsing and protocol output enforce the same shell-safe pattern
  rule. Snapshot headers reject UNC/device paths and invalid environment names.
- **Process boundary validation.** Worker descriptor trees reject nested nulls before catalog
  build; worker diagnostics reject unknown severities, null suggestions and malformed nested next
  commands; non-finite floats are rejected at encode time; oversized timeouts are clamped instead
  of throwing.
- **Response files.** Unix response files open with non-blocking flags and verify the opened
  descriptor is a regular file of bounded size, closing the FIFO-swap race.
- **Typed generator.** Generated hint names are injective; invalid descriptor combinations are
  rejected at compile time; generated binders enforce reference-type nullability.
- **Cancellation envelopes** preserve the resolved command path and identifier.

### Changed

- `OutputEnvelope.CurrentVersion` is `2` because every envelope now always carries `nextCommands`.

## 0.2.0 - 2026-12-15

### Added

- **Closed static application facade (`StaticCommandLineApplication`).** `Create(...)` returns a
  fluent `StaticCommandLineApplicationBuilder` with `Name`/`Version`/`Summary`/`Description`/
  `Services`/`StandardOutput`/`StandardError`/`Configure`, `Command` and `Handler` overloads for
  identifiers, descriptors, delegate handlers, and `ICommandHandler`, and `Build()`. The builder
  validates the whole tree once, rejects invalid descriptors, duplicate identifiers, and name
  conflicts, compiles an immutable catalog, and copies handlers into an application that exposes
  only `Options`, `Catalog`, and `RunAsync` — no registry, provider, handler registry, or invoker
  surface to extend. Changing the builder after `Build()` does not affect an application already
  built. `Respect.CommandLine.Completion` adds `AddCompletion` for the static builder before it
  is sealed.
- **Out-of-process command transport (`Respect.CommandLine.Process`).** `ProcessCommandProvider`
  discovers a worker's descriptors over a versioned line-delimited JSON protocol on stdio,
  `ProcessInvoker` executes `process:<name>` targets, and `CommandWorker` serves descriptors and
  handlers from the worker. Output events stream into the host's `IOutput`, preserving `--json`,
  prose redirection, diagnostics, structured data, and exit codes; built-in bound values cross with
  their types, sources, and occurrence counts. Cancellation kills the worker's process tree; start
  failures, crashes, malformed frames, unsupported custom converter values, and invocations that
  exceed `ProcessInvoker.Timeout` report `RCL3006`. `ProcessCommandProvider.Timeout` bounds a
  describe session and reports `RCL2007` on expiry. The transport runs one worker per invocation
  and does not pool or multiplex yet. See `docs/out-of-process.md` and `samples/Sample.Worker`.
- **Worker-to-host calls.** A running worker handler can call `ProcessHost.CallAsync(method,
  payload, cancellationToken)` to ask the host for work only the host can perform, such as
  rendering an interactive prompt through the host's own surface. The host answers with
  `ProcessInvoker.HostCallHandler`; the call is scoped to the handler, serialized, and failures
  return to the worker as ordinary handler failures. `docs/out-of-process.md` documents the new
  `hostCall`/`hostCallResult` frames and `samples/Sample.Worker` demonstrates the round trip.
- **Host help renderer hook (`HelpOptions.Renderer`).** A host can render the human help page from
  a `HelpRenderContext` containing the resolved request, `HelpModel`, output, options, immutable
  catalog, and root/explicit-help flags. Returning `false` falls back to the built-in text
  renderer; machine-readable help never calls the hook.
- **Pre-routing global option scan (`GlobalOptionParser`).** Reads `ParserOptions.GlobalOptions`
  with the application parser's resolution and value rules before a catalog exists, returning
  parsed options, diagnostics that concern those options, and the remaining original tokens. Hosts
  pass the original arguments on to the application; `GlobalOptionParseResult.Remaining` supports
  early decisions such as lazy composition.
- **Command-line string parsing and bounded response files.** `CommandLineTokenizer.Tokenize` and
  `Split` implement a shell-independent grammar (quotes, backslash escapes, line continuation, no
  variable/glob evaluation) with `RCL1018` diagnostics; `RunAsync(string)` on both application
  facades splits and runs a line. `ResponseFileExpander` and `ApplicationOptions.ResponseFiles`
  expand `@file` arguments by default with strict UTF-8, UTF-8 BOM support, `#` comments at token
  start, cycle detection, depth 8, 1 MiB per file, 4 MiB total, 65,536 arguments, and bounded
  diagnostics (`RCL1015`/`RCL1016`). Expansion happens before standard-flag prescan and parsing,
  stops at `--`, maps tokens back to the `@file` argument index, rejects directories, and does not
  open empty/FIFO files. Input errors fail before help, version, or handlers run.
- **Host command validators.** `ICommandValidator` and `CommandValidationContext` see the resolved
  command, bound values, command path, original raw arguments, and host services after binding and
  before invocation. `StaticCommandLineApplicationBuilder.Validator(...)` and
  `CommandValidatorRegistry` register them; `AddError` reports `RCL1017` and prevents the handler
  from running, `AddWarning` reports and continues, and validator exceptions follow
  `RethrowHandlerExceptions`.
- **Recursive options and unmatched-token passthrough.** `OptionDescriptor.Recursive` /
  `OptionBuilder.Recursive()` makes an option available to all descendants (nearest declaration
  wins), with inherited options listed under `INHERITED OPTIONS` in text help and in
  `--help --json`'s `inheritedOptions`, and offered by completion. `CommandDescriptor.AllowUnmatchedTokens`
  / `CommandBuilder.AllowUnmatchedTokens()` carries unknown option tokens and excess operands in
  `IParsedValues.UnparsedTokens` in source order instead of reporting `RCL1002`/`RCL1007`.
- **Broader built-in scalar types.** Added `char`, `sbyte`, `byte`, `short`, `ushort`, `uint`,
  `ulong`, `float`, `version`, and `timeonly` converters, `ValueTypeRef`/`ValueTypeNames` members,
  typed-default round trips, JSON value descriptions, and process transport codecs; non-finite
  `float`/`double` values are rejected on both sides of the process boundary.
- **System.CommandLine compatibility guide.** Maps System.CommandLine concepts to Respect's model,
  documents covered functionality and hardening, and names deliberate differences such as the
  POSIX/GNU-only option grammar, absence of directives and root-level `SetAction`, and validators
  living outside serializable descriptors.

### Changed

- **Fish completion is no longer a preview.** The generated script is now tested by executing it in
  real fish through `complete -C`, covering candidate insertion, `--name=value` splitting, option
  abbreviation, file and directory completion, error trailers, frontend fallback, and cache-path
  quoting. Fish also validates that a frontend trailer starts with a numeric directive and strips
  carriage returns from frontend replies, matching bash and zsh; `completion fish` no longer emits
  `RCL3005`.
- **PowerShell completion is no longer a preview.** The generated script is now exercised live in
  PowerShell 7 through a real native completion request, covering candidate quoting, directive
  handling, file and directory completion, error trailers, frontend fallback, and cache paths.
  The script now keeps command text up to the cursor from the root AST (preserving trailing
  spaces), splits empty and trailing-separator paths safely, keeps directories descendable under a
  file pattern, accepts Windows backslashes in plain candidates, quotes `@`-splatting and `--%`
  tokens, and strips CR from live replies. Program and frontend names reject trailing-newline
  anchor bypasses, and reserved shell builtins match case-insensitively.
  `completion powershell` no longer emits `RCL3005`, and `CompletionScripts.PreviewShells` is empty.

### Fixed

- **Hardened parsing, binding, and terminal output.** Null or malformed descriptor entries are
  reported as diagnostics instead of throwing out of validation, registration rolls back
  all-or-nothing when a `CatalogChanged` listener throws, and syntax caching is race-free.
  `ValueBinder` catches environment, configuration, and converter exceptions as the new `RCL1014`
  diagnostic instead of escaping `RunAsync`; required and dependent options no longer accept a
  bare optional-value option, and an invalid value reports only its conversion/source diagnostic
  rather than a duplicate missing-required error. Non-finite `double` values are rejected and an
  offset-less `DateTimeOffset` is bound as UTC. Descriptors also reject an option and argument
  sharing a name, since bound values are resolved by name. Routing and parsing agree on variadic
  option values; late `--json`/`--no-color`/`--help`/`--version` flags after a value consumed `--`
  are adopted from the real parse before any diagnostic is printed, and cancellation preserves the
  adopted machine output and recorded diagnostics. Diagnostics, help/usage/version text, and
  completion protocol fields escape or fold control characters and U+2028/U+2029, and a broken
  output pipe marks the run failed without throwing.
- **Hardened completion and out-of-process boundaries.** Completion installs are atomic and leave
  no temporary sibling; cache paths reject Unicode smart quotes and control characters, and snapshot reads
  normalize paths, reject symlinks, bind header and body with SHA-256, recheck inputs and body
  limits after opening/reading, and cap JSON nodes/depth. Invalidation no longer truncates through a
  potentially swapped path. Oversized completion lines return the error trailer without loading the
  catalog. Process frames require protocol and type fields, enforce the 1 MiB limit identically on
  both sides, truncate bounded error/ID text, split large output events safely, validate bound
  values and diagnostics, and bound worker shutdown. Async frame writes are atomic across
  cancellation; a cancelled host-call waits for and drains its reply so the shared stream stays in
  sync; host-call replies are written asynchronously under the invocation timeout; worker templates
  preserve Windows credentials. `ProcessHost` closes late host-call channels with
  `InvalidOperationException`, cancels in-flight host handlers on timeout, and rejects missing
  descriptor arrays.

### Documentation

- **Cold-start deployment guidance covers ReadyToRun and Native AOT.** The benchmark docs and README
  now report paired framework-dependent and ReadyToRun startup measurements and explain when to use
  ReadyToRun versus Native AOT for latency-sensitive CLIs.
- **System.CommandLine compatibility guide.** New `docs/system-command-line-compatibility.md`
  covers the concept map, supported behavior, safety differences, and deliberate grammar/model
  differences; README, getting-started, help, diagnostics, architecture, completion, and schema
  docs describe the new options and diagnostics.

## 0.1.0 - 2026-12-14

The first non-preview release. Everything here came out of the first host built against
0.1.0-preview.1 by somebody who had not written the framework. Each entry replaces something that host had to hand-roll.

### Fixed

- **Completion install notes and cache paths stay shell-native on Windows.** The post-install note
  keeps forward slashes for zsh and PowerShell instead of borrowing the host's directory separator,
  and a fish cache path is quoted with the doubled backslashes fish actually unescapes. The
  bash-process suite reports skipped rather than failed on Windows, where POSIX file modes are not
  available.
- **A stale concurrent snapshot writer no longer deletes the published snapshot.** When another
  writer invalidated the catalog while a snapshot was being staged, the losing writer's rejection
  deleted the file the winning writer had just moved into place. A stale catalog is now refused
  without touching the path; a genuine catalog or input-state failure still clears it.
- **The cached-completion writer cannot publish an old catalog under a new header.** `TryWriteAsync`
  resets the registry and providers after capturing the inputs, so an edit made after the host's
  first catalog build is visible instead of being masked by the registry cache. The same release
  makes a snapshot inside a declared directory stop invalidating itself, handles negative
  `maxItems` as unlimited, rejects corrupt descriptors anywhere in the body, and cannot block on a
  FIFO at the snapshot path. Generated `--cache` paths survive `%COMMAND%`/`%FUNCTION%` literally;
  zsh builtins are refused as frontends; a dangling symlink in a declared directory no longer
  disables writes. The preview.1 `AddCompletion` overload is retained for binary compatibility.
- **A command line made only of valid global options is help, not an empty usage error.** `app
  --json` used to exit 2 with an envelope carrying no diagnostic; `app --` printed a usage block
  with no explanation. Both now follow the bare-invocation rule, while an unknown command or an
  invalid option still produces a usage error with its diagnostic.
- **Cancellation during catalog construction keeps the `--json` envelope.** A provider that
  honoured its token before the application had created its output left stdout empty and wrote
  prose to stderr; the fallback now resolves machine mode and `--no-color`, reports the host's
  initial diagnostics, and emits the cancelled envelope.
- **A non-repeatable value option binds its last occurrence, and an occurrence below its declared
  minimum is rejected.** `--output a --output b` used to bind `a`; `TakesMany(..., minimum: 2)`
  accepted one value in every spelling. Both rules now match the descriptor and `ParsedOption.Last`.
- **A late invoker can be removed, and the invoker chain is synchronized.** `AddInvoker` returns a
  registration token and takes the same lock its reader uses, so a plugin transport can be unloaded
  and concurrent loads cannot lose an append.
- **Provider invalidation and retry are real.** A provider result that completes after `Invalidate`
  no longer repopulates the cache; a transient provider failure is not frozen into the catalog
  snapshot, and a malformed contribution with a null descriptor or parent segment is reported as
  data instead of throwing out of the catalog.
- **Completion keeps the literal option head for directive-produced candidates.** Short bundles such
  as `-osrc` and abbreviated `--form=js` no longer complete against the whole token; bash also stops
  expanding glob metacharacters in candidates and handles an opening quote. PowerShell path
  completion keeps the directory component and quotes metacharacters.
- **The standard-option and help spellings agree with the parser.** A shadowed `-h` and generated
  `--no-*` no longer appear in help as though they reached the framework option; the documented
  ownership boundary now matches the validator's command-level reservation.
- **`CommandId` reads its property-name form, `CommandContribution` has documented AOT metadata,
  and the help option overloads no longer make `Render(model, null)` ambiguous.**

- **A mistyped root command is reported once, not twice.** The router saw `buld` and reported
  `RCL1001` with the catalog's suggestions; the parser then saw the same token and reported the
  same mistake again with its own wording. The application now keeps the router's diagnostic —
  the one that walked the tree — and drops the parser's restatement when both name the same
  target, so text output carries one line and `--json` carries one diagnostic. The parser itself
  is unchanged, and the existing rule that `--version buld` still reports the miss is intact.
- **A positional operand's `AllowedValues` is validated like an option's.** Only options had their
  closed set checked for duplicates, so `Argument(...).AllowedValues("x", "x")` — or two entries
  differing only in case — passed validation in silence while the same mistake on an option was an
  error. The operand now gets the identical duplicate check, and its default is verified against the
  set by the same case-insensitive membership.
- **Framework standard options now have explicit ownership.** Turning off
  `InjectStandardOptions` fully disables the hidden `--help`, `--version`, `--json`, and
  `--no-color` behavior, and a host global option owning one of those spellings — by canonical
  name, alias, short form, generated negation, or a command-local declaration for `json` and
  `no-color` — keeps its own meaning instead of also triggering framework output. `help` and
  `version` remain reserved at the command level.
- **The sample plugin loader now really unloads collectible contexts.** It retains and disposes
  the handler-resolver registration, loads the requested file even when it was renamed, and
  reports provider-constructor failures as diagnostics while rolling back partial registrations.
- **CI runs on the repository's actual default branch.** Push and pull-request triggers now target
  `master`, and the test job rejects a run that accidentally discovers no tests.

- **Deprecation warnings for the commands a route walked through are no longer lost.** The router
  collected an `RCL3004` warning for every deprecated command on the path, but the application
  reported route diagnostics only when nothing resolved — so `app old-cmd sub` ran without a word
  about `old-cmd`. The router is now the single source of the warning and covers both spellings of
  the contract (`Visibility`, or a bare `DeprecationMessage`), and the application reports the
  route's warnings on every resolved path, `--help` included. A command both deprecated and
  carrying a message used to warn twice; it now warns once.
- **`--version` no longer swallows an unknown-command diagnostic.** `acme --version buld` printed
  the version, exited 0, and quietly dropped the `RCL1001` the router had produced for `buld`. The
  diagnostic is now reported alongside the version — stderr in text mode, the envelope under
  `--json` — while the exit stays 0, since the version request itself was granted.
- **A descriptor nested absurdly deep is refused at validation, not partially placed.**
  `DescriptorValidator` walked subcommands with no depth bound, so a hand-built cyclic tree
  overflowed the stack before the catalog builder's own limit was ever reached. Validation now
  stops at 32 deep — the same bound the builder enforces — with `RCL2001` naming the offending
  path. A tree deeper than 32 used to be half-placed (first 32 levels kept, the rest dropped);
  it is now refused outright, at `Register()` or as a dropped provider contribution.
- **Routing and parsing can no longer disagree about which token is a value.** Three places asked
  "does this option take the next argument" — the router, the completion engine, and the parser —
  against three tables built by different code. They diverged wherever `CommandSyntax` drops an
  option the parser will not honour: a global `--output/-o` shadowed by a command's own `--output`
  kept its `-o` in the router's table alone, so `app run -o build` ate the `build` subcommand as a
  value and reported an unknown command; an ambiguous abbreviation such as `--no`, matching both
  `--nodes` and `--no-color`, did the same. Routing now asks `CommandSyntax.PendingValueOption`,
  the one resolved table the parse reads, once per command level. `OptionScan` is gone, and the
  completion engine's private copy with it.
- **A command tree is bounded by how many commands it declares, not only by how deep it nests.**
  The 32-level depth bound does not bound the work: a descriptor is a value, so a graph sharing one
  subtree between branches describes a command for every path through it, and forty-odd objects can
  describe seven million commands nested no deeper than fourteen. Validating one such tree took
  seconds and grew threefold per level. Validation and the catalog now stop at 10,000 commands and
  report `RCL2008` — per tree at validation, once for the total across every source in the catalog,
  where the commands that fit are still placed.
- **A plugin whose provider throws costs its own commands and nothing else.** `CommandRegistry`
  called `ICommandProvider.GetCommandsAsync` unguarded, so one exception took down every command,
  `--version` included. It is now reported as `RCL2007` against that source alone, and the provider
  is asked again on the next catalog build rather than struck off for the life of the process. A
  host no longer needs a decorator around every provider it did not write.
- **A command that lost a name collision can be found.** It was dispatchable as `source:name` and
  absent from all three places a user looks: `--help`, `--help --json`, and completion. Help now
  lists it with `[shadowed]`, the JSON document carries a `shadowed` array, and completion offers
  the qualified name with `(shadowed)` in the description. Flat rather than nested at its position,
  because the collision is exactly what a descriptor cannot represent.
- **A mistyped subcommand is told it mistyped a subcommand.** `app buld` under a command that takes
  subcommands and no operands reported `RCL1007` too many operands, which names neither the problem
  nor a fix. It is now `RCL1001` with the did-you-mean list, the same as at the root.
- **`completion complete --json` always emits every documented key.** `filePattern` and `command`
  were dropped when empty, so a consumer had to branch on presence where the docs promised a value.
  They are now `null` and `[]` respectively.
- **A completion provider is told what else is on the line.** `CompletionContext` now carries
  `Values` — every option and operand already typed, as text — with `GetOption` and `GetArgument`
  to read them. Without it, `mods enable --category performance so`<kbd>Tab</kbd> could only offer
  the whole catalogue, because the provider could not see `--category`. Additive:
  `ICompletionProvider` is unchanged, and a provider that ignores the new member behaves as before.
- **An attached value asks about the value.** `--branch=ma` and `-bma` handed a provider the whole
  token as the word, so filtering a catalogue by it matched nothing, and the candidates came back
  spelled as bare values. `Word` is now `ma`, and `CompletionResult.PendingPrefix` carries what a
  candidate must be prefixed with (`--branch=`, `-b`) to be insertable.

### Added

- **Cached completion frontend.** `CompletionSnapshot` writes a completion-only projection plus
  the host inputs it depends on; a small executable can answer a static line without starting the
  host, and `completion bash|zsh --frontend NAME [--cache PATH]` installs a script that tries it
  first. The frontend re-checks the recorded inputs — host binary, entry assembly, declared files,
  directories and environment variables — before reading the catalog, so a changed module or
  profile is a miss rather than a stale suggestion. Any provider request, app mismatch, corrupt
  file or invalid trailer falls back to the live host, and `TryWriteAsync` reads the candidate
  limit from `AddCompletion` and clears a snapshot it can no longer trust. The preview.1
  three-argument `AddCompletion` overload remains and forwards, so an already-compiled host keeps
  loading; the `maxItems` overload is additive. See `docs/completion-cache.md`.
- **`ApplicationOptions.StandardOptions`** selects which of `--help`, `--version`, `--json`, and
  `--no-color` are injected. `All` is the default, so existing hosts are unchanged. A host that
  already owns one of the spellings sets, for example, `Help | Version`; the unselected spelling is
  then an ordinary unknown option with the parser's diagnostic and suggestions, not a framework
  behaviour that fires anyway. `InjectStandardOptions = false` remains the legacy off switch and
  forces `None` regardless of the selection.
- **`CompletionService.MaxItems`**, and the matching optional `maxItems` parameter on
  `AddCompletion`, bound how many candidates one answer may carry. The default is 1000; `0` or a
  negative value means unlimited. A provider is host code and can return a catalogue of anything,
  and the shell cannot say that half the menu was dropped, so the service truncates the finished
  result — after provider items are requalified — at one layer rather than leaving each script to
  guess.
- **The release pack is now a checked gate.** `scripts/verify-pack.sh` packs the solution into a
  temporary directory and fails if a package or symbol package is missing, if a nupkg lacks the
  README it already ships, or if a nuspec references a project that was not packed. The completion
  package now declares its direct `Respect.CommandLine.Abstractions` dependency in the nuspec
  rather than relying on it arriving transitively through the engine. CI runs the script before
  producing the release artifacts, and also parses the zsh completion script (both the embedded
  template and a generated script) with `zsh -n`.
- **The command descriptor has a published JSON Schema.** `docs/schema/command-descriptor.schema.json`
  describes the exact `CommandModelJson` / `--help --json` shape, so a non-.NET host can read or
  declare commands without guessing at camel-casing, enum spellings, or which members are
  output-only. The schema is tested against a fully populated serialized descriptor; runtime
  validation remains `DescriptorValidator`'s job.
- **`ApplicationOptions.Help` — colour and section hiding for printed help.** Terminal help was a
  single uncoloured block with every reference section always present, so a host whose `--help` a
  person actually reads had a wall of text with no way to trim or highlight it. A host now sets
  `Help = HelpOptions.Compact` to drop the sections read mid-task least often (`EXIT STATUS`,
  `ENVIRONMENT`, `SEE ALSO`), names its own set in `HiddenSections` by stable `HelpSectionId`, and
  gets colour by default wherever the terminal supports it — following the same decision as the
  rest of the program (`NO_COLOR`, `--no-color`, a redirected stream, `TERM=dumb` each turn it
  off), overridable with `HelpColorMode.Always`/`Never`. `HelpTheme` carries the palette; the
  default styles headings, option short forms, and terms only. Colour is additive: `HelpTheme.None`
  — and `--help --json`, which is unchanged — render byte-for-byte what they always did, and the
  layout math runs on the uncoloured token widths so an escape sequence never shifts an alignment.
  `TextHelpRenderer.Render` gains a `TextHelpOptions` overload for a host that renders a `HelpModel`
  itself.
- **`HelpOptions.HeadingsEndWithColon`** (and its `TextHelpOptions` counterpart). Whether a heading
  reads `USAGE:` or `USAGE` is a house-style choice, not the framework's to make; it defaults to no
  colon and a host that prefers the colon sets it once. The colon sits on the heading's own line, so
  it shifts no column the layout measured and is independent of colour.
- **`ConsoleOutput.Format(Diagnostic, bool color)`.** The additive colour-aware twin of the existing
  `Format(Diagnostic)`: it wraps the severity word in ANSI (`error` red, `warning` yellow) and is
  byte-for-byte the uncoloured form when `color` is `false`. The shipped `Format(Diagnostic)`
  signature is unchanged.
- **`PluginContractAttribute`.** A plugin writes `[assembly: PluginContract(ContractVersion.Current)]`
  once and any host can check compatibility from metadata, before touching a type. Hosts were
  inventing a convention each — usually a static member per provider type, which meant loading the
  types to find out they were unwanted.
- **`ApplicationOptions.InitialDiagnostics`.** Somewhere to put what the host's own setup found —
  plugin discovery, a configuration file — so it is rendered by the run: same terminal rules, same
  colour decision, and inside the `--json` envelope instead of as a line of prose in front of it.
- **`ApplicationOptions.FailOnCatalogErrors`** and **`ExitCodes.ConfigurationError`** (`78`). Off by
  default, because a conflict between two plugins is not a reason to refuse a command line that
  touches neither. A host that composes its commands from code it controls turns it on and gets `78`
  before anything is routed. `ConflictPolicy.Fail` previously set `CommandCatalog.HasErrors` and
  nothing consulted it, so a host wanting it to mean *refuse to run* built a second catalog by hand
  — which asked every provider for its commands a second time.
- **`CommandContext.DescribeValues()`.** Every bound value with the source it came from, as a
  `JsonNode`, for `data`. An explicit `--jobs 8` and a default of `8` are the same number otherwise,
  and every handler that wanted this was writing it again — the sample's own version formatted a
  `DateTimeOffset` in the ambient culture.
- **`HelpRequest.Shadowed` and `ShadowedCommand`**, with `Within(catalog)` and `Within(command)`:
  the collisions a descriptor cannot hold, carried beside it.
- **`CompletesWith(providerName)`** on `OptionBuilder` and `ArgumentBuilder` — the custom
  counterpart of `CompletesFiles`, shorthand for building the `CompletionHint` by hand.
- **`Default<T>(value)`** on `OptionBuilder` and `ArgumentBuilder`. Defaults live in the descriptor
  as text so they can be serialized, which left the author formatting them: `.Default(3.5)` now
  means 3.5 on a machine that writes a comma, and `true` rather than `True`.
- `CommandModelJson.CompletionContextTypeInfo` and `CompletionItemListTypeInfo`: a completion
  question and its answer now serialize through the same AOT-safe path a descriptor does, which is
  what an out-of-process provider needs.

### Changed

- **Printed help now opens with a `USAGE` block instead of `NAME` + `SYNOPSIS`.** The separate
  `NAME` line is gone and `SYNOPSIS` is renamed `USAGE`, so terminal help leads with the shape of a
  valid invocation and `DESCRIPTION` follows it — the arrangement most hand-written CLIs use. The
  usage notation changed with it: optional options collapse into `[OPTIONS]` (uppercased), required
  options are enumerated preferring their short form, and every operand and option value is wrapped
  in angle brackets (`-c <FILE> <SOURCE> <FILES>...`); a subcommand group is one line ending in
  `<COMMAND>`. Angle brackets are a usage-line convention only — the `OPTIONS` section keeps the
  bare metavar. A command that carried only a short summary no longer shows it as a standalone line
  in text help (it remains in `--help --json`). `HelpSectionId.Name` is removed and
  `HelpSectionId.Synopsis` renamed to `HelpSectionId.Usage`.
- **A usage error prints the `USAGE` block, not a git-style `Usage:`/`   or:` reminder.** The same
  block the help shows is emitted on standard error, set off by a blank line and coloured through
  the host's `ApplicationOptions.Help` policy, followed by the `Try '… --help'` pointer. The
  diagnostic line itself is now coloured — the severity word red for `error`, yellow for `warning`,
  the code and message left plain — wherever the destination can show colour.
- **`CommandSyntax.PendingValueOption` is public.** The answer to "does this option token leave the
  next argument to be its value" is a fact about a resolved option table, and routing, completion
  and parsing all need it. Public so that a host writing its own completion or line editor asks the
  same question the parser will, rather than reimplementing the fourth copy.
- **`RCL2008`** joins the registration codes: a command tree larger than the engine will walk.
- **`Replace` now says who stood in for whom.** A contribution flagged
  `CommandContribution.Replace` used to take the existing command's slot in silence — the
  ordering was kept, but a host diagnosing why a command changed behaviour had nowhere to learn
  who had overridden whom. The catalog now records an informational `RCL2002` naming the
  command, the source that contributed it and the source that replaced it. Informational, not
  an error: replacing is what the contribution asked for.

- **A closed set (`AllowedValues`) matches without regard to case and binds the declared spelling.**
  `--mode Careful` against `AllowedValues("careful", "fast")` was rejected with a did-you-mean
  pointing at `careful`; it now binds `careful`. Matching is `OrdinalIgnoreCase` at bind time and in
  completion, and the value handed to the converter and the handler is always the spelling the
  author wrote down — so a case-sensitive converter behind the set can no longer reject a value the
  set just accepted, and a value typed in the wrong case completes to the form that will parse. Two
  entries differing only in case are now the same duplicate-`AllowedValues` error, and a default is
  checked against the set the same way.
- **Declaring both `AllowedValues` and a completion hint is now a warning (`RCL2001`).** A closed set
  is authoritative for completion, so the hint could never be consulted — it was dead, and silently
  so. `DescriptorValidator` now says as much for an option or an operand, at registration rather
  than by its absence at the prompt.

### Performance

- **Descriptor validation is cached and repeated catalog work is reused.** Validation is skipped
  for an unchanged descriptor, changed catalogs reuse untouched nodes, and qualified/id lookups
  are lazy; parser, binder, application, help and completion snapshot paths allocate less.
  Snapshot reads stream with eager validation and a fast root-listing path. The new `benchmarks/`
  suites compare in-process work and real process startup against System.CommandLine and
  Spectre.Console.Cli; methodology and results are in [docs/benchmarks.md](docs/benchmarks.md)
  and the README.

### Documentation

- **[docs/diagnostics.md](docs/diagnostics.md)** is new: every `RCL` code, the severities it is
  emitted at, and what to do about it. `ConflictPolicy` was previously described nowhere.
- **The main documentation now starts with a conventional, statically composed CLI.** The README
  and new [getting-started guide](docs/getting-started.md) cover installation, handlers,
  validation, configuration, JSON output, and optional completion before introducing runtime
  extensibility.
- **Plugin loading is documented as an explicit host choice.** The plugin and security guides now
  separate contract validation from trust, state that no assembly scanning or loader ships in the
  framework, and describe how a host protects built-in commands from untrusted contributions.

## 0.1.0-preview.1

First release. Everything is new, so rather than list it: what works, and what does not yet.

### Works

- **Commands as data.** `CommandDescriptor` and friends are immutable records with no delegates and
  no `System.Type`, and round-trip through JSON.
- **Runtime registration.** Commands arrive as plugins load, including a plugin mounting a
  subcommand inside a command it has never seen (`ParentPath`). Unloading takes them away again and
  frees the assembly. Proven end to end in `Integration.Tests`, not just in a sample.
- **POSIX and GNU parsing.** Short-option bundling, `--name=value`, unambiguous abbreviation, `--`,
  permutation, `POSIXLY_CORRECT`. Kept honest by a data-driven conformance table.
- **Value binding** with the CLIG precedence chain — command line, environment, configuration
  source, declared default — and `WasSpecified` so a handler can tell a default from a choice.
- **Help** as a model with text and JSON renderers; `--help --json` emits the whole descriptor tree.
- **`--json` output.** One document on standard output, prose on standard error, errors in the
  envelope too. Contract version 1.
- **Shell completion** for bash, zsh, fish and PowerShell, driven by the same parser, with custom
  providers for values only the host knows.
- **Native AOT and trimming**, with a published sample as the guard.
- 686 tests. 0 warnings.

### Not yet

- **Out-of-process commands.** The seam exists — `ICommandInvoker`, and a descriptor that
  serializes — but no transport ships. This is the reason the model is shaped as it is, so it is
  the next thing.
- **`docs/schema/command-descriptor.schema.json`.** Until it exists, declaring a command from
  outside .NET means reading the model.
- **fish and PowerShell completion are preview.** Generated by the same engine as the other two and
  never run against the actual shell; using one prints `RCL3005`.
