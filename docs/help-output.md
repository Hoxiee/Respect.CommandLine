# Help output

Help is a pure projection of the catalog. `HelpModel.For(descriptor, path, globals)` is a
function of its arguments and nothing else: no terminal probing, no environment, no clock.
The width to wrap at is passed in. This is what makes help snapshot-testable, and it is also
what lets a GUI shell reuse the same model to render a command palette entry.

Two renderers consume it, and they are deliberately unlike each other:

| Renderer | Input | Contract |
|---|---|---|
| `TextHelpRenderer` | `HelpModel` | a layout for people; may change in a minor release |
| `JsonHelpRenderer` | the **descriptors**, not the model | stable under semver, validated against `docs/schema/command-descriptor.schema.json` |

JSON help serializes descriptors rather than the help model on purpose. A machine consumer
wants the command's contract — the same shape it would receive over IPC — not our prose
layout. If `--help --json` emitted the help model, the published schema would describe our
renderer, and every improvement to the human output would be a breaking change.

## Sections

Order is fixed. A section is omitted entirely — heading included — when it has no content.

1. `NAME` — `full path - summary`. Hyphen-minus and single spaces, as man(1) writes it.
2. `SYNOPSIS` — see below.
3. `DESCRIPTION` — `Description ?? Summary`. When `Visibility` is `Deprecated`, the first
   paragraph is `Deprecated: <DeprecationMessage>`, so that it cannot be missed and cannot
   be mistaken for part of the command's own prose.
4. `COMMANDS` — subcommands, name and summary. Before `OPTIONS`, because for a group command
   the subcommand list is the content and the options are the footnote.
5. `ARGUMENTS` — operands, in declaration order.
6. `OPTIONS` — the command's own options.
7. `GLOBAL OPTIONS` — inherited options that this command does not shadow. A separate section
   because they are not part of this command's contract: they belong to whoever assembled the
   application, and a plugin author reading their own command's help should be able to see
   which lines they are responsible for.
8. `ENVIRONMENT` — every non-hidden option that declares an `EnvironmentVariable`, as
   `NAME  Supplies --option when it is not given on the command line.` The sentence states the
   precedence rather than just the link, because "sets" invites the reader to think the variable
   wins. Derived from the model, so it cannot drift from what the binder actually reads.
9. `EXAMPLES` — `Examples`, each as the command line followed by its description.
10. `EXIT STATUS` — `0` success, `1` failure, `2` usage error, `130` cancelled. Identical for
    every command, because a caller writing a script must not have to check per command.
11. `SEE ALSO` — emitted only when `Metadata` carries a `seeAlso` key (comma-separated). The
    model has no field for it; this is the documented use of the extension point that keeps
    such additions serializable.

Hidden options and hidden commands appear in no section, and in JSON help only when the caller
explicitly asks for them — hidden means hidden in both renderings, because an option a person
cannot find in `--help` but a script can read out of `--help --json` is hidden from exactly the
wrong audience. Operands cannot be hidden and the model gives them no way to be: an operand is
identified by position, so concealing one would leave a synopsis that does not describe how to
invoke the command.

## SYNOPSIS

The notation is POSIX XBD §12.1 *Utility Argument Syntax*: brackets mean optional, an
ellipsis means repeatable, and an uppercase word stands in for a value (man(1) italicizes it;
plain text cannot, and uppercase is the established substitute).

One line per invocation shape:

```
util [options] -o FILE [FILE...]
util [options] COMMAND [ARGS]...
```

The second line appears when `Subcommands` is non-empty. The first always appears — a group
command still accepts `--help`.

**Required options are enumerated; optional ones collapse to `[options]`.** This departs from
§12.1, which enumerates every option, and the reason is specific to this framework: a command
inherits an unbounded set of global options from whichever host loaded it, so exhaustive
enumeration would make every synopsis a wall of brackets that changes shape when an unrelated
plugin loads. What the synopsis owes the reader is the *shape of a valid invocation*, and that
shape is determined by the required options and the operands. The rest is a list, and a list
belongs in `OPTIONS`.

Per-option rendering differs between the two places on purpose:

- In `OPTIONS`, **both** forms appear and the metavar hangs off the long one —
  `-o, --output=FILE`. The metavar is written once because it is one value, and it goes on the
  long form because that is where the `=` lives.
- In `SYNOPSIS`, the short form is preferred when a `Short` exists, with the value spaced:
  `-o FILE`. Otherwise the long form: `--output=FILE`.

The value suffix, shared by both:

- `Arity.MaxValues == 0` → no metavar; the option is a flag.
- Exactly one value → ` FILE` spaced after a short form, `=FILE` after a long one.
- Optional value → `-p[WHEN]`, `--pager[=WHEN]`. Never spaced, because the parser only takes
  an optional value when it is attached; a spaced form in the help would document a syntax
  that does not work.
- `MaxValues > 1` → an ellipsis on the metavar: `--exclude=GLOB...`.
- `Repeatable` → in the synopsis the ellipsis goes outside the group, `[-t TAG]...`; in
  `OPTIONS` it is an annotation instead, so the tag stays readable.
- `SupportsNegation` → the `OPTIONS` tag reads `--[no-]color`; the synopsis shows the positive
  form only.
- `Required` → no brackets in the synopsis.

## Annotations

Facts that belong to an entry but not to its prose are appended to the summary in square
brackets, in this order, and only when declared: `[required]` or `[optional]`,
`[repeatable]`, `[values: a|b]`, `[default: x]`, `[env: NAME]`, `[since: 1.2]`,
`[deprecated]`, `[shadowed]`. The order is fixed so that a snapshot diff shows a changed fact
rather than a reshuffle.

`[values: …]` is suppressed when the allowed values are already inlined as the metavar — the
same fact twice on one line reads as two facts.

Metavar resolution, first hit wins:

1. `ValueName`.
2. `AllowedValues`, inlined as `always|auto|never`, when there are at most four of them and
   the alternation is at most 20 characters. Showing the values beats naming them.
3. A default per value type: `string` → `VALUE`, `path` → `FILE`, `int`/`long` → `N`,
   `double`/`decimal` → `NUM`, `bool` → `BOOL`, `guid` → `UUID`, `datetime` → `TIME`,
   `dateonly` → `DATE`, `timespan` → `DURATION`, `uri` → `URL`.

An operand's metavar is `ValueName ?? Name`, uppercased with `-` replaced by `_`. Its arity
becomes notation: `MinValues` copies unbracketed, a larger `MaxValues` adds `...`, and
`MinValues == 0` brackets the whole thing — `FILE`, `FILE...`, `[FILE]`, `[FILE...]`,
`SOURCE DEST`.

**Mutually exclusive groups are not synthesized.** §12.1 would write `[-g|-l|-n]`, but the
model states conflicts pairwise, and reconstructing groups from pairs means computing maximal
cliques to produce notation for a case the model cannot fully express anyway — there is no
"exactly one of these is required" construct. `ConflictsWith` is stated in `OPTIONS` instead,
as a sentence. Recorded as a deviation rather than smoothed over.

## Layout

- Width is the caller's, clamped to `[20, 80]`. The application resolves it from `COLUMNS`
  and passes it in; the renderer does not read the environment. An unparsable or absent value
  is 80.
- Headings sit at column 0. Every body line is indented two spaces.
- One blank line between sections; none before the first, none after the last. The output ends
  with exactly one newline, and no line carries trailing whitespace. These are assertions
  rather than politeness: they are what makes a snapshot diff mean something.
- Prose paragraphs are reflowed, with a blank line between them, and runs of internal
  whitespace collapse to one space — the text is being rewrapped anyway.
- Synopsis lines wrap with a hanging indent of four, so a continuation starts at column 6 and
  cannot be mistaken for another invocation form. No blank line between them.
- Definitions align at one description column: `min(30, 2 + widest tag + 4)`. A tag that would
  reach or pass that column puts its description on the following line at the description
  column, rather than pushing the column out for every other entry.
- The tag is `ShortForm + ", " + Term`. When some entry in a section has a short form and
  others do not, the others pad by four, so long options stay aligned under short ones. When
  no entry in the section has one, nothing pads.
- Annotations follow the summary on the same line, each bracketed, single-spaced:
  `Where to write the result. [default: -] [env: OUTPUT]`. Annotations alone when there is no
  summary; the tag stands alone when there is neither.
- Wrapping breaks on spaces only, never inside a word; continuation lines keep the
  indentation of their entry. Blank lines in `Description` survive as paragraph breaks.
- No trailing whitespace on any line, exactly one trailing newline at the end. These are
  assertions, not politeness: they are what makes a snapshot diff mean something.
- The renderer emits no ANSI at all in 0.1. `NO_COLOR` is therefore honoured by construction,
  and colour stays a decision for the output layer, where the terminal is already known.

## JSON help

`--help --json` writes the standard output envelope, not a second machine format. One
machine contract is the whole point of having one.

```json
{
  "schemaVersion": "1",
  "command": "build",
  "status": "success",
  "exitCode": 0,
  "data": {
    "contractVersion": "1.0",
    "path": ["build"],
    "command": { "id": "respect.build", "name": "build", "options": [], "arguments": [] },
    "globalOptions": [],
    "shadowed": []
  },
  "diagnostics": []
}
```

`JsonHelpRenderer` builds `data` and nothing more: `Document(request)` returns that object as a
`JsonNode`, and the output layer wraps it. `status`, `exitCode` and `diagnostics` are facts
about a run, not about a command, and help has no business asserting them.

`data.command` is a `CommandDescriptor` **with the catalog subtree projected into its
`Subcommands`** — that is, `CatalogCommand.ToDescriptor()`, which M2 already provides. This
matters: the catalog tree is assembled from contributions and their `ParentPath`, so a command
mounted by a plugin inside another plugin's command is not present in anyone's inline
`Subcommands`. Projecting the subtree is what makes the output a single self-describing
document — the same document a process on the other end of a pipe could have sent, which is the
property the whole design exists to preserve.

The same projection feeds the text renderer's `COMMANDS` section, so a mounted subcommand is
listed for a person exactly when it is listed for a machine.

`data.shadowed` carries what the projection cannot. When two sources claim one name the loser
stays invocable as `source:name`, but a descriptor has nowhere to put it: two subcommands cannot
share a name in `Subcommands`, and `glow:scan` is not a legal command name. So `ToDescriptor()`
drops it and `shadowed` lists it separately — flat, since nesting each entry at its place in the
tree would recreate the collision, with a `path` relative to `data.path` and the
`qualifiedName` a user actually types:

```json
"shadowed": [
  {
    "qualifiedName": "glow:scan",
    "path": [],
    "id": "glow.scan",
    "sourceId": "glow",
    "command": { "id": "glow.scan", "name": "scan", "summary": "Scan for lamps." }
  }
]
```

The key is always present, empty in the ordinary case, per the envelope's rule that a promised
key does not come and go. Direct children of the documented command — those with an empty
`path` — are also listed in the text renderer's `COMMANDS`, annotated `[shadowed]`, under the
qualified name. A command the parser will dispatch and help will not mention is the one
divergence a single shared model exists to rule out, so both renderings show it.

Aliases of a shadowed command are not listed. A collision is between names, and nothing at this
layer knows which of its aliases survived one.

Serialization is **not** re-specified here. `JsonHelpRenderer` uses
`CommandModelJson.Options` / `IndentedOptions`, the canonical format pinned in M1: camelCase
names, enums as camelCase strings, nulls and empty collections omitted, and the three value
wrappers written as plain strings — `CommandId` and `ValueTypeRef` as themselves, `Arity` in
range notation (`"0"`, `"1"`, `"0..1"`, `"1..*"`). A second set of options for help output
would be a second contract, and the point of serializing descriptors is that there is only one.

The one consequence worth restating for a consumer: **absent means empty.** A descriptor with
no options omits `options` entirely. The model normalizes a default `ImmutableArray<T>` to
empty on the way in, so absent and empty are indistinguishable inside the model too — the wire
format matches the model rather than padding it. A reader must default a missing array to
empty, never treat it as unknown.

`--version` follows the same split: `name version` as text, and as JSON an envelope whose
`data` is `{name, version, contractVersion}` — the contract version is there so a plugin host
can ask a binary what it speaks without loading it.
