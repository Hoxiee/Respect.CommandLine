# Shell completion

Completion is optional. Reference `Respect.CommandLine.Completion` and call
`AddCompletion()`; an application that does not want a `completion` command does not reference the
package. For `StaticCommandLineApplication`, add it to the builder before `Build()`; for a dynamic
`CommandLineApplication`, call it after registration:

The completion engine reads the same `CommandCatalog` as routing and help. It is pure: it does not
read files, environment variables, or start processes. The shell supplies the line and the engine
returns candidates plus instructions such as “complete files” or “complete commands from PATH”.

## Install it

```csharp
var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Command(/* ... */)
    .AddCompletion()
    .Build();
```

or

```csharp
application.AddCompletion();
```

The application then exposes:

```text
acme completion bash|zsh|fish|powershell [--install]
acme completion bash|zsh|fish|powershell [--frontend NAME [--cache PATH]] [--install]
acme completion complete [--position N] -- "<line>"
```

`--install` writes a per-user completion file. It stages a sibling temporary file, flushes it to
disk, and atomically renames it over the destination, so an interrupted install never leaves a
truncated script. It never writes to a system directory unless `XDG_DATA_HOME`, `XDG_CONFIG_HOME`,
or `HOME` already points there. Bash and fish load the documented locations automatically; zsh and
PowerShell may need the profile/fpath line printed by the command.

| Shell | User path |
|---|---|
| bash | `$XDG_DATA_HOME/bash-completion/completions/acme` |
| zsh | `$XDG_DATA_HOME/zsh/site-functions/_acme` |
| fish | `$XDG_CONFIG_HOME/fish/completions/acme.fish` |
| PowerShell | `$XDG_CONFIG_HOME/powershell/completions/acme.ps1`; on Windows `%USERPROFILE%\Documents\PowerShell\Completions\acme.ps1`, which needs a dot-source line in the profile |

The generated script contains no command names. By default it asks the program for the current
catalog on every completion request, so static and runtime commands never require regenerating the
script. An application whose catalog is fixed by its build and declared inputs can install a
[cached completion frontend](completion-cache.md) for every shell; `--cache PATH` bakes the
snapshot path into the script (absolute, without control characters or Unicode smart quotes), and
`--install` reports a frontend that is not on `PATH`.

## What is completed

The first matching rule wins:

1. after a bare `--`, complete the current operand;
2. when the previous option takes a value, complete that value;
3. for `--option=part` or `-opart`, complete the attached value and preserve the option prefix;
4. for a word beginning with `--`, complete long options and `--no-option` forms;
5. for `-`, complete short options and then long options;
6. otherwise, complete subcommands and the current operand.

The result follows the declaration order. Hidden commands and options are not offered to a shell.
Deprecated commands remain available and are marked. A name-conflicted command is offered under
its qualified spelling, such as `vendor:build`, because its bare name resolves to the winner.
Recursive options declared on an ancestor are offered for every descendant, matching what parsing
and help accept. A command with `AllowUnmatchedTokens` still completes its declared names;
unrecognized tokens are the program's pass-through tail.

Value candidates come from the first non-empty source:

1. `AllowedValues` on the option or argument;
2. a `CompletionHint` (`Values`, `File`, `Directory`, `Command`, or `Custom`);
3. the declared value type (`path` asks the shell for files, `bool` offers `true` and `false`).

The engine does not perform file-system or `PATH` lookup. It sets directives and lets the shell do
what it already understands better, including quoting and `~` expansion.

## Custom value providers

Use a custom provider when candidates depend on host state, such as branches in a repository:

```csharp
sealed class BranchProvider : ICompletionProvider
{
    public string Name => "branches";

    public ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
        CompletionContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(ImmutableArray.Create(
            CompletionItem.For("main", "The default branch.")));
}

application.AddCompletion([new BranchProvider()]);
```

Point a declaration at it with `.CompletesWith("branches")`:

```csharp
.Option("branch", option => option
    .Takes(ValueTypeRef.String)
    .CompletesWith("branches"))
```

The provider receives the partial value, command path, target option or argument, and values typed
earlier on the line. Values are text: completion must not change when a machine's environment or
configuration changes. Options and arguments marked `Secret` are replaced with `[REDACTED]` in the
provider's context, and the partial word of a secret value is withheld; providers run with a short
timeout (two seconds by default); a timeout or exception yields no candidates rather than hanging
the shell.

Provider names are resolved against the host's table. A descriptor that names a provider the host
did not register completes to nothing; it cannot spawn an arbitrary command named by a descriptor.

## Completion from a catalog snapshot

A host can complete a line from a serialized `CommandCatalogSnapshot` without constructing an
application. Load the snapshot, rebuild its catalog, and pass the snapshot's effective parser so
global options and parser policy match the live host:

```csharp
var snapshot = CommandCatalogSnapshot.Deserialize(File.ReadAllText("catalog.json"));
var request = CompletionRequest.ForLine(snapshot.Catalog, line)
    with { Parser = snapshot.Parser };

var result = CompletionEngine.Complete(request);
```

`CompletionRequest.ForLine` starts with the program name and drops it, as in the live completion
command. A descriptor that names a custom provider still returns `PendingProvider`; resolve it with
`CompletionService` and the host's provider table, exactly as for a live catalog. `snapshot.Parser`
is the captured effective parser — it includes the framework's injected standard globals, host
global options, and resolved `PosixlyCorrect`/abbreviation settings — so replacing it with
`ParserOptions.Default` would lose those candidates.

`CommandCatalogSnapshot` is the full descriptor surface for passive help and completion. It is not
the completion package's cached frontend: `CompletionSnapshot` (see
[completion-cache.md](completion-cache.md)) is a completion-only disposable cache bound to declared
build inputs and never used for help or structured invocation. The catalog snapshot carries no
handlers, providers, candidate limit, or host freshness/trust rules; those remain host-owned. It
serializes the visible descriptor tree, so dynamically shadowed collision entries are not part of
the snapshot; a host that needs them keeps that policy in its own surface.

## Candidate limit

Completion answers are capped at 1000 candidates by default, so a runaway provider cannot flood a
shell menu. Pass `maxItems` to `AddCompletion`; `0` means no limit. A cached snapshot records the
same limit.

## Protocol

The shell-facing format is deliberately line-oriented:

```text
build	Compile the project.
clean	Delete build output.
:8
```

Each candidate is `value<TAB>description`. The final line is `:<directive-bits>`, optionally with a
file pattern after a tab and, after a second tab, the literal option head the shell must put in
front of a directive-produced candidate (`-o`, `--output=`). Empty middle fields are significant:
a missing pattern with a present insertion prefix is written as two consecutive tabs. A missing or
invalid trailer means `Error`: the shell uses no partial list. PowerShell offers its own file
fallback when a native completer returns nothing and cannot disable that fallback from inside the
completer, so on PowerShell an error trailer can still be followed by PowerShell's file matches;
the script never turns a malformed answer into candidates. Only the last non-empty line is a
trailer, so a candidate value beginning with `:` remains a candidate. Control characters and
Unicode line/paragraph separators (U+2028/U+2029) in candidate values, summaries, file patterns,
and insertion prefixes are folded to spaces so a descriptor or provider cannot inject extra
protocol lines. File completion patterns are restricted to shell-safe glob text: descriptor
validation, snapshot parsing and the protocol reject or omit patterns containing control characters
or parentheses, and the zsh script falls back to plain `_files` completion if it ever receives one,
because zsh glob qualifiers such as `(e:...)` can execute commands.

The completion command passes the user line after `--` so tokens such as `--json` remain input to
the completion request. A line longer than 65,536 UTF-16 code units returns the error trailer
(`:32`) immediately without loading the catalog or running providers. It exits zero when the line
is unfinished or has no candidates; the trailer communicates completion status. `--json` is also
supported for tests and GUI clients and uses the normal output envelope.

## Shell support

| Shell | Status |
|---|---|
| bash | Tested by executing the generated script in real bash 4.3+. macOS system bash 3.2 is not supported; install a current bash. |
| zsh | Tested by executing the generated function in zsh; interactive ZLE behavior is reviewed manually. |
| fish | Tested by executing the generated function in real fish 4.9+ through `complete -C`; interactive behavior is reviewed manually. |
| PowerShell | Tested by executing the generated script in PowerShell 7 with a real native completion request, covering quoting, directives, path completion, error trailers, frontend fallback, and cache paths. |

See [completion-internals.md](completion-internals.md) for shell-specific implementation notes.
