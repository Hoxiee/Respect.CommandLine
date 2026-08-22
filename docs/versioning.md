# Versioning

The version is `0.1.0-preview.1`, set once in `Directory.Build.props`. All packages carry it.

Semver, with the usual meaning for the .NET API — and the same promise extended to four things
that are not the .NET API, because for this framework they are what callers actually depend on:

| Contract | Where it lives | Breaking means |
|---|---|---|
| The .NET public API | `PublicAPI.Shipped.txt` per project | A removed or changed member. |
| The plugin ABI | `ContractVersion.Current` | A plugin built for the old number stops loading. |
| The `--json` envelope | `OutputEnvelope.CurrentVersion` | A key removed, renamed, or retyped. |
| Diagnostic codes | `DiagnosticCodes` | A code removed, or given a different meaning. |

These move independently. Widening the plugin ABI is no reason to renumber the envelope, and a
`jq` expression should not break because plugins gained a capability. Diagnostic *messages* are
not a contract and get reworded freely; the codes beside them do not.

Adding is not breaking, in any of the four. A new key in the envelope, a new diagnostic code, a
new optional member — all minor. This is why the envelope always emits every key: a consumer that
reads `.data` never has to ask whether the key exists in the version it happens to be talking to.

## Until 1.0

`Respect.CommandLine.Abstractions` and the engine ship in lockstep. That is a convenience of 0.x,
not a promise: after 1.0 they get separate version numbers, and the contract package is expected
to sit still for a long time while the engine moves. Breaking changes in 0.x bump the minor and
are listed in [CHANGELOG.md](../CHANGELOG.md).

Anything marked preview is outside all of this. `fish` and `powershell` completion scripts are
preview today: they are produced by the same engine as `bash` and `zsh` and speak the same
protocol, but no test has driven the actual shell, so they may change shape without a major bump.
A preview command says so in its help text, in its `--help --json` metadata, and by writing
`RCL3005` to standard error when used.

## The guard

The public API is checked by the compiler, not by review. `Microsoft.CodeAnalysis.PublicApiAnalyzers`
is on for every project under `src/`, and it is an analyzer — no runtime dependency is added.

- `PublicAPI.Shipped.txt` — the surface that went out. Do not edit it by hand between releases.
- `PublicAPI.Unshipped.txt` — everything added since. New API is an `RS0016` build error until it
  is listed here.

So a pull request that changes the public API says so in its own diff. That is the whole point:
the alternative is finding out from somebody else's build six months later.

```sh
# What did this branch add to the public API?
git diff main -- '**/PublicAPI.Unshipped.txt'
```

The analyzer also enforces things that are easy to get wrong once and regret for years —
`RS0026`, for instance, rejects a second overload with optional parameters, because adding a
parameter to one of that pair silently rebinds calls that already compile.

To design an API without the baseline getting in the way, build with
`-p:EnablePublicApiAnalyzers=false`, then add the entries when the shape has settled. CI always
builds with the guard on.

## Releasing

1. Move every line of each `PublicAPI.Unshipped.txt` into the matching `PublicAPI.Shipped.txt`,
   leaving `#nullable enable` behind. Sorted, one member per line.
2. Bump `VersionPrefix`, and drop `VersionSuffix` for a stable release.
3. Write the [CHANGELOG.md](../CHANGELOG.md) entry — including any of the four contracts that moved.
4. Tag `v<version>`. CI packs on every push and pushes to NuGet only from a tag.

A one-off build can override the suffix without touching the file:

```sh
dotnet pack -c Release -p:VersionSuffix=preview.2
```
