# System.CommandLine migration tool

For in-IDE diagnostics and safe code fixes alongside this scanner, see
[Roslyn analyzers](analyzers.md) (`Respect.CommandLine.Analyzers`).

`Respect.CommandLine.Migration` is an optional `dotnet tool` that scans C# source files for
System.CommandLine constructs and reports a concrete Respect.CommandLine equivalent for each one.
It is a **guidance scanner**, not a source-rewriting codemod: it never changes files and never needs
the project to restore or build.

Install it globally:

```sh
dotnet tool install --global Respect.CommandLine.Migration
respect-migrate scan .
```

Or run it from a local tool manifest (`dotnet new tool-manifest` then
`dotnet tool install Respect.CommandLine.Migration`).

## Commands and options

```sh
respect-migrate scan [PATH] [--format text|json|markdown]
                          [--output FILE]
                          [--fail-on never|blockers|warnings]
```

| Argument / option | Default | Meaning |
|---|---|---|
| `PATH` | `.` | A directory or a single `.cs` file to scan. |
| `--format FORMAT` | `text` | Report format: `text`, `json`, or `markdown`. |
| `--output FILE` | — | Write the report to `FILE` instead of standard output. Parent directories are not created; an existing regular file is refused unless `--force` is also supplied, and symlink/reparse-point destinations are always refused. |
| `--force` | off | Overwrite an existing regular output file. Writes use a temporary file in the destination directory and an atomic rename; symlinks and directories are still refused. |
| `--fail-on LEVEL` | `never` | Exit `1` when findings at or above this severity exist: `never`, `blockers`, or `warnings`. |
| `--json` | off | Standard Respect envelope. Its `data` is the same report object emitted by `--format json`. |

Examples:

```sh
# Human-readable report
respect-migrate scan src

# Markdown for a migration issue
respect-migrate scan . --format markdown --output migration-report.md

# CI gate that fails on constructs requiring a design change
respect-migrate scan . --format json --fail-on blockers

# Machine envelope with diagnostics and status, via Respect's standard flag
respect-migrate scan . --json
```

`--format json` writes the raw report JSON to standard output. With `--json` (Respect's global
flag), standard output carries the standard Respect output envelope and the same report is in
`data`; prose is written to standard error. When `--output FILE` is used, the file is written in the
selected format and the structured report is still available in the envelope on captured/`--json`
runs.

`--output` never follows a symbolic link or reparse point and never overwrites an existing file
without `--force`. Scanning never writes to source files; the only write the tool can perform is the
explicit report file.

### Exit codes

| Code | Meaning |
|---|---|
| `0` | Scan completed and the `--fail-on` threshold was not reached. |
| `1` | The path could not be scanned/written (`RCL1006` for an invalid/missing path or output refusal, `RCL3002` for an output I/O failure), or the `--fail-on` threshold was reached. |
| `2` | Standard Respect usage error (unknown option, invalid `--format`, etc.). |
| `130` | Cancelled (`RCL3003` diagnostics through the standard Respect cancellation path). |

## What is scanned

For a directory, the scanner walks `.cs` files recursively, skips `bin`, `obj`, `.git`, `.vs`,
`node_modules`, `artifacts`, and `TestResults`, and does not follow reparse-point directories.
Symbolic-link `.cs` files are skipped and listed with a reason in `skippedFiles`. A single file
target must be a `.cs` file; a non-`.cs` or symlink target is rejected with an `RCL1006` diagnostic.
Results are sorted by relative path, line, column, rule id, and construct, so reports are
deterministic across runs and machines. Paths in the report use `/` separators and are relative to
the scanned directory.

Each file is read with a 16 MiB limit; oversized or unreadable files in a directory scan are
skipped and listed in `skippedFiles` rather than aborting the whole scan. Snippets are
whitespace-collapsed and capped at 140 characters. Text and Markdown output sanitize control
characters and line separators from source fragments and paths; Markdown code spans use a fence
longer than any backtick run in the content.

Syntax is parsed with Roslyn's C# parser but no compilation or semantic model is loaded. A file is
scanned only when it has System.CommandLine evidence: a top-level or namespace-scoped
`using System.CommandLine...` directive or a qualified `System.CommandLine...` name. A file with
no such evidence produces no findings, even if it contains similarly named local types such as
`Option` or `Command`. Detection recognises explicit and target-typed creations (`new Option<T>(...)`,
`Option<T> option = new(...)`, collection expressions/initializers, expression-bodied returns),
common member invocations and collection `Add` APIs from System.CommandLine 3.x,
property assignments/object initializers on known System.CommandLine objects, inferred
`ParseResult` variables and `SetAction` lambda parameters, declarations used by handlers, fully
qualified names, and standalone directive-token literals such as `[parse]` or `[env:KEY=VALUE]`.
Prose strings that merely mention a directive are not reported.

Known syntactic limits: global usings declared in another file are not visible, aliases and custom
subclasses are resolved only by their written type names, and target-typed `new(...)` passed as a
generic method argument is inferred only for the known `AddOption`/`AddArgument`/`AddCommand`
shapes. Directives must be standalone string-literal token sequences; interpolated directive values
are reported only when the static text forms a complete directive token.

## Rule map

| Rule | Construct | Severity | Respect direction |
|---|---|---|---|
| `SCL001` | `RootCommand` | Info | `StaticCommandLineApplication.Create(name, version)` or `new CommandLineApplication(registry, options)`; the root is a dispatcher. |
| `SCL002` | `Command` | Info | `CommandBuilder.Create(id, name)` / `.Subcommand(...)`; stable ids and `.Subcommand` or contribution parent paths. |
| `SCL003` | `Option<T>` / `Option`, `Required` | Info | `OptionBuilder` / `OptionDescriptor`; `ValueTypeRef`, `Short`, `Alias`, `Repeatable`, `Recursive`, `Negatable`, `Default`, `AllowedValues`, `.Required()`. |
| `SCL004` | `Argument<T>` / `Argument`, `Required` | Info | `ArgumentBuilder` / `ArgumentDescriptor`; `OfType`, `Required`/`Optional`/`Many`. |
| `SCL005` | `SetAction` / `SetHandler` | Warning | `StaticCommandLineApplicationBuilder.Handler(...)`/`.Command(descriptor, handler)` or `CommandLineApplication.Handlers.Add(...)`; handlers receive `CommandContext`. |
| `SCL005` | `RootCommand.SetAction` / `RootCommand.SetHandler` | Blocker | Respect's root has no action; move the handler to a named command. |
| `SCL006` | `AddCommand`, `Command.Add`, `Subcommands.Add` / `Subcommands = { ... }` | Info | `.Subcommand(...)` or `CommandContribution.ParentPath`. |
| `SCL007` | `AddOption`, `AddArgument`, `Command.Add`, `Options.Add`, `Arguments.Add`, collection initializers | Info | `.Option(...)` / `.Argument(...)` or `.Options(...)` / `.Arguments(...)`. |
| `SCL008` | `AddValidator` / `Validators` | Warning | Host `ICommandValidator` / `.Validator(id, ...)` plus declarative checks; descriptors do not store delegates. |
| `SCL009` | `AcceptOnlyFromAmong` / `FromAmong` | Info | `.AllowedValues(...)`. |
| `SCL010` | `AddCompletions`, `CompletionSources`, `Completions.Add`, `CompletionSources.Add` | Info | `CompletionHint`, `.CompletesFiles()`, `.CompletesDirectories()`, `.CompletesWith(provider)` and `AddCompletion(provider)`. |
| `SCL011` | `GetValue`, `GetRequiredValue`, `GetValueForOption`, `GetValueForArgument` on a `ParseResult` | Warning | `context.Values.GetValue<T>("name")`, `TryGetValue`, `GetValueOrDefault`, `GetValues<T>`. |
| `SCL012` | `Parse`, `Invoke`, `InvokeAsync`, `ParseResult` declarations, inferred `ParseResult` variables and `SetAction` lambda parameters | Warning | `application.RunAsync(args)` or captured `ExecuteAsync(args)`; low-level parser/router APIs remain available for introspection. |
| `SCL013` | `SplitCommandLine` | Info | `CommandLineTokenizer.Tokenize`, `Split`, or `RunAsync(string)`. |
| `SCL014` | `ResponseFileTokenReplacer` creation/assignment | Warning | `ResponseFileExpander` / `ApplicationOptions.ResponseFiles`; arbitrary token replacers must be preprocessed by the host. |
| `SCL015` | `InvocationConfiguration` / `InvocationContext` | Info/Warning | `CommandContext`, `ApplicationOptions`, captured `CommandExecutionResult`; no middleware pipeline. |
| `SCL016` | `CommandLineBuilder` and `Use*` builder methods including `UseDefaults` | Warning | `StaticCommandLineApplication.Create(...)`, `ApplicationOptions`, `AddCompletion(...)`; help/version/JSON/diagnostics are built in. |
| `SCL017` | Directive literals (`[parse]`, `[suggest]`, `[diagram]`, `[env:KEY=VALUE]`), programmatic directive types, `Directives` collections | Blocker | Respect never executes command-line tokens as directives; use `--help --json`, the completion package, or host configuration. |
| `SCL018` | `Recursive` | Info | `OptionBuilder.Recursive()`. |
| `SCL019` | `Arity` / `ArgumentArity` | Info | `Arity`, `WithArity`, `Optional`/`Many`, `TakesMany`/`Repeatable`; respect POSIX/GNU grammar. |
| `SCL020` | `Aliases` / `AddAlias` | Info | `.Alias(...)` / `.Short('x')`. |
| `SCL021` | `DefaultValue` / `DefaultValueFactory` | Info | `.Default(value)` / `.Default<T>(value)`; dynamic defaults belong in host preprocessing. |
| `SCL022` | `TreatUnmatchedTokensAsErrors` / `CaptureRemainingTokens` | Info | `.AllowUnmatchedTokens()`; unmatched tokens go to `context.Values.UnparsedTokens`. |
| `SCL023` | `AllowMultipleArgumentsPerToken` | Info | `.TakesMany(...)` / `.Repeatable()`. |
| `SCL024` | `ParserConfiguration` / `EnablePosixBundling` | Info | `ApplicationOptions.Parser` (`ParserOptions`) / `ApplicationOptions.ResponseFiles`; POSIX/GNU short-option bundling is always accepted. |
| `SCL025` | `CustomParser` | Warning | `IValueConverter` / `ApplicationOptions.Converters` / host preprocessing; descriptors do not store parser delegates. |

## Report shape

Text reports include a summary and one block per finding; markdown reports use headings and bullets;
JSON reports have this stable shape:

```json
{
  "version": 1,
  "target": "src",
  "filesScanned": 12,
  "filesWithFindings": 2,
  "counts": { "blockers": 1, "warnings": 2, "infos": 4 },
  "findings": [
    {
      "rule": "SCL005",
      "construct": "SetAction",
      "severity": "warning",
      "file": "Program.cs",
      "line": 12,
      "column": 5,
      "sclApi": "command.SetAction(parseResult => ...)",
      "respectEquivalent": "StaticCommandLineApplicationBuilder.Handler(...)",
      "note": "..."
    }
  ],
  "skippedFiles": [
    { "file": "generated/Large.cs", "reason": "file exceeds 16 MiB limit" }
  ]
}
```

Source snippets are whitespace-collapsed and capped at 140 characters. Reports can contain source
fragments; treat generated report files as source code. The scanner never transmits or modifies
source.

## Limitations

- Detection is syntactic and name-based; it does not resolve aliases, extension methods,
  generics from other libraries, global usings from another file, or semantic types. Review
  findings rather than applying a blind rewrite, and use the
  [compatibility guide](system-command-line-compatibility.md) for rules with deliberate
  differences.
- The tool reports mappings; it does not rewrite files. Migration remains an explicit code change
  so handler signatures, root/command layout, directives, and validation behavior are reviewed by
  a person.
- A file with no System.CommandLine evidence (top-level/namespace-scoped using or qualified
  `System.CommandLine...` name) has no findings; directive literals are scanned only in files with
  evidence and only when the literal is a standalone directive-token sequence.
- Per-file read errors and oversized/symlink files in a directory scan are listed under
  `skippedFiles`; the CLI still exits `0` unless `--fail-on` finds matching severities. Explicit
  non-`.cs` or symlink targets fail with `RCL1006`.
- The tool targets `net8.0` with roll-forward enabled, so it runs on .NET 8, .NET 9, and .NET 10.
