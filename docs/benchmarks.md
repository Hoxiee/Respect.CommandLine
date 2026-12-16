# Benchmarks

Three reproducible benchmark suites live in the repository:

- [`benchmarks/Respect.CommandLine.Benchmarks`](../benchmarks/Respect.CommandLine.Benchmarks) measures
  in-process framework work;
- [`benchmarks/Respect.CommandLine.ProcessBenchmarks`](../benchmarks/Respect.CommandLine.ProcessBenchmarks)
  measures real OS process startup;
- [`benchmarks/Respect.CommandLine.McpBenchmarks`](../benchmarks/Respect.CommandLine.McpBenchmarks)
  measures MCP manifest generation, in-memory MCP sessions, and MCP cold process startup.

All three libraries in each comparison build the same command shape. The 1000-command cases declare
`cmd-0` … `cmd-999`; the single-command case declares only `cmd-0`. Each command has `--kind`
(`fast`/`safe`), `--verbose`, and an optional `target` argument. Handlers read the bound values and
discard their output. `cold` constructs the command model and invokes one leaf; `warm` reuses an
already constructed application; `--help` renders root help for 1000 commands.

The measurements below are the 1.1.0 optimization snapshot from .NET 10.0.13 on a 12-logical-core
machine, using System.CommandLine 3.0.1 and Spectre.Console.Cli 0.57.2. They measure framework work,
not a particular application's I/O. The host was shared during this pass; allocation counts are
deterministic, while absolute timings vary with machine load.

## In-process

Median of the benchmark's calibrated runs (shared 12-core host during the 1.1.0 pass):

| Scenario | Respect.CommandLine | System.CommandLine | Spectre.Console.Cli |
|---|---:|---:|---:|
| Cold, 1 command + invoke | 0.014 ms / 8.52 KB | 0.008 ms / 8.68 KB | 0.141 ms / 110.9 KB |
| Cold, 1000 commands + invoke | 2.74 ms / 2.46 MB | 1.50 ms / 2.42 MB | 24.85 ms / 10.49 MB |
| Warm invoke, 1000 commands | 0.007 ms / 2.38 KB | 0.081 ms / 146.1 KB | 28.34 ms / 9.99 MB |
| Root `--help`, 1000 commands | 2.62 ms / 2.01 MB | 2.34 ms / 2.51 MB | 49.84 ms / 21.18 MB |

Compared with the pre-optimization `3dad606` baseline on the same loaded host, cold 1-command
work dropped from 0.017 ms / 8.86 KB to 0.014 ms / 8.52 KB, cold 1000-command work from
3.54 ms / 2.48 MB to 2.74 ms / 2.46 MB, warm invocation from 0.009 ms / 2.71 KB to 0.007 ms /
2.38 KB, and root help allocations stayed at 2.01 MB (time unchanged within noise). Warm
invocation and allocations favor Respect substantially; cold model construction, validation, and
catalog building remain the gap to System.CommandLine.

The cold gap is the price of validating every descriptor and building an immutable, versioned
catalog. In exchange, the same catalog lets `CommandRegistry` add and remove commands at runtime,
resolve handler IDs separately from names, and expose one model to help, completion, and `--json`.
For a static CLI, System.CommandLine has less upfront work; for repeated invocations or a host
that extends its command tree, Respect does not redo that work per run.

Reproduce from the repository root:

```sh
dotnet run --project benchmarks/Respect.CommandLine.Benchmarks -c Release
```

On Linux, pinning the process to a core (`taskset -c <n> ...`) reduces scheduler noise.

## Real process startup

The process benchmark builds three standalone Release apphosts and spawns a fresh OS process for
every sample. Each sample includes the .NET host/runtime, model construction, JIT, one invocation
or root help, and process exit. Stdout and stderr are drained, and the three frameworks are
interleaved between rounds.

Medians of 11 processes after 2 warmups on the shared host:

| Scenario | Respect.CommandLine | System.CommandLine | Spectre.Console.Cli |
|---|---:|---:|---:|
| Startup + 1 command + invoke | 63.7 ms | 35.6 ms | 77.0 ms |
| Startup + 1000 commands + invoke | 67.1 ms | 37.6 ms | 101.3 ms |
| Startup + 1000 commands + `--help` | 78.0 ms | 63.0 ms | 183.0 ms |

Before the 1.1.0 startup work (same runner, 5 processes under lower load) the 1-command and
1000-command invocations were 73.7 ms and 78.6 ms. The lazy telemetry gate, synchronous fast path,
synchronous in-process invoker, and fast root-leaf route removed roughly 10–15 ms of first-call
work on plain invocations; root help was unchanged. Process startup remains dominated by the .NET
host and first-call JIT rather than command parsing, and is about 1.8× System.CommandLine on plain
invocation in an ordinary framework-dependent Release apphost.

These numbers are ordinary framework-dependent Release apphosts, so the JIT compiles the
framework's startup path in every process. See [ReadyToRun and Native AOT](#readytorun-and-native-aot)
for the deployment options that remove that JIT path.

Reproduce from the repository root:

```sh
dotnet run --project benchmarks/Respect.CommandLine.ProcessBenchmarks/Runner -c Release
```

The runner accepts `--iterations N` and `--warmup N` when a narrower sample is useful.

## MCP server

The MCP benchmark builds a 1000-command application (plus a one-command application for the cold
manifest case), adds the MCP surface with `AddMcp()`, and measures the projection, newline-delimited
JSON-RPC sessions over in-memory streams, and fresh MCP processes. Its `Cli.Mcp` child constructs
the same registry as `Cli.Respect` and then calls `AddMcp()`, so plain-invoke comparisons isolate
the MCP package's startup cost. The runner needs no benchmark packages beyond the BCL and the
existing process benchmark projects.

These numbers are from the 1.1.0 optimization pass on the shared 12-logical-core Arch Linux host
with .NET 10.0.13 (`--requests 8`). Allocation counts are deterministic; timings vary with load.
The previous column in the tables is the pre-optimization `3dad606` baseline measured on the same
machine.

### In-process

Times and allocations are per MCP operation (per request for the stream cases):

| Scenario | Time / op (before) | Allocations / op (before) |
|---|---:|---:|
| Manifest/describe, 1 tool (cold projection) | 0.057 ms (0.040 ms) | 27.5 KB (37.1 KB) |
| Manifest/describe, 1000 tools (cold projection) | 26.8 ms (30.6 ms) | 13.58 MB (24.97 MB) |
| Manifest/describe, 1000 tools (warm projection) | 7–20 ms (14.6 ms) | 8.15 MB (20.93 MB) |
| In-memory stream, `tools/list` (per request) | 0.0043 ms (20.3 ms) | 4.1 KB (25.91 MB) |
| In-memory stream, `tools/call` (per request) | 0.014 ms (0.012 ms) | 21.2 KB (26.6 KB) |
| Fresh in-memory session, `tools/list` (1000 tools) | 0.0025 ms (18.5 ms) | 8.9 KB (25.91 MB) |
| Fresh in-memory session, `tools/call` (1000 tools) | 0.028 ms (0.015 ms) | 26.8 KB (31.5 KB) |

The 1000-tool `tools/list` response was the dominant cost: every request rebuilt 1.66 MB of tool
schemas and output schemas. It now serves a precomputed UTF-8 result slice: about **4 µs and 4 KB
per request** (a >99.9% allocation reduction) instead of ~20 ms / 25.9 MB. Fresh sessions pay only
the small JSON-RPC framing. Cold and warm `mcp describe` allocations drop 45% and 61% respectively,
and `tools/call` allocations drop about 20%; `tools/call` timing is within host noise (allocations
and code path are smaller). A one-shot `mcp describe` builds the manifest directly and caches only
when called again; repeated calls parse the cached UTF-8 manifest into a fresh `JsonObject` owned
by the caller.

The projection is still built lazily per catalog snapshot: tool input/output schema bytes,
annotations, and protocol-era shapes are materialized once. Transport writes use segmented UTF-8
frames (`McpResponseWire`) and pooled serialization buffers, so cached result bytes are written in
place rather than copied through strings or rebuilt node trees. The HTTP transport uses the same
raw cached response path for JSON and SSE.

### Cold process startup

The MCP child process pays the same host and first-call JIT cost as the plain CLI plus first-use
MCP/protocol type loading; adding the MCP package to an ordinary cold invocation remains a small
overhead, and `mcp serve` with one request is still dominated by process startup rather than the
request itself. The process table above is the reliable local measure for startup; MCP request
work in-process is now negligible for `tools/list` and `tools/call`. Use the process suite
(`--suite process`) when comparing deployments on a quiet host.

### 1.1.0 optimization notes

- **MCP hot path:** per-projection cached tool metadata and serialized responses, shared output
  schemas per distinct payload schema, direct stored UTF-8 result slices, pooled node/request
  buffers, and a line-buffer reuse reader.
- **CLI cold path:** `RespectDiagnostics` no longer loads `System.Diagnostics.DiagnosticSource` or
  constructs its `ActivitySource`, `Meter`, counter, and histogram when no telemetry assembly is
  loaded; plain invocations take a synchronous fast path (no async state machine) with a
  synchronous in-process invoker and a fast root-leaf route; path formatting for telemetry is
  deferred; the default converter registry is built in one dictionary pass.
- **Source generation vs. runtime model:** Cysharp's ConsoleAppFramework generates the complete
  parse/dispatch body for a fixed lambda or method group, which eliminates the runtime command
  model. Respect already generates reflection-free descriptors, binders, enum maps, and payload
  JSON Schemas from `[Command]` types; a whole-program generated parser would duplicate parser and
  diagnostic semantics and would not cover dynamic catalogs, plugins, help, completion, or MCP.
  The 1.1.0 pass therefore keeps one data-driven model and removes avoidable JIT/allocation work
  instead of forking the parser. A source-generated fast shape for fixed, typed-only hosts remains
  a possible opt-in for future releases.

Reproduce from the repository root:

```sh
# both suites; default 11 process iterations, 2 warmups, 16 stream requests per run
dotnet run --project benchmarks/Respect.CommandLine.McpBenchmarks/Runner -c Release

# suites separately; pin in-process runs to a core on Linux
taskset -c 0 dotnet run --project benchmarks/Respect.CommandLine.McpBenchmarks/Runner -c Release -- --suite inprocess
dotnet run --project benchmarks/Respect.CommandLine.McpBenchmarks/Runner -c Release -- --suite process

# machine-readable summary (use with either suite)
dotnet run --project benchmarks/Respect.CommandLine.McpBenchmarks/Runner -c Release -- --suite inprocess --json
```

The runner accepts `--suite all|inprocess|process`, `--iterations N`, `--warmup N`,
`--requests N` (repeated stream requests per in-process run), and `--json`.

## ReadyToRun and Native AOT

ReadyToRun precompiles the IL at publish time and keeps the ordinary framework-dependent
deployment model; it removes most of the per-process JIT cost. In the 1.1.0 pass on the shared host
(load ~12), paired ReadyToRun invocations of the 1000-command app measured **39.5 ms for Respect
vs 24.7 ms for System.CommandLine**; an earlier quieter snapshot measured 32.8 ms vs 22.6 ms.
ReadyToRun removes most of Respect's JIT work (about 23 ms in that snapshot), but the remaining
gap is framework startup and model/catalog work; absolute values depend heavily on host load.

Native AOT removes host and JIT startup almost entirely. The [`Sample.Aot`](../samples/Sample.Aot)
binary, which has a smaller command shape (`echo hello`, not the benchmark CLI), starts in about
2–3 ms median on the same machine. Native AOT supports static command registration only: runtime
assembly loading and plugins require a JIT runtime.

Publish a framework-dependent app with ReadyToRun for a concrete runtime:

```sh
dotnet publish -c Release -r linux-x64 --self-contained false -p:PublishReadyToRun=true
```

Use the RID of the deployment target (`win-x64`, `osx-arm64`, and so on). For the AOT sample:

```sh
dotnet publish samples/Sample.Aot -c Release -o aot
```

To repeat the paired table, publish each `Cli.*` benchmark project with the ReadyToRun options
above and time the published executable with the same `cmd-0 --kind=fast target` invocation as its
`bin/Release/net10.0` executable, interleaving the two.
