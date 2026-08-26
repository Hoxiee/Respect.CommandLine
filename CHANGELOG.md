# Changelog

Notable changes per release. This project follows [semver](docs/versioning.md) — which here covers
the .NET API, the plugin ABI, the `--json` envelope and the diagnostic codes.

## Unreleased

Everything here came out of the first host built against 0.1.0-preview.1 by somebody who had not
written the framework. Each entry replaces something that host had to hand-roll.

### Fixed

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

- **`Replace` now says who stood in for whom.** A contribution flagged
  `CommandContribution.Replace` used to take the existing command's slot in silence — the
  ordering was kept, but a host diagnosing why a command changed behaviour had nowhere to learn
  who had overridden whom. The catalog now records an informational `RCL2002` naming the
  command, the source that contributed it and the source that replaced it. Informational, not
  an error: replacing is what the contribution asked for.

### Documentation

- **[docs/diagnostics.md](docs/diagnostics.md)** is new: every `RCL` code, the severities it is
  emitted at, and what to do about it. `ConflictPolicy` was previously described nowhere.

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
