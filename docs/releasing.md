# Releasing

Respect.CommandLine is released from `.github/workflows/release.yml`. All shipping packages are
released together under one version from `Directory.Build.props` (see
[versioning.md](versioning.md)).

## What a release produces

| Package | Channel | Payload |
|---|---|---|
| `Respect.CommandLine.Abstractions` | `.nupkg` + `.snupkg` | `net8.0` / `net10.0` library |
| `Respect.CommandLine` | `.nupkg` + `.snupkg` | `net8.0` / `net10.0` library |
| `Respect.CommandLine.Completion` | `.nupkg` + `.snupkg` | `net8.0` / `net10.0` library |
| `Respect.CommandLine.Process` | `.nupkg` + `.snupkg` | `net8.0` / `net10.0` library |
| `Respect.CommandLine.Typed` | `.nupkg` + `.snupkg` | library plus source generator analyzer |
| `Respect.CommandLine.Mcp` | `.nupkg` + `.snupkg` | `net8.0` / `net10.0` library |
| `Respect.CommandLine.Mcp.AspNetCore` | `.nupkg` + `.snupkg` | `net8.0` / `net10.0` library (ASP.NET Core framework reference) |
| `Respect.CommandLine.Analyzers` | `.nupkg` | Roslyn analyzer/code-fix package (no `lib/`, no `.snupkg`) |
| `Respect.CommandLine.Testing` | `.nupkg` + `.snupkg` | `net8.0` / `net10.0` library |
| `Respect.CommandLine.Templates` | `.nupkg` | `dotnet new` template package (no `.snupkg`) |
| `Respect.CommandLine.Migration` | `.nupkg` + `.snupkg` | `respect-migrate` dotnet tool (`tools/net8.0/any`) |

That is 11 packages and 9 symbol packages. Every `.nupkg` embeds the repository `README.md` at its
root. The release workflow uploads `SHA256SUMS` (20 entries covering all `.nupkg` and `.snupkg`
files), `sbom.spdx.json`, and creates GitHub build provenance attestations for every `.nupkg`,
`.snupkg`, `SHA256SUMS`, and the SBOM.

## Triggers, modes, and jobs

- **Push of a `v*` tag** (for example `v1.1.0`) runs the full publish path: format check, tests,
  `scripts/verify-pack.sh`, `dotnet pack`, mandatory signing, preflight, SBOM, provenance,
  artifacts, NuGet push, and GitHub release.
- **`workflow_dispatch`** defaults to `mode: dry-run`. Dry-run runs the same format/test/pack gates,
  preflight, SBOM, provenance, and artifact upload, but explicitly **skips package signing** and
  does **not** log in to NuGet, push packages, or create a GitHub release. It needs no certificate
  or NuGet secrets.
- **`workflow_dispatch` with `mode: publish`** performs the publish path and requires dispatching
  the workflow from a `v*` tag ref (`ref_type == tag`). Selecting `publish` on a branch fails
  early with a clear message rather than publishing from an untagged commit.

The workflow is split into small jobs so repository write, OIDC, signing, and NuGet secrets are not
combined into one job:

| Job | Runs when | Permissions | Holds secrets | Purpose |
|---|---|---|---|---|
| `verify` | always | `contents: read` | none | Format, tests, `verify-pack.sh`, `dotnet pack`, clean-cache install smoke, preflight/checksums, SBOM; uploads `release-unsigned`. |
| `dry-run-attest` | dry-run only | `contents: read`, `id-token: write`, `attestations: write` | none | Downloads `release-unsigned`, checks `SHA256SUMS`, creates build provenance attestations, prints dry-run summary. |
| `publish-nuget` | publish only | `contents: read`, `id-token: write` | signing certificate secrets, `NUGET_USER` | Downloads `release-unsigned`, verifies checksums, signs all packages/symbols, refreshes checksums, regenerates SBOM for signed artifacts, uploads `release-signed`, verifies signatures and pushes to NuGet. |
| `attest` | publish only, after `publish-nuget` | `contents: read`, `id-token: write`, `attestations: write` | none | Downloads `release-signed`, checks `SHA256SUMS`, attests build provenance for the signed artifacts. |
| `release` | publish only, after `attest` | `contents: write` | automatic `GITHUB_TOKEN` | Downloads `release-signed`, re-verifies checksums and signatures immediately before creating the GitHub release. |

Every checkout in the release and MCP conformance workflows sets `persist-credentials: false`, and
every action is pinned to a full-length commit SHA with a `# vX` comment. Dry-run never enters a job
that holds signing or NuGet secrets.

For a dispatch dry-run on a branch, `tag` defaults to `v` plus the version in
`Directory.Build.props`; you can pass an explicit tag (`v1.1.0`) and preflight will fail if it does
not match the repository and packed versions. On a tag ref, the checked-out tag is authoritative
and a conflicting `tag` input fails.

## Required repository configuration and secrets

Configure these before the first publish run:

1. **NuGet Trusted Publishing (OIDC).** The workflow uses `NuGet/login@v1`: no long-lived NuGet API
   key is stored in GitHub. `ci.yml` no longer publishes on tags; `release.yml` is the single
   release path.
   - On nuget.org, add a Trusted Publishing policy for repository `Hoxiee/Respect.CommandLine`
     and workflow file `.github/workflows/release.yml`.
   - Store the NuGet profile name (not an email address) as the repository secret `NUGET_USER`.
2. **Package signing certificate.** `scripts/release-sign.sh` calls `dotnet nuget sign` and fails if
   signing secrets are missing on a publish run.
   - `NUGET_SIGNING_CERT_BASE64`: base64 encoding of a password-protected PKCS#12 (`.pfx`) code
     signing certificate that includes the private key (`base64 -w0 cert.pfx` or
     `base64 < cert.pfx | tr -d '\n'`). The workflow decodes it into a private temporary directory
     and deletes it on exit.
   - `NUGET_SIGNING_CERT_PASSWORD`: password for that `.pfx`.
   - Register the certificate (`.cer`, DER) with the nuget.org account/organization. Once a
     certificate is registered, nuget.org requires submissions to be signed with one of the
     account's registered certificates.
   - Timestamping uses `https://timestamp.digicert.com` by default. A different RFC 3161 server can
     be selected by setting `NUGET_SIGNING_TIMESTAMPER` in the workflow environment.

Secrets are never written into the repository, workflow file, or artifacts. The signing script
prints only file counts and package names; it does not echo the certificate or password.

> **Release path:** `ci.yml` runs tests, AOT, and package verification on branches/PRs; tag
> releases run through `.github/workflows/release.yml`, which adds mandatory signing, SBOM,
> provenance, and NuGet publishing. The Trusted Publishing policy must name
> `.github/workflows/release.yml`.

Permissions are granted per job as shown in the table above: only `release` has `contents: write`
(for the GitHub release), only `publish-nuget` can exchange an OIDC token for a NuGet API key, and
provenance jobs have `id-token: write` plus `attestations: write` without repository write access.
The top-level workflow permission is `contents: read`.

## Supply-chain hardening

- All action references are pinned by full-length commit SHA with a `# vX` comment. When updating an
  action, resolve the new tag's commit SHA, review the upstream diff, and change the SHA and comment
  in the same pull request; never rely on a floating major tag.
- `verify` has read-only repository access and no secrets. `publish-nuget` cannot modify the
  repository or create a release. `release` has `contents: write` only and cannot mint NuGet tokens
  or write attestations. Dry-run jobs hold no signing or NuGet secrets.
- Every checkout sets `persist-credentials: false`, so later steps cannot reuse the checkout token
  from git configuration.
- Artifacts cross jobs as workflow artifacts and are re-verified at each boundary: the unsigned
  artifact checksum before signing, the signed artifact checksums before `attest` and `release`, and
  `SHA256SUMS` plus `dotnet nuget verify --all` on every signed package immediately before NuGet
  push and immediately before GitHub release creation. The publish step and release creation run
  their verification and action in the same shell step after the last external action.
- The signed artifact set (`release-signed`) is the source for both provenance attestations and
  GitHub release assets; `release-unsigned` is an intermediate for the publish job and the dry-run
  artifact. Do not publish or attach `release-unsigned` manually.

## Maintainer checklist

1. Finish the release changes: update `CHANGELOG.md`, move any `PublicAPI.Unshipped.txt` entries into
   `PublicAPI.Shipped.txt` as described in [versioning.md](versioning.md), and confirm the version
   in `Directory.Build.props` (`VersionPrefix`, and `VersionSuffix` for a pre-release) is the
   version you intend to tag. All shipping packages share it.
2. Run the normal local checks from `CONTRIBUTING.md` (`dotnet format`, `scripts/test.sh`), then run
   the package gate `scripts/verify-pack.sh` or pack locally and run the preflight below.
3. Pack into `artifacts/` and run the **local preflight** (this validates the package set, embedded
   README, tag/version match, and payloads, and writes `artifacts/SHA256SUMS` without signing or
   publishing):

   ```sh
   rm -rf artifacts
   dotnet restore Respect.CommandLine.slnx
   dotnet pack Respect.CommandLine.slnx --configuration Release -p:ContinuousIntegrationBuild=true --output artifacts
   bash scripts/release-preflight.sh --packages-dir artifacts --tag v1.1.0
   ```

   Replace `v1.1.0` with the release tag. `--tag` may be omitted locally: it defaults to the version
   in `Directory.Build.props` (`v<VersionPrefix>[-<VersionSuffix>]`). Expected output ends with:

   ```text
   preflight: tag v1.1.0 matches version 1.1.0 from Directory.Build.props.
   preflight: README.md embedded unchanged in 11 packages.
   preflight: verified 11 packages and 9 symbol packages.
   preflight: wrote .../artifacts/SHA256SUMS (20 SHA-256 entries).
   ```

   Check the checksums with `(cd artifacts && sha256sum -c SHA256SUMS)` (or `shasum -a 256 -c`).
   `scripts/release-preflight.sh --help` documents all options. Also run the clean-cache install
   smoke (the same step CI and release dry-runs execute):

   ```sh
   bash scripts/smoke-install.sh --packages-dir artifacts
   ```

   It installs the template and `respect-migrate` tool, restores projects for the core, testing,
   HTTP MCP, and analyzer packages (with PackageSourceMapping pinning every `Respect.*` id to the
   local feed while allowing missing SDK targeting packs from nuget.org), and runs the generated
   template and testing smoke programs with an isolated NuGet cache and CLI home.
4. Optional locally only: test the signing script against a throwaway certificate with
   `NUGET_SIGNING_CERT_PATH=... NUGET_SIGNING_CERT_PASSWORD=... bash scripts/release-sign.sh --packages-dir artifacts`
   (never commit or upload a certificate or password; NuGet.org rejects self-signed certificates).
5. Run a **dry-run** before tagging: Actions → Release → Run workflow, leave `mode` as `dry-run`,
   optionally enter the tag, and wait for the `verify` and `dry-run-attest` jobs to pass
   (format/test/pack/preflight/SBOM/upload, then checksum check/provenance/summary). Confirm the
   summary says nothing was signed, pushed, or released.
6. Publish:
   - Preferred: push the tag (`git tag v1.1.0 && git push origin v1.1.0`). The tag must point at the
     commit whose `Directory.Build.props` version is `1.1.0`; preflight fails otherwise.
   - Or run Actions → Release from the `v1.1.0` tag ref with `mode: publish` (on a branch this fails
     by design).
7. Verify the published release (see below) and, if anything is wrong, follow the rollback notes.

## Signing and verification details

`scripts/release-sign.sh`:

- accepts exactly one of `NUGET_SIGNING_CERT_BASE64` (CI secret) or `NUGET_SIGNING_CERT_PATH` (local
  file path), plus the required `NUGET_SIGNING_CERT_PASSWORD`;
- signs **all 11 `.nupkg` files and all 9 `.snupkg` files** in place, including the templates package,
  analyzer package, and the `respect-migrate` dotnet tool package;
- calls `dotnet nuget sign` with the options validated against the SDK help output:
  `--certificate-path`, `--certificate-password`, `--timestamper` (RFC 3161, default
  `https://timestamp.digicert.com`), `--hash-algorithm SHA256`, `--timestamp-hash-algorithm SHA256`,
  and `--overwrite`;
- then verifies every signed package with `dotnet nuget verify --all`.

A publish run fails if signing secrets are absent or if any package fails to sign or verify. A
dry-run skips the `publish-nuget` job entirely (the `verify` job never signs), so it needs no
certificate secrets. On publish, after signing and refreshing `SHA256SUMS`, the workflow verifies
`SHA256SUMS` and runs `dotnet nuget verify --all` over every signed package again inside the push
step immediately before `dotnet nuget push`, and again inside the release step immediately before
`gh release create`.

After a publish completes, verify independently:

```sh
(cd artifacts && sha256sum -c SHA256SUMS)
dotnet nuget verify --all Respect.CommandLine.1.1.0.nupkg
dotnet tool install --global Respect.CommandLine.Migration --version 1.1.0
respect-migrate --help
dotnet new install Respect.CommandLine.Templates::1.1.0
dotnet add package Respect.CommandLine --version 1.1.0
```

Also check the package page on nuget.org (signed badge, README, dependencies), the symbols index
(`https://symbols.nuget.org/download/symbols`), the GitHub release assets, and the workflow run
artifacts.

## SBOM, checksums, and provenance

- **SHA256SUMS**: written by `scripts/release-preflight.sh` after signing (or on unsigned dry-run
  packages), with one line per `.nupkg` and `.snupkg` (20 files today), sorted by filename and
  relative to the package directory.
- **SBOM**: `anchore/sbom-action@v0` (pinned by commit SHA) scans the `artifacts` directory and
  writes SPDX JSON to `artifacts/sbom.spdx.json`. On publish, the SBOM is regenerated after signing
  so it describes the signed package set; it is uploaded as a workflow artifact and attached to the
  GitHub release.
- **Build provenance**: `actions/attest-build-provenance@v2` attests the digests of every `.nupkg`,
  `.snupkg`, `SHA256SUMS`, and `sbom.spdx.json` using GitHub OIDC. Verify a downloaded asset with:

  ```sh
  gh attestation verify Respect.CommandLine.1.1.0.nupkg --repo Hoxiee/Respect.CommandLine
  ```

  Provenance attests the exact artifact bytes; if someone re-uploads a different file under the
  same name, verification fails. Reproduce a build from the attested tag/commit with the pinned
  `global.json` SDK.
- **Workflow artifacts**: `actions/upload-artifact@v4` stores `release-unsigned` (always; the
  dry-run result and the intermediate passed to `publish-nuget`) and `release-signed` (publish only;
  the signed packages, symbol packages, refreshed checksums, and SBOM used for provenance, NuGet
  push, and the GitHub release). Both retain packages for 30 days. The GitHub release itself
  contains the signed packages, symbol packages, `SHA256SUMS`, and `sbom.spdx.json` as release
  assets.

## Rollback and immutability

- **NuGet packages are immutable.** You cannot overwrite or replace a published version. If a
  release is wrong, fix forward: deprecate the affected versions on nuget.org (and unlist them if
  needed), publish a new patch/minor version through a new tag, and document the issue in
  `CHANGELOG.md`.
- **Do not move or force-push a release tag.** Delete a tag only if its workflow never published
  anything; a published tag identifies the source and provenance of immutable packages. Prefer
  protected tags/releases so tags cannot be rewritten.
- **Re-running a failed publish** is only for finishing a partially completed push before a GitHub
  release exists. `dotnet nuget push --skip-duplicate` skips packages already on nuget.org and
  pushes the rest; signing is repeated locally on freshly packed artifacts. Because packages are
  immutable, an already-published version cannot be repaired by a re-run. If the GitHub release
  already exists the workflow refuses to overwrite its assets.
- **No re-signing after publish.** The `SHA256SUMS` and provenance attestations cover the exact
  signed files uploaded to NuGet and attached to the release. If you believe a published package
  was tampered with, unpublish/deprecate the version, publish a replacement with a new version,
  and report it according to `SECURITY.md`.
- **Failed dry-run or pre-signing failure** has no side effects on NuGet or GitHub releases; fix the
  problem and run again. A dry-run does create non-release workflow artifacts and provenance
  attestations for its own artifact digests, which are safe to ignore after the run.
