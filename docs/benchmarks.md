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

These numbers are ordinary Release apphosts, not ReadyToRun or Native AOT; the latter are a
different deployment and deserve their own measurement.

Reproduce from the repository root:

```sh
dotnet run --project benchmarks/Respect.CommandLine.ProcessBenchmarks/Runner -c Release
```

The runner accepts `--iterations N` and `--warmup N` when a narrower sample is useful.
