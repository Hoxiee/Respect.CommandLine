# Architecture

One idea, applied without exception: **a command is data.** `CommandDescriptor` is an immutable
record holding a name, options, arguments and help text. It holds no delegate and no `System.Type`,
so it serializes, and nothing about it needs to exist at compile time.

Everything else in the repo is a consequence.

```
Respect.CommandLine.Abstractions   what a plugin references. Model, contracts, builder, diagnostics.
Respect.CommandLine                the engine. Registry, parser, binder, help, output, execution.
Respect.CommandLine.Completion     the completion engine and the shell scripts.
```

Three packages so that the contract can sit still while the engine moves. A plugin references only
the first; it never sees the parser, and cannot be broken by a change to it.

Each project's exact public surface is checked in as `PublicAPI.Shipped.txt`, one line per member,
plus `PublicAPI.Unshipped.txt` for anything added since the last release. An analyzer fails the
build when either drifts from the code, which makes those files the API reference of record: prose
goes stale, they cannot.

## The pipeline

`CommandLineApplication.RunAsync` is the whole program, and each step is a separate, testable
piece:

```
args ─► catalog snapshot ─► route ─► parse ─► bind ─► validate ─► invoke ─► render ─► exit code
```

- **Snapshot.** `CommandRegistry` is mutable and thread-safe; `CommandCatalog` is an immutable tree
  taken from it. Routing, parsing, help and execution work only on a snapshot, so a plugin loading
  mid-run cannot change the tree out from under a command that is already executing.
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
  `CommandId`. This is the seam for out-of-process commands: a future stdio invoker implements the
  same interface, and nothing above it changes.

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

See [json-output.md](json-output.md) for the envelope, [plugins.md](plugins.md) for loading and
unloading, [completion.md](completion.md) for the completion protocol, and
[versioning.md](versioning.md) for what any of this promises.
