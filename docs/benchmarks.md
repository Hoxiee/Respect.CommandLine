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

The measurements below are a snapshot from .NET 10.0.13 on a 12-logical-core machine, using
System.CommandLine 3.0.1 and Spectre.Console.Cli 0.57.2. They measure framework work, not a
particular application's I/O.

## In-process

Median of three runs pinned to one core (`taskset -c 11`):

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
warm paths in this harness.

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

Medians of 11 processes after 2 warmups:

| Scenario | Respect.CommandLine | System.CommandLine | Spectre.Console.Cli |
|---|---:|---:|---:|
| Startup + 1 command + invoke | 54.4 ms | 33.1 ms | 75.3 ms |
| Startup + 1000 commands + invoke | 58.2 ms | 36.0 ms | 99.8 ms |
| Startup + 1000 commands + `--help` | 60.3 ms | 61.8 ms | 180.5 ms |

Process startup is dominated by the .NET host and runtime/JIT rather than command parsing. Going
from 1 to 1000 commands adds about 4 ms for Respect and 3 ms for System.CommandLine. Respect's
plain invocation is about 22 ms slower than System.CommandLine in this framework-dependent
deployment, but root help is at parity or slightly faster because System.CommandLine spends more
on that path.

These numbers are ordinary framework-dependent Release apphosts, so the JIT compiles the
framework's startup path in every process.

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

These numbers are a fresh snapshot from a 12-logical-core Arch Linux machine on .NET 10.0.13,
using Release builds at commit `939b813` plus these benchmark projects. Process times vary with
machine load and runtime/JIT behavior; the values in the earlier sections are separate snapshots
and are not compared as if measured in this run.

### In-process

Median of three runs pinned to one core (`taskset -c 0`). Times and allocations are per MCP
operation (per request for the stream cases):

| Scenario | Time / op | Allocations / op |
|---|---:|---:|
| Manifest/describe, 1 tool (cold projection) | 0.036 ms | 37.1 KB |
| Manifest/describe, 1000 tools (cold projection) | 32.4 ms | 24.97 MB |
| Manifest/describe, 1000 tools (warm projection) | 28.7 ms | 20.93 MB |
| In-memory stream, 16 × `tools/list` per run (1000 tools) | 20.6 ms | 25.91 MB |
| In-memory stream, 16 × `tools/call` per run (1000 tools) | 0.046 ms | 26.4 KB |
| Fresh in-memory session, 1 × `tools/list` (1000 tools) | 18.1 ms | 25.91 MB |
| Fresh in-memory session, 1 × `tools/call` (1000 tools) | 0.054 ms | 31.7 KB |

The 1000-tool projection is the dominant in-process cost. A cold manifest/describe takes about
32.4 ms and 25 MB; the cached warm path still takes about 28.7 ms and 21 MB because every call
builds and serializes a fresh JSON object (4.3 MB for 1000 tools). Building the projection itself
accounts for roughly 3.7 ms and 4 MB of the cold/warm difference.

`tools/list` returns 1.66 MB of tool schemas for 1000 commands and regenerates them on every
request, so it costs about 20.6 ms / 25.9 MB per request. `tools/call` touches one command and its
result envelope, costing about 0.046 ms / 26.4 KB; the per-session overhead is only a few
microseconds and a few kilobytes. The roughly 450× gap between list and call is the main remaining
MCP hot-path cost and resides in `Respect.CommandLine.Mcp`'s projection and JSON shaping.

### Cold process startup

Medians of 11 fresh processes after 2 warmups, interleaved between subjects. The first table is the
same 1000-command/1-command shape measured by the process benchmark above, with the MCP child
included:

| Scenario | Respect.CommandLine | System.CommandLine | Respect.CommandLine.Mcp |
|---|---:|---:|---:|
| Startup + 1 command + invoke | 70.4 ms | 34.0 ms | 71.8 ms |
| Startup + 1000 commands + invoke | 75.6 ms | 35.6 ms | 76.7 ms |
| Startup + 1000 commands + `--help` | 76.5 ms | 61.7 ms | 78.1 ms |

Adding the MCP surface costs about 1.1–1.4 ms (2%) to an ordinary cold invocation and about
1.6 ms to root `--help`. The remaining cold-start gap with System.CommandLine on plain invocation is
about 36–40 ms (about 2.1× slower in this run); root help is about 15 ms slower. These are ordinary
framework-dependent apphosts, so first-call JIT and runtime startup dominate the gap.

MCP-specific cold processes (one request followed by end of input, stdout drained):

| MCP cold scenario | Median |
|---|---:|
| Startup + 1000 commands + `mcp describe` | 198.4 ms |
| Startup + 1000 commands + `mcp serve` + `tools/list` | 161.8 ms |
| Startup + 1000 commands + `mcp serve` + `tools/call` | 166.3 ms |

`mcp describe` is about 122 ms slower than a plain Respect+MCP invocation; `mcp serve` plus one
request is about 85–90 ms slower. The in-process work explains only about 32 ms of `mcp describe`
and about 18–21 ms of `tools/list`; the rest is first-call JIT and loading the MCP/protocol path in
a fresh process. `tools/call` has almost no warm work yet costs nearly the same cold process time
as `tools/list`, confirming that cold MCP server startup—not the request itself—is the driver.

No core change was made for these benchmarks. The measured MCP hot spots are inside
`Respect.CommandLine.Mcp`, and the remaining cold gap is spread across first-call JIT/type loading
rather than one low-risk allocation hotspot; a probe of first-invocation telemetry static
initialization accounted for only about 6 ms and changing it would alter listener initialization
semantics.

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
deployment model; it removes most of the per-process JIT cost. A paired run on the same machine as
the single-command scenario above, interleaved between deployments, 15 processes after 3 warmups,
pinned to one core:

| Deployment | Respect.CommandLine | System.CommandLine | Spectre.Console.Cli |
|---|---:|---:|---:|
| Framework-dependent Release | 55.5 ms | 34.4 ms | 78.3 ms |
| ReadyToRun | 32.8 ms | 22.6 ms | 45.7 ms |

ReadyToRun saves Respect about 23 ms (41%) on this path, and narrows the gap with System.CommandLine
from about 21 ms to about 10 ms. The saving is fixed startup work, so it carries over to the
1000-command scenarios; the relative ordering of the frameworks does not change.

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
