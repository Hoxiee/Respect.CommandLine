# Benchmarks

Two reproducible benchmark suites live in the repository:

- [`benchmarks/Respect.CommandLine.Benchmarks`](../benchmarks/Respect.CommandLine.Benchmarks) measures
  in-process framework work;
- [`benchmarks/Respect.CommandLine.ProcessBenchmarks`](../benchmarks/Respect.CommandLine.ProcessBenchmarks)
  measures real OS process startup.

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
