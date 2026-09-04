# Diagnostics

A code printed in an error message is a promise that there is somewhere to look it up. This is that
place. Codes are stable strings and part of the semver contract; messages are for people and are
reworded freely, so a script matches on the code and never on the text.

On standard error a diagnostic reads `severity CODE: message`, with near misses on a following
indented line:

```
error RCL1001: Unknown command 'buld'.
  did you mean: build?
```

Under `--json` the same diagnostic is an element of the envelope's `diagnostics` array, with
`target`, `tokenIndex` and `suggestions` when it knows them. See
[json-output.md](json-output.md) for those fields.

## The three families

The first digit says which of three things went wrong, and each family fails in its own way.

**`RCL1xxx` — the command line was not understood.** Routing, parsing, or binding rejected what was
typed. Nothing ran, and the exit code is `2`, the GNU convention for a usage error. Every code in
this family is an `Error`: there is no half-accepted command line, and the alternative to stopping
is running a command with a value the framework already knows is wrong.

**`RCL2xxx` — the command set could not be assembled.** Two plugins claimed one name, a descriptor
failed validation, a contribution mounted under a parent nobody contributed. These are the codes a
**plugin author** causes and a user reads, and they do not change the exit code by themselves: a
conflict between two plugins is not a reason to refuse a command line that touches neither. What a
user notices is the consequence one step later — a command that was dropped comes back as
`RCL1001` when somebody types it.

A host that would rather not start on a command set it has called invalid sets `ApplicationOptions.FailOnCatalogErrors`, and an error in this family then ends the run with
`ExitCodes.ConfigurationError` (`78`, the `sysexits.h` value for a bad configuration) before anything
is routed — `--help` and `--version` included, since a catalog the host rejected is not one to
print help from. Under `--json` the envelope is still well formed and carries the diagnostics.

**`RCL3xxx` — something failed while running.** The command resolved, and then did not finish: no
handler or a handler that threw is `1`, an interrupt is `130`. Two of the five are warnings about
*how* a command ran rather than *whether* it did, and leave the exit code alone.

Severity belongs to the emission, not to the code: several codes are emitted at more than one
severity, and the table says which. `Hidden` is real and means recorded but never printed — it
reaches the envelope and a host inspecting the run, and goes nowhere else.

## The codes

| Code | Severity | Means | Do |
|---|---|---|---|
| `RCL1001` | Error | No command answers to that word at that point in the tree. | Check the spelling; the message lists near misses, and `--help` lists what is there. If the command comes from a plugin, look for an `RCL2xxx` line above — it may have been dropped. |
| `RCL1002` | Error | The resolved command declares no such option. | Check the spelling against the suggestions. Options are per command, so one that works on a sibling command is not necessarily declared here. |
| `RCL1003` | Error | A long-option abbreviation matched more than one option. | Type more of the option name; the message lists the candidates. |
| `RCL1004` | Error | A required option got no value from any source. | Supply it — on the line, or through its environment variable or configuration source if it declares one. Required means it must have a value, not that it must be typed. |
| `RCL1005` | Error | An option that requires a value ended the line with nothing after it. | Write the value: `--out FILE`, `--out=FILE`, or `-oFILE`. An option whose value is *optional* never reports this, because it only ever takes an attached value. |
| `RCL1006` | Error | A value would not convert to the declared type, or is not in the allowed set. | Fix the value; when the set is fixed the message lists it. When the value did not come from the line the message says where it did come from — an environment variable or a config file can be the thing at fault. |
| `RCL1007` | Error | More operands than the command declares. | Check quoting first: an unquoted glob or a path with a space arrives as several operands. Otherwise the extra word belongs to an option that was not given. |
| `RCL1008` | Error | A required operand was not supplied. | Read the `SYNOPSIS` line in `--help`; it gives position and count — `FILE...` versus `[FILE]`. |
| `RCL1009` | Error | Two options that declare a conflict were both supplied. | Drop one. Reported once per pair, not once per option, so one line means one decision. |
| `RCL1010` | Error | An option was supplied without a companion it depends on. | Supply the option the message names. Any source satisfies it, so a value already in configuration counts. |
| `RCL1011` | Error | A non-repeatable option was supplied more than once. | Give it once. Only hosts that set `StrictRepeats` see this; the default is last-wins and silent. |
| `RCL1012` | Error | A value was attached to an option that takes none, as in `--verbose=1`. | Drop the `=1`. If turning it off was the intent and the option is negatable, write `--no-verbose`. |
| `RCL1013` | Error | A command that only groups subcommands was invoked without one. | Name a subcommand. The usage reminder beside this shows where it goes; `--help` on the same path lists them. |
| `RCL2001` | Error, Warning | A contributed descriptor is malformed — two subcommands answering to one name, negation on an option that takes a value, subcommands nested past the depth limit — or legal but questionable. | **Plugin author.** The message names the member. An error from `CommandRegistry.Register` arrives as a thrown `CommandRegistrationException` carrying these diagnostics, and nothing is registered: a plugin that got one command wrong should not end up half-installed. A warning is advice and registration continues. |
| `RCL2002` | Error, or Info when `Replace` did it deliberately | Two contributions claim one `CommandId`. The second is dropped. When the second sets `Replace`, nothing is dropped — the replacement takes the original's place in help ordering, and an Info diagnostic names both sources. | **Plugin author.** Ids are global, so namespace them (`myplugin.build`). To override an existing command deliberately, set `Replace` on the contribution — the replacement takes the original's place in help ordering instead of moving to the bottom. |
| `RCL2003` | Error, Warning, Hidden | Two sources claim one user-facing name at one path, or an alias somebody else already answers to. | **Plugin author.** Under the default policy this is a warning and nothing is lost: the higher priority keeps the plain name, and the loser stays invocable as the `source:name` the message prints. `ConflictPolicy.Fail` makes it an error and drops the loser; `FirstWins` drops it and records this as `Hidden`. One source contributing two commands with one name is always an error, whatever the policy — the qualified form that would rescue the loser is taken by the winner. An alias, by contrast, is never taken from whoever already holds it: only the alias is lost and the command keeps its name. |
| `RCL2004` | Error | A descriptor names a value type no converter is registered for. | **Plugin author.** Register a converter in `ApplicationOptions.Converters`, or declare a type that has one. Emitted by the binder rather than at registration, so the user sees exit `2` on an invocation; the raw text is still bound, which keeps a handler that reads it as text working. Reported instead of thrown because a plugin must not be able to end the host's process by naming a type the host never registered. |
| `RCL2005` | Error | A contribution mounts under a `ParentPath` no command occupies. It is dropped. | **Plugin author.** Check the spelling of the path, then whether the plugin that owns the parent is loaded. Order inside one registration does not matter — parents are resolved iteratively — so this really does mean the parent is absent. |
| `RCL2006` | Warning | A command declares an option that a global option also declares. The command's own wins and the global one is unavailable there. | **Plugin author.** Deliberate shadowing needs nothing. Otherwise rename the command's option: a user who expects the host's `--verbose` will get the plugin's, and only this line says so. |
| `RCL2007` | Error | An `ICommandProvider` threw when the catalog asked it for its commands. None of that source's commands are available; every other source's are. | **Plugin author.** The message carries the exception type and message. The provider is asked again on the next catalog build rather than struck off for the life of the process, so a transient cause — an unreachable manifest, a file mid-write — heals by itself. A provider that cancels its own internal work and lets `OperationCanceledException` escape lands here too; only cancellation of the token the host passed in is not a provider failure. |
| `RCL2008` | Error | A command tree declares more commands than the engine will walk: 10,000. Descriptors are values, so a graph that shares one subtree between branches describes a command for every path through it, and a few dozen objects can describe millions. Whatever exceeds the bound is dropped; the rest of the catalog is placed and usable. | Flatten the tree. No real CLI is near this, so reaching it means a descriptor was built in a loop, or one subtree was reused where a copy was meant. Validation reports it per tree, the catalog reports it once for the total across every source. |
| `RCL3001` | Error | A command resolved but no handler or invoker will take it. Exit `1`. | `app.Handlers.Add(id, handler)`, with the id the descriptor declares — a one-character mismatch looks exactly like this. For a plugin, check that its `ICommandHandlerResolver` answers for that id and that its `InvocationTarget` is one an installed invoker accepts. |
| `RCL3002` | Error | A handler threw, or reported a failure of its own. Exit `1`. | The message carries the exception type and message; no stack trace, because printing one is not that layer's decision. Set `ApplicationOptions.RethrowHandlerExceptions` to let the exception escape and get a trace under a debugger. |
| `RCL3003` | Error | The run was interrupted before it finished. Exit `130`. | Nothing to fix. Worth telling apart from failure in a script: `130` means somebody pressed Ctrl-C, not that the command is broken. |
| `RCL3004` | Warning | A deprecated command was invoked — one whose `Visibility` says so, or one carrying a `DeprecationMessage`. Exit code unchanged. | Move to whatever the message names. If it names nothing, the author was told about that by `RCL2001`. Deprecation is a fact about a command; an option cannot carry one, and no code reports one. |
| `RCL3005` | Warning | A preview feature was used, and its behaviour may change before it is stable. Exit code unchanged. | Nothing breaks now. In 0.1 this is the fish and PowerShell completion scripts: the script is still written in full, but it may change shape without a major version bump. |

Codes are never reused for a different meaning, and removing one or redefining one is a breaking
change — see [versioning.md](versioning.md). They are declared in one place,
`DiagnosticCodes`, and every one of them is asserted by at least one test, so none is aspirational.
