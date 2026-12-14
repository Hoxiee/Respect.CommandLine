# Architecture

Respect.CommandLine has a small core for ordinary, statically composed CLIs. Runtime registration
and plugins use the same seams, but are optional. The framework performs no discovery or dynamic
loading; the catalog changes only when application code registers or removes contributions.

The central model is simple: **a command is data.** `CommandDescriptor` is an immutable record
holding a name, options, arguments, help text, and metadata. It holds no delegate and no
`System.Type`, so it can be serialized and inspected without loading executable code.

```
Respect.CommandLine.Abstractions   shared model, contracts, builders, and diagnostics.
Respect.CommandLine                the engine. Registry, parser, binder, help, output, execution.
Respect.CommandLine.Completion     the completion engine and the shell scripts.
Respect.CommandLine.Process        the optional stdio transport and worker host.
```

Four packages keep the optional contract surface separate from the engine. An ordinary application
references `Respect.CommandLine` (which brings in the model transitively); a plugin or shared
contract project can reference only `Respect.CommandLine.Abstractions`.

Each project's public surface is tracked in `PublicAPI.Shipped.txt` and
`PublicAPI.Unshipped.txt`. An analyzer fails the build when the code and baseline differ, keeping
API changes visible in review.

## The pipeline

`CommandLineApplication.RunAsync` is the whole program, and each step is a separate, testable
piece:

```
args ─► catalog snapshot ─► route ─► parse ─► bind ─► validate ─► invoke ─► render ─► exit code
```

- **Snapshot.** `CommandRegistry` is mutable and thread-safe; `CommandCatalog` is an immutable tree
  taken from it. Routing, parsing, help, and execution work only on a snapshot. If an application
  registers a module or plugin mid-run, the invocation already in progress keeps its original tree.
- **Route** walks the tree consuming leading non-option tokens (`acme repo sync`), and returns the
  command plus the arguments left over.
- **Parse** is a pure function: `(descriptor, args) → ParseResult`. No I/O, no environment, no
  clock. POSIX bundling, GNU long options and abbreviation, `--`, permutation. Being pure is why
  the same parser drives completion — completing a half-typed line is parsing a line that has not
  been submitted yet.
- **Bind** applies the CLIG precedence chain — command line, then environment variable, then an
  `IConfigurationSource`, then the declared default — and records which one won, so a handler can
  tell an explicit `--jobs 1` from a default of `1`.
- **Invoke** goes through `ICommandInvoker`. `InProcessInvoker` looks the handler up by
  `CommandId`; the optional `Respect.CommandLine.Process` package supplies a stdio invoker that
  speaks the same interface, and nothing above it changes.

Handlers live in `CommandHandlerRegistry`, keyed by `CommandId`, entirely beside the descriptors.
That separation is what lets a descriptor stay serializable — and it means a declared command with
no handler is a diagnostic ([`RCL3001`](diagnostics.md)), not a crash.

## Two ways to nest

Both exist because they answer different questions.

- `Subcommands` **inside a descriptor** is a self-contained tree. It serializes whole, which is
  what an out-of-process or non-.NET command needs.
- `CommandContribution.ParentPath` **in the registry** mounts a command inside a command the
  contributor has never seen. `ParentPath = ["build"]` gives you `acme build wasm` without holding
  `build`'s descriptor, or knowing who declared it.

## Output

A handler never touches `Console`. It writes prose through `IOutput.WriteLine` and structured data
through `AddData`/`SetData`, and the framework decides where each goes: under `--json`, prose is
redirected to standard error and standard output carries exactly one envelope. A handler that obeys
this is reusable by a GUI shell, which is the reason for the rule.

Interactive prompts are deliberately outside the command model. A descriptor says what a command
accepts; whether a missing value is asked for, how a confirmation is rendered, and where the answer
travels are host policy. That keeps a descriptor serializable and lets a terminal and a GUI host
share the same command surface while implementing prompting differently.

See [json-output.md](json-output.md) for the envelope, [plugins.md](plugins.md) for the optional
loading boundary, [out-of-process.md](out-of-process.md) for the worker transport,
[completion.md](completion.md) for the completion protocol, and
[versioning.md](versioning.md) for compatibility promises.
