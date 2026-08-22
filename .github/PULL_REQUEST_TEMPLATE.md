## What and why

<!-- What changes, and what problem it solves. Link an issue if there is one. -->

## Checklist

- [ ] `dotnet build` — no warnings
- [ ] `dotnet test --solution Respect.CommandLine.slnx`
- [ ] `dotnet format --verify-no-changes`
- [ ] Tests added for the behaviour change (parser changes go in the conformance table)

## Contracts

Four things carry a semver promise: the .NET API, the plugin ABI, the `--json` envelope, and the
diagnostic codes. Check any this touches — see [docs/versioning.md](../docs/versioning.md).

- [ ] Public .NET API — new members are listed in `PublicAPI.Unshipped.txt`
- [ ] Plugin ABI (`ContractVersion`)
- [ ] `--json` envelope shape
- [ ] Diagnostic codes — a code's meaning did not change
- [ ] None of the above

<!-- If a contract changed in a breaking way, say so here and add a CHANGELOG.md entry. -->
