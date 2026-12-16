# Contributing

```sh
dotnet build                                        # 0 warnings, or it fails
scripts/test.sh
dotnet format --verify-no-changes
```

`global.json` pins the SDK. Warnings are errors everywhere under `src/`, and CI runs all three of
the above plus a native-AOT publish and the package gate below.

## What this project is opinionated about

Read [docs/architecture.md](docs/architecture.md) first — the design is one idea carried all the
way through, and a change that quietly breaks it is the one kind of change that will be turned down
on principle rather than on detail:

- **A descriptor is data.** No delegates, no `System.Type`, no `Func<>` on any model type. If a
  feature seems to need one, it belongs beside the descriptor, not in it.
- **The parser is pure.** No I/O, no environment, no clock. Completion works only because of this.
- **Handlers never touch `Console`.** Prose through `IOutput`, data through `AddData`/`SetData`.
- **No runtime dependencies.** BCL only, in every shipping package. Analyzers and build-time source generators are fine; they do not become runtime dependencies.
- **Trim and AOT clean.** No reflection on a path a command can reach. `IsAotCompatible` is on and
  CI publishes a native binary to prove it.

## Tests

Every behaviour change needs one, and the useful ones tend to be table-driven. The test projects
cover unit tests per component, `Conformance.Tests` for the POSIX and GNU rules as a table,
`Completion.Tests` (including live bash, zsh, fish, and PowerShell script tests),
`Process.Tests` for the stdio transport, `Typed.Tests` for generated declarations and binders,
`Mcp.Tests` for the MCP projection, JSON-RPC protocol, resources, and tool invocation,
`Mcp.AspNetCore.Tests` for the Streamable HTTP transport, `Analyzers.Tests` for the Roslyn
analyzer and code fixes, `Testing.Tests` for the test host and assertions, `Migration.Tests` for
the System.CommandLine migration scanner and CLI, and `Integration.Tests`, which drives the actual
sample host end to end. `scripts/mcp-conformance/run.sh` separately drives a real sample over
stdio with the pinned official MCP SDK.

If you are changing the parser, add the case to the conformance table rather than writing a new
test class — that table is what makes the framework's POSIX claim checkable.

## Public API changes

The build fails with `RS0016` on any new public member until you list it in the project's
`PublicAPI.Unshipped.txt`. That is deliberate: it puts the change in the diff, where it can be
discussed. The exact line the analyzer wants is in its error message.

See [docs/versioning.md](docs/versioning.md) for what counts as breaking — it covers the plugin
ABI, the `--json` envelope and the diagnostic codes as well as the .NET API.

## Style

`.editorconfig` decides; `dotnet format` applies it. Two things it cannot check:

- **Comments say why, never what.** A comment restating the code is noise. A comment recording the
  reason a line is surprising is the most valuable thing in the file. There are a lot of the second
  kind here.
- **Diagnostics are for a person mid-task.** Say what was wrong and what to do. Never blame.

## Release checks

Every package carries the root README; library, tool, and migration packages also ship a `.snupkg`
symbol package (Templates and the build-time-only Analyzers package do not). Before tagging a
release:

```sh
scripts/verify-pack.sh
dotnet restore Respect.CommandLine.slnx
dotnet pack Respect.CommandLine.slnx -c Release -p:ContinuousIntegrationBuild=true --output artifacts
scripts/release-preflight.sh --packages-dir artifacts
dotnet publish samples/Sample.Aot -c Release
```

`scripts/verify-pack.sh` packs into a temporary directory and fails if a package is missing, lacks
its README, or depends on a project that was not packed. Tag releases run through
`.github/workflows/release.yml`: tests, format, package verification, mandatory NuGet signing,
preflight, SBOM, provenance attestations, NuGet Trusted Publishing, and the GitHub release. See
[docs/releasing.md](docs/releasing.md) for the required secrets/policies and maintainer checklist;
`ci.yml` handles branch/PR verification only.

## Reporting a bug

The command line you typed, what you expected, what happened. `--json` output helps; it contains
the diagnostic codes. For a completion bug, name the shell and its version, and paste what
`app completion complete -- "<your line>"` prints — that separates an engine bug from a script bug.
