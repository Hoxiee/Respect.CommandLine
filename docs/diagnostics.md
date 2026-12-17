# Diagnostics

A code printed in an error message is a promise that there is somewhere to look it up. This is that
place. Codes are stable strings and part of the semver contract; messages are for people and are
reworded freely, so a script matches on the code and never on the text.

Control characters and Unicode line/paragraph separators in rendered code, message, target, and
suggestion text (including U+2028 and U+2029) are escaped as `\uXXXX`, so descriptor prose or a
typed token cannot drive the terminal or forge an extra diagnostic line. JSON diagnostics keep the
original string content.

On standard error a diagnostic reads `severity CODE: message`, with near misses on a following
indented line:

```
error RCL1001: Unknown command 'buld'.
  did you mean: build?
```

When a diagnostic carries a `Remedy` or `NextCommand`, text mode appends an indented
`remedy: …` / `next: …` line; under `--json` those fields are `remedy` and `nextCommand` in the
same diagnostic object. Registered secret values and values of options/arguments marked `Secret`
are redacted from diagnostic text before escaping, including binding errors for malformed secret
values.

A diagnostic may also carry optional machine-readable evidence in `Diagnostic.Details`, any
`JsonElement` value (usually an object) owned by whatever emitted the diagnostic. The framework
does not define its schema; it is written as `details` in JSON diagnostics and omitted when absent,
and text rendering ignores it. The element is cloned when assigned, so disposing the source
`JsonDocument` does not affect later serialization, comparison, or redaction. Registered secrets
are redacted recursively from string keys and string values inside details, using the same marker
and matching rules as other diagnostic text. A JSON `null` or default `JsonElement` is treated as
absent. Redaction, structural equality, hashing, and in-process envelope JSON serialization
handle deep host-parsed details iteratively, preserving duplicate keys and raw number tokens.
The out-of-process protocol enforces a 128-level JSON frame depth including message and diagnostic
wrappers; `details` nested too deeply to fit fail the frame with `RCL3006` rather than being
truncated. See [Out-of-process execution](out-of-process.md).

## The three families

The first digit says which of three things went wrong, and each family fails in its own way.

**`RCL1xxx` — the command line was not understood.** Routing, parsing, or binding rejected what was
typed. Nothing ran, and the exit code is `2`, the GNU convention for a usage error. Every code in
this family is an `Error`: there is no half-accepted command line, and the alternative to stopping
is running a command with a value the framework already knows is wrong.

**`RCL2xxx` — the command set could not be assembled.** Two application modules or plugins claimed
one name, a descriptor failed validation, or a contribution mounted under a parent nobody
contributed. These are registration-time problems: they do not change the exit code by themselves,
because a broken optional contribution should not take down an otherwise usable CLI. What a user
notices is the consequence one step later — a command that was dropped comes back as `RCL1001` when
somebody types it.

A host that would rather not start on a command set it has called invalid sets `ApplicationOptions.FailOnCatalogErrors`, and an error in this family then ends the run with
`ExitCodes.ConfigurationError` (`78`, the `sysexits.h` value for a bad configuration) before anything
is routed — `--help` and `--version` included, since a catalog the host rejected is not one to
print help from. Under `--json` the envelope is still well formed and carries the diagnostics.

**`RCL3xxx` — something failed while running.** The command resolved, and then did not finish: no
handler or a handler that threw is `1`, an interrupt is `130`. Two of the five are warnings about
*how* a command ran rather than *whether* it did, and leave the exit code alone.

**`RCL4xxx` — the MCP security layer refused a call.** These codes are emitted by the optional
`Respect.CommandLine.Mcp` package before a handler runs: `RCL4001` policy denied, `RCL4002`
confirmation unavailable, `RCL4003` confirmation declined/invalid, `RCL4004` confirmation
expired/timed out, and `RCL4005` audit write failed. See [MCP server](mcp.md#security).

Severity belongs to the emission, not to the code: several codes are emitted at more than one
severity, and the table says which. `Hidden` is real and means recorded but never printed — it
reaches the envelope and a host inspecting the run, and goes nowhere else.

## The codes

| Code | Severity | Means | Do |
|---|---|---|---|
| `RCL1001` | Error | No command answers to that word at that point in the tree. | Check the spelling; the message lists near misses, and `--help` lists what is there. If the command comes from a plugin, look for an `RCL2xxx` line above — it may have been dropped. |
| `RCL1002` | Error | The resolved command declares no such option. Commands with `AllowUnmatchedTokens` instead carry the token in `UnparsedTokens`. | Check the spelling against the suggestions. Options are per command, so one that works on a sibling command is not necessarily declared here. |
| `RCL1003` | Error | A long-option abbreviation matched more than one option. | Type more of the option name; the message lists the candidates. |
| `RCL1004` | Error | A required option got no value from any source. | Supply it — on the line, or through its environment variable or configuration source if it declares one. Required means it must have a value, not that it must be typed. |
| `RCL1005` | Error | An option that requires a value ended the line with nothing after it. | Write the value: `--out FILE`, `--out=FILE`, or `-oFILE`. An option whose value is *optional* never reports this, because it only ever takes an attached value. |
| `RCL1006` | Error | A value would not convert to the declared type, or is not in the allowed set. | Fix the value; when the set is fixed the message lists it. When the value did not come from the line the message says where it did come from — an environment variable or a config file can be the thing at fault. |
| `RCL1007` | Error | More operands than the command declares. Commands with `AllowUnmatchedTokens` instead carry excess operands in `UnparsedTokens`. | Check quoting first: an unquoted glob or a path with a space arrives as several operands. Otherwise the extra word belongs to an option that was not given. |
| `RCL1008` | Error | A required operand was not supplied. | Read the `USAGE` section in `--help`; it gives position and count — `<FILE>...` versus `[<FILE>]`. |
| `RCL1009` | Error | Two options that declare a conflict were both supplied. | Drop one. Reported once per pair, not once per option, so one line means one decision. |
| `RCL1010` | Error | An option was supplied without a companion it depends on. | Supply the option the message names. Any source satisfies it, so a value already in configuration counts. |
| `RCL1011` | Error | A non-repeatable option was supplied more than once. | Give it once. Only hosts that set `StrictRepeats` see this; the default is last-wins and silent. |
| `RCL1012` | Error | A value was attached to an option that takes none, as in `--verbose=1`. | Drop the `=1`. If turning it off was the intent and the option is negatable, write `--no-verbose`. |
| `RCL1013` | Error | A command that only groups subcommands was invoked without one. | Name a subcommand. The usage reminder beside this shows where it goes; `--help` on the same path lists them. |
| `RCL1014` | Error | A value source failed while binding an option: the environment reader or configuration source threw, or a converter threw instead of returning a failure. | Fix the host callback or its input; the message names the source and exception. Other options and later fallback sources still bind; a failing option with no fallback remains unbound. |
| `RCL1015` | Error | A response file named by `@file` was not found. | Check the path and the configured `ResponseFileOptions.BaseDirectory` (the process working directory by default). Use `-- @literal` when `@literal` was meant as an argument. |
| `RCL1016` | Error | A response file could not be read: it is a directory, not valid UTF-8, contains NUL, exceeds a byte/depth/token limit, includes itself, or has an unterminated quote. | Fix the file or raise the relevant `ResponseFileOptions` limit. The message names the failing rule and line where applicable. |
| `RCL1017` | Error, Warning | A host-registered `ICommandValidator` reported a problem with the bound values. An error prevents the handler from running; a warning is reported and allows it to run. | Fix the input or the validator's rule. The optional `target` names the option or argument concerned. The message is the validator's own text. |
| `RCL1018` | Error | A command-line string passed to `CommandLineTokenizer` or `RunAsync(string)` could not be split: an unterminated quote, an oversized line, or too many arguments. | Fix the quoting or split the invocation into process arguments. `CommandLineTokenizer.Tokenize` returns the same failure as a diagnostic instead of throwing. |
| `RCL1019` | Error | A secret value could not be registered for redaction because it exceeds the 64 KiB per-value limit or redactor capacity. | Shorten the secret, or pass it through a channel that does not render it. The run fails before the handler executes so an unredactable value never reaches output. |
| `RCL2001` | Error, Warning | A contributed descriptor is malformed — two subcommands answering to one name, an option and argument sharing a name, negation on an option that takes a value, subcommands nested past the depth limit — or legal but questionable. | Fix the declaration. An error from `CommandRegistry.Register` throws `CommandRegistrationException` and registers nothing from that call; provider contributions are dropped with the diagnostic. A warning is advice and registration continues. |
| `RCL2002` | Error, or Info when `Replace` did it deliberately | Two contributions claim one `CommandId`. The second is dropped. When the second sets `Replace`, nothing is dropped — the replacement takes the original's place in help ordering, and an Info diagnostic names both sources. | Namespace IDs (`mytool.build`). Set `Replace` only when the host intentionally permits an override. |
| `RCL2003` | Error, Warning, Hidden | Two sources claim one user-facing name at one path, or an alias somebody else already answers to. | Under the default policy the higher priority keeps the plain name and the loser stays invocable as `source:name`. `ConflictPolicy.Fail` makes it an error; `FirstWins` drops the newcomer and records it as `Hidden`. An alias is never taken from its existing holder. |
| `RCL2004` | Error | A descriptor names a value type no converter is registered for. | Register a converter in `ApplicationOptions.Converters`, or use a type the host supports. The invocation reports the problem instead of throwing. |
| `RCL2005` | Error | A contribution mounts under a `ParentPath` no command occupies. It is dropped. | Check the path and whether the module or plugin that owns the parent is registered. Parents may be contributed in any order. |
| `RCL2006` | Warning | A command declares an option that a global option also declares. The command's own wins and the global one is unavailable there. | Rename the local option unless the shadowing is deliberate. |
| `RCL2007` | Error | An `ICommandProvider` threw when the catalog asked it for its commands. None of that source's commands are available; every other source's are. | Fix or remove the provider. It is asked again on the next catalog build, so transient failures can recover. |
| `RCL2008` | Error | A command tree declares more commands than the engine will walk: 10,000. Descriptors are values, so a graph that shares one subtree between branches describes a command for every path through it, and a few dozen objects can describe millions. Whatever exceeds the bound is dropped; the rest of the catalog is placed and usable. | Flatten the tree. No real CLI is near this, so reaching it means a descriptor was built in a loop, or one subtree was reused where a copy was meant. Validation reports it per tree, the catalog reports it once for the total across every source. |
| `RCL2009` | Error | A serialized command catalog snapshot could not be loaded: malformed JSON, missing or unsupported format/model version, invalid snapshot metadata or parser options, or a missing required member. | Treat the snapshot as unusable and regenerate it from a live catalog, or render a fallback. Invalid descriptor declarations inside a valid snapshot report their usual `RCL2001`–`RCL2008` codes. |
| `RCL3001` | Error | A command resolved but no handler or invoker will take it. Exit `1`. | `app.Handlers.Add(id, handler)`, with the id the descriptor declares — a one-character mismatch looks exactly like this. For a plugin, check that its `ICommandHandlerResolver` answers for that id and that its `InvocationTarget` is one an installed invoker accepts. |
| `RCL3002` | Error | A handler threw, or reported a failure of its own. Exit `1`. | The message carries the exception type and message; no stack trace, because printing one is not that layer's decision. Set `ApplicationOptions.RethrowHandlerExceptions` to let the exception escape and get a trace under a debugger. |
| `RCL3003` | Error | The run was interrupted before it finished. Exit `130`. | Nothing to fix. Worth telling apart from failure in a script: `130` means somebody pressed Ctrl-C, not that the command is broken. |
| `RCL3004` | Warning | A deprecated command was invoked — one whose `Visibility` says so, or one carrying a `DeprecationMessage`. Exit code unchanged. | Move to whatever the message names. If it names nothing, the author was told about that by `RCL2001`. Deprecation is a fact about a command; an option cannot carry one, and no code reports one. |
| `RCL3005` | Warning | A preview feature was used, and its behaviour may change before it is stable. Exit code unchanged. | Nothing breaks now. No shipped feature is currently a preview: all four completion scripts are tested against their real shells. The code remains reserved for a future preview. |
| `RCL3006` | Error | An out-of-process transport failed: the worker could not be started, exited before answering, timed out, sent a malformed or incompatible frame, reported a protocol error, or could not carry a bound value. Exit `1`. | Check that the worker executable exists and implements the stdio protocol in [out-of-process.md](out-of-process.md); a crash message includes up to 4,096 characters of the worker's standard error. A custom converter value type cannot cross the process boundary. |

Codes are never reused for a different meaning, and removing one or redefining one is a breaking
change — see [versioning.md](versioning.md). They are declared in one place,
`DiagnosticCodes`, and every one of them is asserted by at least one test, so none is aspirational.
