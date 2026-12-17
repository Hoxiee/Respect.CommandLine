# Help output

Help is generated from the command model. The text renderer is for people; `--help --json`
returns the descriptors and is the machine contract.

```text
USAGE
  acme build [OPTIONS] -c <FILE> <PROJECT>

DESCRIPTION
  Compile a project.

ARGUMENTS
  PROJECT    Project to compile.

OPTIONS
  -j, --jobs=N    Number of parallel jobs. [default: 1]
```

## Text help

Sections appear in this order and are omitted when empty:

1. `USAGE`
2. `DESCRIPTION`
3. `COMMANDS`
4. `ARGUMENTS`
5. `OPTIONS`
6. `INHERITED OPTIONS`
7. `GLOBAL OPTIONS`
8. `ENVIRONMENT`
9. `EXAMPLES`
10. `EXIT STATUS`
11. `SEE ALSO`

The usage line shows the shape of a valid invocation:

- `[OPTIONS]` collapses every optional option into one token — a command inherits an unbounded set
  of globals from whichever host loaded it, so enumerating them would make the line a wall of
  brackets that reshapes itself when an unrelated plugin loads;
- required options are enumerated explicitly, preferring the short spelling (`-c <FILE>`);
- operands and option values are wrapped in angle brackets (`<PROJECT>`, `<FILE>`), so they read as
  "put something here" rather than as literals;
- `...` means a repeatable value or operand (`<FILES>...`), and `[ ]` an optional one (`[<FILE>]`);
- a subcommand group is a single line ending in `<COMMAND>` (`acme repo [OPTIONS] <COMMAND>`); the
  validator forbids a command owning both subcommands and operands, so a group never carries
  operands.

This is a deliberate deviation from XBD 12.1 (which would enumerate every optional option); see the
note in `HelpModel.Usage`. The angle brackets are a usage-line convention only: the `OPTIONS`
section keeps the bare metavar (`--output=DIR`).

Options show both short and long spellings when available (`-o, --output=DIR`). Optional option
values are attached (`--pager[=WHEN]`), matching the parser. Required options are shown without
brackets. Annotations such as `[required]`, `[repeatable]`, `[recursive]`, `[secret]`,
`[effects: file-read, network]`, `[default: 1]`, `[env: OUTPUT]`, `[values: a|b]`, and `[deprecated]`
come from the descriptor. A secret option or argument whose default is declared shows
`[default: [REDACTED]]` rather than the default value.

Commands in a `COMMANDS` section may be ordered and grouped with `Group`/`Order` metadata. Group
siblings sort by group name and order stamp while preserving declaration order for ties; entries
carry `[group: …]`, `[read-only]`, `[effects: …]`, and `[payload: …]` annotations when declared.
Width calculations use display cells rather than UTF-16 code units, so CJK, emoji and combining
marks align correctly.

`OPTIONS` lists only what the command itself declares. A recursive option inherited from an
ancestor is listed under `INHERITED OPTIONS`, with its `[recursive]` annotation, so a reader can
tell it came from the parent; `--help --json` exposes the same split through
`data.inheritedOptions`. A command that redeclares an inherited option keeps its own declaration.

Text help is deterministic and suitable for snapshots. The renderer receives its width from the
application and performs no terminal or environment I/O of its own. Descriptor prose, headings,
annotations, usage/version text, and examples are escaped for terminal control characters as
`\uXXXX` (including U+2028 and U+2029); only the theme's own ANSI styling is emitted raw, and
handler-authored `IOutput` writes are left untouched.

Hidden commands and options are omitted. Commands that lost a name conflict are shown under their
qualified spelling, such as `vendor:build`, with a `[shadowed]` marker.

## Presentation: colour and hiding

Which sections a reader sees and whether help is coloured is host policy, set once on
`ApplicationOptions.Help`. It governs the human text only — `--help --json` is a machine contract
and always carries every section.

- **Hiding sections.** `HelpOptions.HiddenSections` names sections to drop whole — heading and body
  — by stable identity (`HelpSectionId`), so a host can trim the terse terminal help without
  touching the model. `HelpOptions.Compact` is a ready-made policy that hides the reference-style
  sections a reader rarely needs mid-task: `EXIT STATUS`, `ENVIRONMENT`, and `SEE ALSO`. A reader
  chasing one of those still finds it in `--help --json` and in generated reference docs. Hiding is
  a render-time trim: the `HelpModel` is unchanged, so every model consumer still sees all sections.
- **Colour.** `HelpOptions.ColorMode` defaults to `Auto`, which colours only when the run's output
  can show it — the same decision as everything else, so a redirected stream, `NO_COLOR`,
  `TERM=dumb`, or `--no-color` each disable it. `Always` and `Never` override that. `HelpTheme`
  holds the palette; the default styles headings, option short forms, and definition terms in the
  eight base colours plus bold, so it respects a user's chosen palette rather than pinning RGB.
- **Heading colon.** `HelpOptions.HeadingsEndWithColon` chooses whether each heading is followed by
  a colon (`USAGE:` rather than `USAGE`). Default `false`. The colon sits on the heading's own line,
  so it shifts no column the layout measured and is independent of colour.

Colour is an additive layer over the deterministic text. `HelpTheme.None` — the default when colour
is off — emits output byte-for-byte identical to the uncoloured layout, and only fixed-width tokens
(headings, terms, short forms) are ever styled, so an escape sequence is never miscounted as a
visible column. That is what keeps snapshots meaningful: stripping the ANSI from a coloured render
reproduces the plain one exactly, at every width.

A host that renders a `HelpModel` itself passes a `TextHelpOptions` (width, theme, hidden sections)
to `TextHelpRenderer.Render`; `HelpOptions.Resolve(width, supportsColor)` produces one from the
policy and the run's actual capability.

## Custom renderer

A host that wants its own terminal layout sets `HelpOptions.Renderer` once on
`ApplicationOptions.Help`:

```csharp
var options = new ApplicationOptions
{
    Name = "acme",
    Version = "1.0.0",
    Help = HelpOptions.Compact with
    {
        Renderer = context =>
        {
            if (context.Catalog.HasErrors)
                return false; // fall back to the built-in text renderer

            context.Output.Write(MyLayout.Render(context.Model, context.Output.Width));
            return true;
        },
    },
};
```

The hook receives a `HelpRenderContext` with the resolved `HelpRequest`, the built `HelpModel`,
the run's `IOutput`, application options, the immutable `CommandCatalog`, and two flags: `IsRoot`
and `IsExplicitHelp`. The latter distinguishes a bare invocation's default root page from an
explicit `--help`/`-h` request, so a host can draw a landing page or a directory page without
re-routing the command line.

Returning `true` means the renderer wrote the page; returning `false` falls back to
`TextHelpRenderer` and the built-in `HelpOptions.Resolve` policy. The engine still owns routing,
standard-option ownership, diagnostics, exit codes, and the bare-invocation rule. `--help --json`
is a machine contract and never calls the custom renderer. `HelpRenderContext.Output.Width` and
`SupportsColor` already reflect redirection, `--no-color`, and terminal capability, so a renderer
does not need to probe the environment again.

## Usage on error

A usage error prints its diagnostic and then the same `USAGE` block the help shows, on standard
error, so the reader sees the valid shape without asking for full help:

```text
error RCL1013: 'repo' requires a subcommand.

USAGE
  acme repo [OPTIONS] <COMMAND>

Try 'acme repo --help' for more information.
```

The `USAGE` block is taken from the command's help model and coloured through the same
`ApplicationOptions.Help` policy (heading colour and the heading-colon choice both apply), so the
error and the help agree. The `Try '… --help'` pointer appears when the framework's own help is
reachable. The diagnostic line itself is coloured too: the severity word is red for `error` and
yellow for `warning`, leaving the code and message in the terminal's own colour so the stable code
stays easy to search for. As everywhere else, colour is emitted only when the destination can show
it; a redirected stream is byte-for-byte the uncoloured form.

## Standard options

`--help`, `--version`, `--json`, and `--no-color` are injected as global options by default. A host
that owns one of those spellings, or has no version to report, selects the rest:

```csharp
new ApplicationOptions
{
    StandardOptions = StandardOptions.Help | StandardOptions.Version,
}
```

`StandardOptions.All` is the default. `InjectStandardOptions = false` remains the legacy off switch
and forces `StandardOptions.None`. A spelling that is not injected is not special: it is parsed as
an ordinary unknown option, with the usual diagnostic and suggestions. A host global option under
one of those names keeps it either way. At the command level, `help` and `version` remain reserved;
`json` and `no-color` can be declared locally and then shadow the global spelling.

## JSON help

`--help --json` writes the regular output envelope. Its `data` contains the command descriptor,
inherited and global options, the invocation path, and any shadowed commands. An abridged value
looks like this:

```json
{
  "contractVersion": 2,
  "path": ["acme", "build"],
  "command": {
    "id": "acme.build",
    "name": "build",
    "summary": "Compile a project.",
    "options": [
      {
        "name": "jobs",
        "short": "j",
        "valueType": "int",
        "arity": "1"
      }
    ],
    "arguments": [
      {
        "name": "project",
        "valueType": "path",
        "arity": "1",
        "isRequired": true
      }
    ]
  },
  "inheritedOptions": [
    { "name": "verbose", "short": "v", "recursive": true }
  ],
  "globalOptions": [
    { "name": "help" },
    { "name": "json" }
  ],
  "shadowed": []
}
```

The command subtree is projected from the resolved catalog, including commands mounted with
`ParentPath`. Shadowed commands are listed separately because a descriptor cannot represent two
children with the same user-facing name. Empty arrays and other absent descriptor members follow
the canonical model serialization rules; the output envelope itself always contains all of its
keys.

Use JSON help when another process, a GUI, or a completion tool needs to inspect the available
commands. Match on stable IDs and diagnostic codes, not human-facing prose.

## Help from a catalog snapshot

A host that has serialized a `CommandCatalogSnapshot` can render the same root or command help
without constructing an application. `CreateHelpRequest` resolves the command path (aliases and
`--help` tokens included) and returns the request a live application would build; render it with
the existing help model and renderers:

```csharp
var snapshot = CommandCatalogSnapshot.Deserialize(File.ReadAllText("catalog.json"));

// Root help: empty path or --help.
var rootRequest = snapshot.CreateHelpRequest();
var rootText = TextHelpRenderer.Render(HelpModel.For(rootRequest));

// Command help: path tokens after the program name.
var commandRequest = snapshot.CreateHelpRequest(["build"]);
var commandText = TextHelpRenderer.Render(HelpModel.For(commandRequest));
var commandJson = JsonHelpRenderer.Render(commandRequest, indented: true);
```

The snapshot carries the application name, summary, description, root command identifier, and the
effective parser options, so invocation paths, global options, recursive options, `includeHidden`,
group/order sorting, aliases, hidden entries, deprecation text, and output schema metadata match the
live catalog. Text layout, colour, and section hiding remain host choices passed through
`TextHelpOptions` or `HelpOptions.Resolve`; the snapshot does not own a theme or renderer.

Use `CommandCatalogSnapshot.TryDeserialize` when the snapshot comes from untrusted or user-editable
storage: a malformed or unsupported snapshot reports `RCL2009`, and an invalid descriptor tree
reports the ordinary `RCL2xxx` diagnostics.
