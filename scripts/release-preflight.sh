#!/usr/bin/env bash
#
# Local/dry-run release preflight for Respect.CommandLine.
#
# Validates the packed package set against the release tag and the repository version, checks the
# README inside every package, and writes SHA256SUMS next to the packages. Nothing is signed,
# published, or uploaded, so this is safe to run before a release and in workflow dry-runs.
#
# Usage:
#   scripts/release-preflight.sh [--packages-dir DIR] [--tag TAG] [--checksums FILE]
#
# Defaults:
#   --packages-dir artifacts
#   --tag          v<VersionPrefix>[-<VersionSuffix>] from Directory.Build.props
#   --checksums    <packages-dir>/SHA256SUMS

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

fail() {
    echo "preflight: $*" >&2
    exit 1
}

usage() {
    cat <<'EOF'
Usage:
  scripts/release-preflight.sh [--packages-dir DIR] [--tag TAG] [--checksums FILE]

Verifies the packed release artifacts for Respect.CommandLine without publishing anything:
  - tag/version matches Directory.Build.props and every package/symbol package;
  - every expected package and symbol package exists and no unexpected ones are present;
  - README.md is present in the repository and embedded unchanged in every package;
  - package types (libraries, analyzer, templates, dotnet tool) contain their expected payloads;
  - writes SHA256SUMS covering every .nupkg and .snupkg.

Options:
  --packages-dir DIR   Directory containing packed .nupkg/.snupkg files (default: artifacts).
  --tag TAG            Release tag, vX.Y.Z[-prerelease] (default: derived from Directory.Build.props).
  --checksums FILE     Where to write SHA256SUMS (default: <packages-dir>/SHA256SUMS).
  -h, --help           Show this help.
EOF
}

packages_dir="artifacts"
tag=""
checksums_file=""

while (($#)); do
    case "$1" in
        --packages-dir)
            (($# >= 2)) || fail "--packages-dir requires a value."
            packages_dir="$2"
            shift 2
            ;;
        --packages-dir=*)
            packages_dir="${1#*=}"
            shift
            ;;
        --tag)
            (($# >= 2)) || fail "--tag requires a value."
            tag="$2"
            shift 2
            ;;
        --tag=*)
            tag="${1#*=}"
            shift
            ;;
        --checksums)
            (($# >= 2)) || fail "--checksums requires a value."
            checksums_file="$2"
            shift 2
            ;;
        --checksums=*)
            checksums_file="${1#*=}"
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "preflight: unknown argument: $1" >&2
            usage >&2
            exit 2
            ;;
    esac
done

# Keep this list in lockstep with scripts/verify-pack.sh: every shipping package is released
# together under one version, and every package except Templates and Analyzers has a .snupkg
# symbol package.
packages=(
    Respect.CommandLine.Abstractions
    Respect.CommandLine
    Respect.CommandLine.Completion
    Respect.CommandLine.Process
    Respect.CommandLine.Typed
    Respect.CommandLine.Mcp
    Respect.CommandLine.Mcp.AspNetCore
    Respect.CommandLine.Analyzers
    Respect.CommandLine.Testing
    Respect.CommandLine.Templates
    Respect.CommandLine.Migration
)

# The version contract lives in Directory.Build.props (docs/versioning.md). A tag that disagrees
# with it means `dotnet pack` would produce packages for a different version than the tag claims.
version_prefix="$(sed -n 's:.*<VersionPrefix>\([^<]*\)</VersionPrefix>.*:\1:p' Directory.Build.props | head -n1 | tr -d '[:space:]')"
version_suffix="$(sed -n 's:.*<VersionSuffix>\([^<]*\)</VersionSuffix>.*:\1:p' Directory.Build.props | head -n1 | tr -d '[:space:]')"
[[ -n "$version_prefix" ]] || fail "could not read VersionPrefix from Directory.Build.props."
repo_version="$version_prefix${version_suffix:+-$version_suffix}"

tag="${tag:-v$repo_version}"
[[ "$tag" == v* ]] || fail "tag '$tag' must start with 'v' (expected v$repo_version)."
version="${tag#v}"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z][0-9A-Za-z.-]*)?$ ]] || fail "tag '$tag' is not a valid vMAJOR.MINOR.PATCH[-prerelease] tag."
[[ "$version" == "$repo_version" ]] || fail "tag $tag implies version $version, but Directory.Build.props defines $repo_version. Update the version or the tag before releasing."

[[ -s README.md ]] || fail "README.md is missing or empty; every package must carry it."
command -v unzip >/dev/null 2>&1 || fail "'unzip' is required to inspect packages."
[[ -d "$packages_dir" ]] || fail "package directory '$packages_dir' does not exist. Pack the solution first."
packages_dir="$(cd "$packages_dir" && pwd)"

shopt -s nullglob
nupkg_files=("$packages_dir"/*.nupkg)
snupkg_files=("$packages_dir"/*.snupkg)
shopt -u nullglob

expected_symbols=()
for id in "${packages[@]}"; do
    if [[ "$id" != "Respect.CommandLine.Templates" && "$id" != "Respect.CommandLine.Analyzers" ]]; then
        expected_symbols+=("$id")
    fi
done

((${#nupkg_files[@]} == ${#packages[@]})) || fail "expected ${#packages[@]} .nupkg files in $packages_dir, found ${#nupkg_files[@]}$(printf ' (%s)' "${nupkg_files[@]##*/}")."
((${#snupkg_files[@]} == ${#expected_symbols[@]})) || fail "expected ${#expected_symbols[@]} .snupkg files in $packages_dir, found ${#snupkg_files[@]}$(printf ' (%s)' "${snupkg_files[@]##*/}")."

check_nuspec() {
    local package="$1"
    local expected_id="$2"
    local expected_version="$3"
    local nuspec id actual_version

    nuspec="$(unzip -p "$package" '*.nuspec' 2>/dev/null || true)"
    [[ -n "$nuspec" ]] || fail "${package##*/} has no .nuspec."

    id="$(printf '%s\n' "$nuspec" | sed -n 's:.*<id>\([^<]*\)</id>.*:\1:p' | head -n1 | tr -d '[:space:]')"
    actual_version="$(printf '%s\n' "$nuspec" | sed -n 's:.*<version>\([^<]*\)</version>.*:\1:p' | head -n1 | tr -d '[:space:]')"

    [[ "$id" == "$expected_id" ]] || fail "${package##*/} nuspec id '$id' does not match '$expected_id'."
    [[ "$actual_version" == "$expected_version" ]] || fail "${package##*/} nuspec version '$actual_version' does not match '$expected_version'."
}

check_payload() {
    local package="$1"
    local payload="$2"

    if ! unzip -l "$package" "$payload" >/dev/null 2>&1; then
        fail "${package##*/} is missing $payload."
    fi
}

for id in "${packages[@]}"; do
    nupkg="$packages_dir/$id.$version.nupkg"
    [[ -f "$nupkg" ]] || fail "missing package $id.$version.nupkg in $packages_dir."

    unzip -tq "$nupkg" >/dev/null 2>&1 || fail "${nupkg##*/} is not a valid NuGet package archive."
    check_nuspec "$nupkg" "$id" "$version"

    # The package README is what a consumer sees on nuget.org and in their package cache; compare
    # it with the repository copy so a stale or omitted README fails before publishing.
    if ! unzip -p "$nupkg" README.md 2>/dev/null | cmp -s - README.md; then
        fail "${nupkg##*/} has no README.md at its root, or it differs from the repository README.md."
    fi

    if [[ "$id" != "Respect.CommandLine.Templates" && "$id" != "Respect.CommandLine.Migration" && "$id" != "Respect.CommandLine.Analyzers" ]]; then
        for target in net8.0 net10.0; do
            check_payload "$nupkg" "lib/$target/$id.dll"
        done
    fi

    if [[ "$id" == "Respect.CommandLine.Typed" ]]; then
        check_payload "$nupkg" "analyzers/dotnet/cs/Respect.CommandLine.Typed.Generators.dll"
    fi

    if [[ "$id" == "Respect.CommandLine.Analyzers" ]]; then
        for payload in \
            'analyzers/dotnet/cs/Respect.CommandLine.Analyzers.dll' \
            'analyzers/dotnet/cs/Respect.CommandLine.Analyzers.CodeFixes.dll' \
            'analyzers.md'; do
            check_payload "$nupkg" "$payload"
        done
    fi

    if [[ "$id" == "Respect.CommandLine.Templates" ]]; then
        check_payload "$nupkg" "content/respect-cli/.template.config/template.json"
    fi

    if [[ "$id" == "Respect.CommandLine.Migration" ]]; then
        for payload in \
            'tools/net8.0/any/DotnetToolSettings.xml' \
            'tools/net8.0/any/Respect.CommandLine.Migration.dll' \
            'tools/net8.0/any/Respect.CommandLine.dll'; do
            check_payload "$nupkg" "$payload"
        done
    fi

    if [[ "$id" != "Respect.CommandLine.Templates" && "$id" != "Respect.CommandLine.Analyzers" ]]; then
        snupkg="$packages_dir/$id.$version.snupkg"
        [[ -f "$snupkg" ]] || fail "missing symbol package $id.$version.snupkg in $packages_dir."
        unzip -tq "$snupkg" >/dev/null 2>&1 || fail "${snupkg##*/} is not a valid symbol package archive."
        check_nuspec "$snupkg" "$id" "$version"

        if ! unzip -l "$snupkg" | grep -E '\.pdb$' >/dev/null; then
            fail "${snupkg##*/} contains no .pdb files."
        fi
    fi
done

checksums_file="${checksums_file:-$packages_dir/SHA256SUMS}"
checksums_parent="$(dirname "$checksums_file")"
mkdir -p "$checksums_parent"
checksums_parent="$(cd "$checksums_parent" && pwd)"
checksums_file="$checksums_parent/$(basename "$checksums_file")"

mapfile -t package_names < <(
    {
        printf '%s\n' "${nupkg_files[@]##*/}"
        printf '%s\n' "${snupkg_files[@]##*/}"
    } | LC_ALL=C sort
)

checksums_tmp="$(mktemp "${TMPDIR:-/tmp}/respect-checksums.XXXXXX")"
trap 'rm -f "$checksums_tmp"' EXIT

if command -v sha256sum >/dev/null 2>&1; then
    (cd "$packages_dir" && sha256sum "${package_names[@]}") > "$checksums_tmp"
else
    command -v shasum >/dev/null 2>&1 || fail "either 'sha256sum' or 'shasum' is required to produce SHA256SUMS."
    (cd "$packages_dir" && shasum -a 256 "${package_names[@]}") > "$checksums_tmp"
fi

mv "$checksums_tmp" "$checksums_file"
trap - EXIT

echo "preflight: tag $tag matches version $version from Directory.Build.props."
echo "preflight: README.md embedded unchanged in ${#packages[@]} packages."
echo "preflight: verified ${#packages[@]} packages and ${#expected_symbols[@]} symbol packages."
echo "preflight: wrote $checksums_file (${#package_names[@]} SHA-256 entries)."
