# Versioning

This tree prepares release `1.1.0`; `1.0.0` remains the latest published release until the signed
release workflow runs. All packages are released together under the same version and
follow semantic versioning: compatible additions raise the minor version, compatible fixes raise
the patch version, and breaking changes require a new major version. Previously released overloads
are kept, not removed, so a compiled host keeps loading when the packages are updated.

Respect has five compatibility contracts:

| Contract | Version source | Breaking change |
|---|---|---|
| .NET API | `PublicAPI.Shipped.txt` | Remove or change a public member. |
| Plugin ABI | `ContractVersion.Current` | A plugin built for an unsupported contract no longer loads. |
| JSON envelope | `OutputEnvelope.CurrentVersion` | Remove, rename, or change a documented key. |
| Diagnostics | `DiagnosticCodes` | Remove a code or give it a different meaning. |
| Migration report | `respect-migrate` report `"version"` (currently `1`) | Remove, rename, or change the meaning of a documented report field. |

These versions are independent. Changing the plugin ABI does not change the JSON envelope, and
rewording a diagnostic message does not change its code. New optional members, envelope keys, and
diagnostic codes are additive; consumers should ignore fields they do not use.

Library packages target `net8.0` and `net10.0`; the source generator targets `netstandard2.0`.
Dropping a target framework is a breaking change for consumers on that runtime and follows the
same major-version rule.

## Preview features

A preview feature may change without a major version bump and reports `RCL3005` when used. No
shipped feature is currently a preview: bash, zsh, fish, and PowerShell completion are all
exercised against their real shells. The code remains reserved for a future preview.

## Plugin compatibility

A plugin declares the contract version it was built against:

```csharp
[assembly: PluginContract(ContractVersion.Current)]
```

A host should read this metadata before loading plugin types and accept only versions for which
`ContractVersion.IsSupported(version)` is `true`. A missing attribute means unknown provenance, not
version zero.

## Public API tracking

The repository uses `Microsoft.CodeAnalysis.PublicApiAnalyzers`:

- `PublicAPI.Shipped.txt` records the released surface;
- `PublicAPI.Unshipped.txt` records additions waiting for release;
- a new public member fails the build until it is listed.

This keeps API changes visible in the diff. See [CONTRIBUTING.md](../CONTRIBUTING.md) for the
release workflow and [CHANGELOG.md](../CHANGELOG.md) for changes by version.
