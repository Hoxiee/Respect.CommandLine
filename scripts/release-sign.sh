#!/usr/bin/env bash
#
# Signs every packed .nupkg and .snupkg with `dotnet nuget sign` and verifies the signatures.
#
# Secrets are read from the environment, never from arguments embedded in the script:
#   NUGET_SIGNING_CERT_BASE64   base64-encoded PKCS#12 (.pfx) certificate with private key
#                               (the GitHub Actions secret form)
#   NUGET_SIGNING_CERT_PATH     path to a PKCS#12 (.pfx) certificate on disk (local alternative)
#   NUGET_SIGNING_CERT_PASSWORD password protecting the PFX (required)
#   NUGET_SIGNING_TIMESTAMPER   optional RFC 3161 timestamp URL
#                               (default: https://timestamp.digicert.com)
#
# Exactly one of NUGET_SIGNING_CERT_BASE64 and NUGET_SIGNING_CERT_PATH must be set. The decoded
# CI certificate is written to a private temporary directory that is removed on exit.
#
# Usage:
#   scripts/release-sign.sh [--packages-dir DIR] [--timestamper URL]

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

fail() {
    echo "release-sign: $*" >&2
    exit 1
}

usage() {
    cat <<'EOF'
Usage:
  scripts/release-sign.sh [--packages-dir DIR] [--timestamper URL]

Signs every .nupkg and .snupkg in DIR in place with `dotnet nuget sign`, then checks each package
with `dotnet nuget verify --all`. Requires NUGET_SIGNING_CERT_PASSWORD and one of:
  NUGET_SIGNING_CERT_BASE64  base64-encoded PKCS#12 (.pfx) certificate secret
  NUGET_SIGNING_CERT_PATH    path to an existing PKCS#12 (.pfx) certificate

Options:
  --packages-dir DIR   Directory containing the packages (default: artifacts).
  --timestamper URL    RFC 3161 timestamp server (default: NUGET_SIGNING_TIMESTAMPER or
                       https://timestamp.digicert.com).
  -h, --help           Show this help.
EOF
}

packages_dir="artifacts"
timestamper="${NUGET_SIGNING_TIMESTAMPER:-https://timestamp.digicert.com}"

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
        --timestamper)
            (($# >= 2)) || fail "--timestamper requires a value."
            timestamper="$2"
            shift 2
            ;;
        --timestamper=*)
            timestamper="${1#*=}"
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "release-sign: unknown argument: $1" >&2
            usage >&2
            exit 2
            ;;
    esac
done

command -v dotnet >/dev/null 2>&1 || fail "'dotnet' is required."
if ! dotnet nuget sign --help >/dev/null 2>&1; then
    fail "this .NET SDK does not support 'dotnet nuget sign'."
fi

[[ -n "${NUGET_SIGNING_CERT_PASSWORD:-}" ]] || fail "NUGET_SIGNING_CERT_PASSWORD must be set (never embed it in the repository)."

base64_cert="${NUGET_SIGNING_CERT_BASE64:-}"
cert_file="${NUGET_SIGNING_CERT_PATH:-}"
if [[ -z "$base64_cert" && -z "$cert_file" ]]; then
    fail "no signing certificate configured; set NUGET_SIGNING_CERT_BASE64 (CI secret) or NUGET_SIGNING_CERT_PATH."
fi
if [[ -n "$base64_cert" && -n "$cert_file" ]]; then
    fail "set only one of NUGET_SIGNING_CERT_BASE64 and NUGET_SIGNING_CERT_PATH."
fi

[[ -d "$packages_dir" ]] || fail "package directory '$packages_dir' does not exist."
packages_dir="$(cd "$packages_dir" && pwd)"

shopt -s nullglob
nupkgs=("$packages_dir"/*.nupkg)
snupkgs=("$packages_dir"/*.snupkg)
shopt -u nullglob

((${#nupkgs[@]} > 0)) || fail "no .nupkg files found in $packages_dir."
((${#snupkgs[@]} > 0)) || fail "no .snupkg files found in $packages_dir."
packages=("${nupkgs[@]}" "${snupkgs[@]}")

tmp_dir=""
cleanup() {
    if [[ -n "$tmp_dir" ]]; then
        rm -rf "$tmp_dir"
    fi
}
trap cleanup EXIT

if [[ -n "$base64_cert" ]]; then
    command -v base64 >/dev/null 2>&1 || fail "'base64' is required to decode NUGET_SIGNING_CERT_BASE64."
    tmp_dir="$(mktemp -d "${TMPDIR:-/tmp}/respect-sign.XXXXXX")"
    chmod 700 "$tmp_dir"
    certificate="$tmp_dir/signing-certificate.pfx"

    if base64 --decode </dev/null >/dev/null 2>&1; then
        if ! printf '%s' "$base64_cert" | tr -d '[:space:]' | base64 --decode > "$certificate"; then
            fail "could not decode NUGET_SIGNING_CERT_BASE64; expected a base64-encoded PFX."
        fi
    else
        if ! printf '%s' "$base64_cert" | tr -d '[:space:]' | base64 -D > "$certificate"; then
            fail "could not decode NUGET_SIGNING_CERT_BASE64; expected a base64-encoded PFX."
        fi
    fi
    unset base64_cert
    chmod 600 "$certificate"
else
    certificate="$cert_file"
    [[ -f "$certificate" ]] || fail "NUGET_SIGNING_CERT_PATH does not point to a file: $certificate"
    [[ -r "$certificate" ]] || fail "NUGET_SIGNING_CERT_PATH is not readable: $certificate"
fi

[[ -s "$certificate" ]] || fail "the signing certificate file is empty."
[[ -n "$timestamper" ]] || fail "the timestamper URL must not be empty."

echo "release-sign: signing ${#nupkgs[@]} packages and ${#snupkgs[@]} symbol packages; timestamper $timestamper."

for package in "${packages[@]}"; do
    dotnet nuget sign "$package" \
        --certificate-path "$certificate" \
        --certificate-password "$NUGET_SIGNING_CERT_PASSWORD" \
        --timestamper "$timestamper" \
        --hash-algorithm SHA256 \
        --timestamp-hash-algorithm SHA256 \
        --overwrite
done

echo "release-sign: verifying signatures."
for package in "${packages[@]}"; do
    dotnet nuget verify --all --verbosity minimal "$package"
done

echo "release-sign: ${#nupkgs[@]} packages and ${#snupkgs[@]} symbol packages signed and verified."
