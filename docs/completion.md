# Shell completion

Completion is a pure projection of the catalog, in the same sense the parser and help are:
`CompletionEngine.Complete(CompletionRequest)` is a function of the words typed and the
catalog snapshot, and of nothing else. It opens no files, reads no environment, and starts no
process. What it returns is data — a list of `CompletionItem` plus a set of directives — so
the same function serves a shell, a GUI palette, and a test.

It ships as a separate package, `Respect.CommandLine.Completion`. One call adds it:

```csharp
application.AddCompletion([new BranchProvider()]);
```

Separate because an application that does not want a `completion` command should not have to
switch one off, and because the engine is pure while installing a file is not: the package
holds everything impure, and the core stays a library about parsing.

## The two commands

```
acme completion bash|zsh|fish|powershell [--install]
acme completion complete [--position N] -- "<line>"
```

The first prints a shell's script to standard output, or with `--install` writes it where that
shell looks for completions and reports the path:

| Shell | Path | Afterwards |
|---|---|---|
| bash | `$XDG_DATA_HOME/bash-completion/completions/acme` | nothing |
| zsh | `$XDG_DATA_HOME/zsh/site-functions/_acme` | that directory must be on `fpath` before `compinit` |
| fish | `$XDG_CONFIG_HOME/fish/completions/acme.fish` | nothing |
| PowerShell | `$XDG_CONFIG_HOME/powershell/completions/acme.ps1`, or `~/Documents/PowerShell/Completions/acme.ps1` on Windows | the file must be dot-sourced from the profile |

Per-user paths throughout. A CLI that installed into `/usr/share` would be asking for
privileges it has no business having, and would leave a file that no uninstall knows about.
zsh and PowerShell need a line added by hand, and `--install` prints exactly which line —
writing a file that silently does nothing is the failure people lose an afternoon to.

The second command is the one a script calls on every keypress. It is `Hidden`: someone
reading `acme completion --help` is choosing a shell, and a command addressed to a shell is
noise in that list. It answers to `--help` itself, and to `--json`.

## Why the script is dynamic and tiny

Most frameworks *generate* a completion script: they walk the command tree at build time and
emit a shell function containing every command, option, and value as literal text. That is
exactly the compile-time binding this framework exists to remove. A generated script freezes
the command set at generation time, so a command a plugin registers at runtime is invisible
to it, and every plugin install would have to regenerate and reinstall a shell file.

So the script this framework emits contains **no command names at all**. It is a hundred lines
of glue whose only job is to hand the line to the program and paste back what it says:

```bash
_respect_completion_acme()
{
    local IFS=$'\n'
    local line=${COMP_LINE:0:$COMP_POINT}
    lines=($(acme completion complete -- "$line" 2>/dev/null))
    ...
}
```

Every candidate is produced by a live process against a live catalog — a fresh
`GetCatalogAsync` snapshot per keypress, so a plugin loaded a second ago completes. The shell
file is written once and never again; it does not even mention the program's commands, so it
cannot go stale.

The cost is one process launch per keypress-that-completes, which is the same cost `git`,
`kubectl`, `gh`, and `docker` already pay, and the reason all four moved to this shape.

## The request

```csharp
public sealed record CompletionRequest
{
    public required CommandCatalog Catalog { get; init; }
    public ImmutableArray<string> Words { get; init; }   // after the program name
    public ParserOptions? Parser { get; init; }
    public bool IncludeHidden { get; init; }

    public static CompletionRequest ForLine(CommandCatalog catalog, string line, int? position = null);
}
```

`Words` is the canonical form: the command line **after the program name**, its last element
being the word being completed — possibly empty, when the cursor sits after a space.
`["build", "--out"]` means `acme build --out‸`; `["build", ""]` means `acme build ‸`. An empty
`Words` is treated as `[""]`: the cursor is at the first word.

`ForLine` is the bridge from a raw line, and it is what the shipped commands use, because a
shell hands over a line and a cursor offset. It splits on unquoted whitespace, honours single
and double quotes and backslash escapes, drops the leading program name, and appends an empty
word when the line ends in a separator. It is documented as approximate: it is exact about where words
begin and end, and does nothing a shell does *afterwards* — no variable expansion, no globbing,
no command substitution — because a word being typed is usually not expandable yet, and
guessing what `$(…)` would produce is not a service anybody asked for. A host that already has
words — a GUI palette, a REPL that tokenizes for other reasons — should build `Words` directly
and skip it.

`CompletionLine.Split` is public for the same host, and reports one thing the request does not
carry: `QuoteCharacter`, the quote the cursor is inside, or `'\0'`. An unterminated quote is the
normal state of a half-typed path with a space in it, so it is reported rather than treated as
a syntax error, and a caller that re-quotes its own candidates needs to know which quote is
already open.

`Parser` is nullable and defaults to the parser's own defaults; the `complete` handler passes
the application's `ParserOptions` so that abbreviation resolution and `PosixlyCorrect` mean
here what they mean in a real run.

## What is being completed

Read in order; the first rule that matches decides. `word` is the last element of `Words`,
`context` is everything before it. Routing over `context` uses the same `CommandRouter` a real
run uses, so a subcommand mounted by a plugin behaves identically here.

| # | Condition | Candidates |
|---|---|---|
| 1 | `context` contains a bare `--` | operand values only; never options |
| 6 | the previous word is an option that takes a value | that option's values |
| 2 | `word` is `--name=partial` | values of `--name`, each item spelled `--name=value` |
| 3 | `word` starts with `--` | long option names, `--` included, prefix-matched; `--no-x` for negatable options |
| 4 | `word` is exactly `-` | short forms first, then long forms |
| 5 | `word` matches `-[A-Za-z0-9]+` | if the last letter takes a value, that option's values, the bundle preserved as a prefix; otherwise nothing |
| 7 | otherwise | subcommands, then the values of the operand at that position |

Rule 6 is numbered after the dash rules and evaluated before them, which is not an oversight.
`acme --output -‸` is a value position: `--output` is waiting, and a value may perfectly well
begin with a dash. Checking the dash first would offer option names where only a value is
legal, and the parser would then reject what completion had proposed. The numbering follows
how the rules read; the order follows what the line means.

Rule 7 deliberately does **not** offer options. A bare `acme ‸` that answers with thirty
flags has buried the five subcommands that are the actual next step, and a user who wants a
flag types `-` first — which is rule 4, one keystroke away. Rule 5 stops rather than trying to
extend a bundle with more flags: `-vj‸` could reasonably mean four different things, and a
completion that guesses wrong costs more than one that declines.

Rules that hold everywhere:

- **Hidden is never offered**, exactly as help never lists it, unless `IncludeHidden` is set.
  A hidden option is not a secret, but a completion list is a menu, and a menu is a
  recommendation.
- **A non-repeatable option already present in `context` is not offered again.** It cannot be
  used twice, so offering it a second time is offering a usage error.
- **Deprecated commands are offered**, with `(deprecated)` in the description. Someone with a
  script that still calls it needs to be able to type it; the annotation is where they learn
  to stop.
- **A command that lost a name collision is offered under its qualified name**, `acme:build`,
  with `(shadowed)` in the description. The bare name would insert something that resolves to
  the winner instead, and offering nothing at all would leave a command the parser dispatches
  with no way to discover that it exists. The two entries usually have near-identical summaries
  — that is why they collided — so the marker is what stops the pair reading as one duplicated
  line. A colon is a word-break character in bash; the generated script handles that.
- **A negatable option is offered as two lines**, `--color` and `--no-color`, rather than as
  help's `--[no-]color`: a menu entry has to be insertable verbatim. `--no-color` is described
  by negating the summary — "Colorize output." becomes "Do not colorize output." — with the
  first word left capitalised when it is an acronym or a name, because lowercasing "SSL" reads
  worse than the stiff sentence it saves.

## Where a value's candidates come from

For an option or an operand, in order, first non-empty wins:

1. `AllowedValues` — free, already in the descriptor, and already the thing the parser
   validates against. An enum-shaped option completes with no extra declaration.
2. `CompletionHint`:
   - `Values` — the fixed list.
   - `File` / `Directory` — no candidates; the `Files` / `Directories` directive is set
     instead, and `FilePattern` rides along. The engine performs no I/O, and the shell is
     already better at paths than we would be: it knows the quoting, the `~`, and the
     cursor.
   - `Command` — the `Commands` directive; the shell completes from `PATH`.
   - `Custom` — a `CompletionContext` in `PendingProvider`, naming the provider and carrying
     the partial word plus everything else already on the line. Resolved a layer up (see
     below), not here.
3. The declared value type: `path` sets the `Files` directive, `bool` offers `true` and
   `false` when the option takes an explicit value. Everything else offers nothing.

`path` yielding files rather than directories is a guess we make once and let the author
correct: `-o DIR` is a path whose values are directories, and only the author knows that.
`CompletesDirectories()` on the builder says so in one call.

## Directives

The result carries flags rather than candidates for anything the shell does better:

| Flag | Value | Meaning to the script |
|---|---|---|
| `Files` | 1 | add filename completion, filtered by the pattern when one is given |
| `Directories` | 2 | add directory completion |
| `Commands` | 4 | add executables on `PATH` |
| `KeepOrder` | 8 | the order is meaningful; do not sort |
| `NoSpace` | 16 | do not append a space after inserting — the value is a prefix, not a word |
| `Error` | 32 | completion failed; do nothing at all |

They are opt-in, which inverts the usual arrangement. Bash's default is to fall back to
filenames whenever a completion function returns nothing, and that default is the single
biggest reason completions feel broken: `acme --jsn<TAB>` offering the files in the current
directory is worse than offering nothing, because it looks like an answer. The generated
scripts therefore turn the fallback off and add it back only when `Files` says to.

`KeepOrder` is set always. Items come out in declaration order — subcommands as help lists
them, then options as declared — because that order is the author's grouping and alphabetical
order is a lossy sort of it. Bash sorts regardless; zsh, fish, and PowerShell do not.

`NoSpace` is reserved in 0.1: the engine never sets it, because every candidate it produces is
a whole word. All four scripts honour it, so a host that grows a case for it needs no change
to the shell side.

## The protocol

```
$ acme completion complete -- "acme "
build	Compile the project.
clean	Delete build output.
:8
```

One candidate per line as value, a tab, and a description; then a trailer line beginning with
a colon. The description is the same `Summary` help renders — one source, so the two cannot
disagree. The trailer is `:` followed by the directive bits as a decimal, optionally followed
by a tab and the filename glob:

```
:9	*.csproj
```

The trailer is last rather than first so a writer can stream candidates before it knows the
directives, and its absence means the program died mid-answer: every script treats a missing
or unparseable trailer as `Error` and does nothing, because half a list is not a list.

A line-oriented text format rather than JSON because the consumer is a shell function, and
requiring `jq` to press Tab is not a dependency a CLI gets to impose. Every one of these
shells can cut a field on a tab and read a last line, and none can parse JSON unaided; a
protocol needing a parser would put that parser in four scripts in four languages. `--json`
still works on `complete`, for a GUI and for tests, and produces the ordinary envelope with
`items`, `directives`, `filePattern` and the routed `command` path in `data`. All four are always
present, per the rule in [json-output.md](json-output.md): `filePattern` is `null` when no glob
applies, and `command` is `[]` when the line has not reached a command yet — which is the case for
`acme <TAB>`, the completion that happens most.

Two details that are load-bearing:

- **The line is passed after `--`.** `acme completion complete -- --js` needs `--js` to arrive
  as an operand rather than as a flag of the program's own, and `--` is already exactly that
  instruction. No special case in the parser.
- **The exit code is zero even when the answer is nothing**, or when the line does not route.
  Whether a completion succeeded is carried by the trailer. A non-zero exit would tell the
  shell the program is broken, when the truth is that the line is unfinished.

`--position N` completes as though the cursor were at that offset. The generated scripts do
not use it — each truncates the line itself, because every shell hands the cursor over
differently and truncation is the one operation all four can do — but a host embedding the
protocol has a cursor and not a truncated line, and hand-testing a misbehaving script is much
easier when the position is a flag.

## Custom providers

`CompletionKind.Custom` names a provider the **host has registered**:

```csharp
sealed class BranchProvider : ICompletionProvider
{
    public string Name => "branches";

    public ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
        CompletionContext context, CancellationToken cancellationToken) => …;
}

application.AddCompletion([new BranchProvider()]);
```

Registering it is half the job. What points an option or an operand at it is one call on the
declaration, the custom counterpart of `CompletesFiles("*.csproj")`:

```csharp
.Option("branch", o => o.Short('b').Takes(ValueTypeRef.String).CompletesWith("branches"))
```

The string is the provider's `Name`. `CompletesWith(name)` is shorthand for
`Completion(new CompletionHint { Kind = CompletionKind.Custom, Provider = name })`, which is the
shape the descriptor actually carries and the one to write when a descriptor is being built as
data rather than through the builder.

It does not name a command to spawn. The distinction matters because a descriptor can arrive
from outside the process — that is the door the whole design leaves open — and a hint that
spawned what it named would turn "a plugin declared a command" into "pressing Tab runs a
string that came over a socket." Resolution by name against a table the host built keeps the
authority where it already was: the host chose to load the plugin, and the host chooses which
providers exist. A name no provider answers to completes to nothing.

This narrows what `CompletionHint.Provider` meant when M1 wrote it down ("the command to
run"). The wire shape is unchanged — it is still one string — so nothing serialized needs to
move; only what the string is looked up in.

The pure engine cannot run a provider, so it does not: `CompletionEngine.Complete` returns the
request in `PendingProvider`, and `CompletionService.CompleteAsync` — the impure layer, one
level up, holding the provider table — resolves it under a timeout (two seconds by default).
The same split as help's model and its renderers, and the same reason: everything that can be
a function of its arguments should be one. A provider runs inside a keypress; generous is not
a kindness there.

### What a provider is told

`CompletionContext` carries the word, the command path, which option or operand the value
belongs to, and — the part that makes a provider more than a fixed list — everything else
already typed on that line:

```csharp
public sealed record CompletionContext
{
    public required string Word { get; init; }              // the partial value, not the whole token
    public required string Provider { get; init; }
    public ImmutableArray<string> CommandPath { get; init; }
    public string? OptionName { get; init; }
    public string? ArgumentName { get; init; }
    public ImmutableArray<CompletionValue> Values { get; init; }

    public CompletionValue? GetOption(string name);
    public CompletionValue? GetArgument(string name);
}
```

Which is what makes the second line here answerable at all:

```
mods enable so<TAB>                        →  sodium, sonic-visuals, sodium-extra
mods enable --category performance so<TAB>  →  sodium
```

```csharp
var category = context.GetOption("category")?.Value;   // "performance"
```

Two lookups rather than one dictionary because option names and operand names live in separate
namespaces — one command may declare both a `--target` option and a `target` operand — so a
name-keyed dictionary could not say which was meant.

The values are **text**, and only what was typed. A half-finished line may not convert, and
completion has no channel to report that it did not; and applying environment variables,
configuration, or declared defaults — everything binding applies — would make the same
keystroke on the same line answer differently on two machines, which is the one thing a
completion must never do, because nobody can debug it.

- A flag arrives present with no value: presence is the whole of what it says.
- `Negated` tells `--no-cache` from `--cache`. Presence alone would read the first as the second.
- Every occurrence of a repeatable option is kept, so a provider can decline to offer what has
  already been chosen. `Value` is the last one — the same last-wins rule binding applies.
- What is being completed is *not* in `Values`: the word is `Word`, and what it belongs to is
  `OptionName` or `ArgumentName`.

`Word` is the value, never the whole token: `--branch=ma` and `-bma` both ask about `ma`. The
answer is respelled with `CompletionResult.PendingPrefix` (`--branch=`, `-b`) so that inserting
a candidate does not overwrite the option it belongs to. `CompletionService` applies it; a host
that resolves `PendingProvider` itself has to apply it too.

`CompletionContext` compares structurally — `CommandPath` and `Values` element by element — so a
context that arrived as JSON equals one built in code, without which a provider could not cache
an answer across processes. It is registered in `CommandModelJson` for the same reason: the
question has to survive leaving the process, and under native AOT the reflection serializer is
not there to fall back on.

## The generated scripts

Four files, checked in as text with `%COMMAND%` and `%FUNCTION%` substituted, not assembled from
parts: a script built out of fragments is a script nobody can read in review, and these are the
files most likely to be read by someone debugging their shell at midnight. The program name is
**validated** against `^[A-Za-z0-9][A-Za-z0-9._-]*$` rather than escaped, at `AddCompletion` time
rather than when a script is asked for, so a name that cannot safely go into a shell script fails
at startup.

Each does the same three things: truncate the line at the cursor, call `completion complete`, and
translate the trailer into its shell's idea of "also add files" and "do not add a space". Getting
that right took more shell forensics than it should have; the findings are in
[completion-internals.md](completion-internals.md).

| Shell | Verification |
|---|---|
| bash | Executed. `BashScriptTests` runs the rendered script in real bash against a stub program and asserts `COMPREPLY`; it skips where bash is absent. |
| zsh | Run by hand in real zsh. No automated test: `compadd` cannot run outside a completion widget. |
| fish, PowerShell | **Preview.** Reviewed and patched by inspection only — neither shell has been run. Using one prints `RCL3005` to standard error. |

Preview here means the script may change shape without a major version bump; see
[versioning.md](versioning.md). It does not mean generated differently — all four come from the
same engine and speak the same protocol.

`samples/Sample.Cli` (`acme`) is the host these were exercised against, and doubles as proof that
`AddCompletion` needs nothing but the public registry surface a plugin would use.
