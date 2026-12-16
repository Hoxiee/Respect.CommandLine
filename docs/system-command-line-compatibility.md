# System.CommandLine compatibility

Respect.CommandLine covers the ordinary-day-to-day surface of a System.CommandLine CLI, with a
declarative data model and stronger bounded input handling. It is not a source-compatible shim:
there is no `using System.CommandLine` replacement namespace, and handlers read `IParsedValues`
instead of a generated binder. This page maps the concepts, lists what is covered, and states the
deliberate differences so a migration has no hidden surprises.

## Automated migration scanning and in-IDE guidance

`Respect.CommandLine.Analyzers` is an optional Roslyn analyzer and code-fix package for projects
that still compile System.CommandLine code. It reports `RCLM001`–`RCLM024` with semantic
detection and offers compile-safe fixes for `CommandLineParser.SplitCommandLine` and the supported
simple top-level `RootCommand` program shape. See [Roslyn analyzers](analyzers.md) for the exact
rule map, supported fixes, and limitations.

For an existing project, install the optional scanner tool and generate a mapping report before
editing code:

```sh
dotnet tool install --global Respect.CommandLine.Migration
respect-migrate scan . --format markdown --output migration-report.md
```

The scanner reports every detected `RootCommand`, `Command`, `Option<T>`, `Argument<T>`,
`SetAction`/`SetHandler`, validator, completion hook, parser call, directive, and builder
middleware with its file/line and Respect equivalent. It never rewrites files. Use
`--fail-on blockers` in CI to track constructs that need a design decision (`RootCommand.SetAction`
and token directives). See [Migration tool](migration-tool.md) for the full rule map and options.

## Concept map

| System.CommandLine | Respect.CommandLine |
|---|---|
| `RootCommand` / `Command` | `CommandDescriptor`, built with `CommandBuilder` or added to a registry; `StaticCommandLineApplication.Create(name, version)` carries the program identity. |
| `Option<T>` / `Option` | `OptionDescriptor` + `ValueTypeRef` (`Takes(ValueTypeRef.Int32)`, `Short`, `Alias`, `Repeatable`, `Negatable`, `Recursive`). |
| `Argument<T>` | `ArgumentDescriptor` + `ValueTypeRef` (`Argument("project", a => a.Required().OfType(ValueTypeRef.Path))`). |
| `SetAction` / `SetHandler` | `StaticCommandLineApplicationBuilder.Handler` / `.Command(..., handler)` or `CommandLineApplication.Handlers.Add(id, handler)`. |
| `Command.Validators` / option and argument validators | `ICommandValidator` registered on the builder or `CommandValidatorRegistry`; it receives all bound values and reports `AddError`/`AddWarning`. Declarative per-value checks remain `AllowedValues`, `ConflictsWith`, `DependsOn`, and arity. |
| `Option.Recursive` | `OptionBuilder.Recursive()` / `OptionDescriptor.Recursive`; inherited by descendants and reported under `INHERITED OPTIONS` and `--help --json`. |
| `TreatUnmatchedTokensAsErrors = false` | `CommandBuilder.AllowUnmatchedTokens()`; unknown options and excess operands join `context.Values.UnparsedTokens` in source order. |
| `ResponseFileTokenReplacer` / `@file` | `ResponseFileExpander` / `ApplicationOptions.ResponseFiles`; enabled for `RunAsync` by default, bounded and strict UTF-8. |
| `ParseResult` | `ArgumentParser.Parse`, `CommandRouter.Route`, and `ParseResult` (`Options`, `Arguments`, `Diagnostics`, `UnparsedTokens`). |
| Attribute-declared arguments (`System.CommandLine` 2.x style / manual adapters) | Optional `Respect.CommandLine.Typed` package: attributed partial classes generate a pure descriptor, reflection-free binder, enum/converter mapping and completion provider table. |
| `CommandLineParser.SplitCommandLine` | `CommandLineTokenizer.Tokenize` (diagnostics) or `Split` (returns arguments) and `RunAsync(string)`. |
| `VersionOption` / `HelpOption` | `StandardOptions` (`--help`, `--version`, `--json`, `--no-color`), rendered from the same catalog. |
| `CompletionSources` / `[suggest]` | The optional `Respect.CommandLine.Completion` package (`AddCompletion`), shell scripts, custom providers, and cached static frontend. |
| `RootCommand.Parse` + `InvokeAsync` | `StaticCommandLineApplication.RunAsync` or `CommandLineApplication.RunAsync`, with `ExitCodes` (`0`, `1`, `2`, `130`, `78`). |
| `ParseError` / error messages | `Diagnostic` with stable `RCL` codes, `target`, `tokenIndex`, and suggestions; text on stderr or inside the `--json` envelope. |

## Covered behavior

- **Commands and subcommands** with aliases, summaries, descriptions, examples, visibility, and
  deprecation warnings. Trees can be declared inline or mounted with `CommandContribution.ParentPath`.
- **Options and arguments** with short/long spellings, aliases, arity, optional values, repeatable
  flags/options, negation, multi-value consumption, prefix abbreviation, bundling, required values,
  conflicts, dependencies, defaults, environment variables, configuration sources, and `--`.
- **Built-in conversions** for `string`, `bool`, `char`, `sbyte`, `byte`, `short`, `ushort`, `int`,
  `uint`, `long`, `ulong`, `float`, `double`, `decimal`, `guid`, `path`, `uri`, `version`,
  `timespan`, `datetime`, `dateonly`, and `timeonly`, with invariant culture and a registry for
  custom domain types.
- **Host validation** after binding and before invocation, with errors (`RCL1017`, exit `2`) and
  warnings that still allow the handler to run.
- **Response files and command-line strings** with quotes, comments, nesting, UTF-8 BOM, and
  deterministic diagnostics.
- **Help, version, JSON output, and completion** from one immutable catalog. Help includes inherited
  and global options; `--help --json` is the same wire model used by plugins and another process.
- **Runtime catalogs and process transport** with immutable snapshots, deterministic name-conflict
  policies, plugin contracts, and an optional stdio worker package.

## Safety and edge-case differences

Respect.CommandLine deliberately adds bounds where a naive implementation can hang, overflow, or
execute unintended text. These are improvements, not incompatibilities for normal input:

- Response files are capped at 1 MiB per file, 4 MiB total, depth 8, and 65,536 arguments; cycles,
  directories, invalid UTF-8, NUL bytes, and unterminated quotes are diagnostics (`RCL1015`/
  `RCL1016`). An empty or FIFO path is not opened and cannot block the run. Relative paths resolve
  against `BaseDirectory` (working directory by default), and expansion stops after `--`.
- `CommandLineTokenizer` never evaluates variables, globs, backticks, or shell operators. It caps
  input at 4 MiB characters and reports `RCL1018` instead of dropping an unterminated tail.
- Control characters and Unicode line separators in diagnostics, help, usage, version, and
  completion protocol fields are escaped or folded. A broken output pipe marks the run failed
  instead of throwing.
- Cancellation and late `--json`/`--no-color`/`--help`/`--version` adoption are handled before
  diagnostics are printed; response-file input errors are not hidden by a help request.
- The optional process transport enforces one exact frame limit on both sides, required protocol
  fields, bounded shutdown, and timeouts; completion snapshots bind header and body with SHA-256
  and treat corruption as a miss.

## Deliberate differences

These are model or grammar choices; plan for them when porting:

- **The program root is a dispatcher, not an action.** Respect models the executable as a synthetic
  root plus named commands. There is no direct equivalent of `RootCommand.SetAction` with root
  arguments and no subcommand: a single-action CLI is declared as one command (for example
  `acme run ...`). Root-level `TreatUnmatchedTokensAsErrors` is correspondingly not applicable.
- **POSIX/GNU grammar only.** Long values use `--name=value` (or the next token), short values use
  `-oVALUE` / `-o VALUE`, and short options bundle. System.CommandLine also accepts `--name:value`
  and Windows-style `/name` spellings; Respect treats those literally so Unix paths are never
  mistaken for options.
- **No directives.** `[suggest]`, `[diagram]`, and `[env:KEY=VALUE]` are System.CommandLine
  directives. Respect does not execute tokens as directives; completion is provided by the
  completion package, help/JSON introspection by `--help --json`, and environment overrides by the
  host. This avoids a command line mutating process environment or short-circuiting routing.
- **Descriptors stay data.** Per-option/per-argument parser and validator delegates are not stored
  in descriptors. Use `IValueConverter` for a domain type, `ICommandValidator` for cross-value or
  custom rules, and `OptionDescriptor`/`ArgumentDescriptor` declarative checks for the rest. That
  is what keeps descriptors serializable and Native AOT-safe.
- **No `CaptureRemainingTokens` argument flag.** `AllowUnmatchedTokens` puts unknown option tokens
  and excess operands into `UnparsedTokens` in source order; declared arguments still bind. A
  wrapper command with no declared arguments receives the full tail this way.
- **No invocation middleware pipeline.** `ICommandInvoker` and `ApplicationOptions` cover
  invocation selection, services, output writers, cancellation, and exception policy.
- **Diagnostics instead of exception-shaped parse errors.** Parsing and binding return
  `Diagnostic`/`ParseResult` values; a failed run is an exit code plus diagnostics, and
  `RethrowHandlerExceptions` is opt-in for debugging.
- **No localization resource hook.** Human-facing help and diagnostic prose are English; stable
  `RCL` codes, structured diagnostics, `HelpModel`, and `HelpOptions.Renderer` are the host-facing
  contract for tooling and custom presentation.
- **Response-file policy instead of an arbitrary token replacer.** `ResponseFileOptions` and
  `ResponseFileExpander` cover `@file` expansion; there is no delegate that rewrites arbitrary
  tokens during parsing. Preprocess arguments in the host before calling `RunAsync` when a
  non-file token language is needed.

For the execution pipeline and extension seams, see [architecture.md](architecture.md). For the
full diagnostic table, see [diagnostics.md](diagnostics.md).
