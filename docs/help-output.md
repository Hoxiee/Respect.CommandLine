# Help output

Help is generated from the command model. The text renderer is for people; `--help --json`
returns the descriptors and is the machine contract.

```text
NAME
  acme build - Compile a project.

SYNOPSIS
  acme build [options] PROJECT

ARGUMENTS
  PROJECT    Project to compile.

OPTIONS
  -j, --jobs=N    Number of parallel jobs. [default: 1]
```

## Text help

Sections appear in this order and are omitted when empty:

1. `NAME`
2. `SYNOPSIS`
3. `DESCRIPTION`
4. `COMMANDS`
5. `ARGUMENTS`
6. `OPTIONS`
7. `GLOBAL OPTIONS`
8. `ENVIRONMENT`
9. `EXAMPLES`
10. `EXIT STATUS`
11. `SEE ALSO`

The synopsis uses POSIX-style notation:

- `[options]` represents optional options;
- uppercase words are value placeholders;
- `...` means repeatable values or operands;
- subcommand groups show `COMMAND [ARGS]...`.

Options show both short and long spellings when available (`-o, --output=DIR`). Optional option
values are attached (`--pager[=WHEN]`), matching the parser. Required options are shown without
brackets. Annotations such as `[required]`, `[default: 1]`, `[env: OUTPUT]`, `[values: a|b]`, and
`[deprecated]` come from the descriptor.

Text help is deterministic and suitable for snapshots. The renderer receives its width from the
application and performs no terminal or environment I/O of its own.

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

Colour is an additive layer over the deterministic text. `HelpTheme.None` — the default when colour
is off — emits output byte-for-byte identical to the uncoloured layout, and only fixed-width tokens
(headings, terms, short forms) are ever styled, so an escape sequence is never miscounted as a
visible column. That is what keeps snapshots meaningful: stripping the ANSI from a coloured render
reproduces the plain one exactly, at every width.

A host that renders a `HelpModel` itself passes a `TextHelpOptions` (width, theme, hidden sections)
to `TextHelpRenderer.Render`; `HelpOptions.Resolve(width, supportsColor)` produces one from the
policy and the run's actual capability.

## JSON help

`--help --json` writes the regular output envelope. Its `data` contains the command descriptor,
global options, the invocation path, and any shadowed commands. An abridged value looks like this:

```json
{
  "contractVersion": 1,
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
