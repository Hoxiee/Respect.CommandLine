#!/usr/bin/env bash
# Builds samples/Sample.Typed (unless RESPECT_MCP_SERVER is set or
# MCP_CONFORMANCE_SKIP_BUILD=1) and runs the external MCP conformance harness
# against its `mcp serve` command.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$here/../.." && pwd)"
configuration="${CONFIGURATION:-Debug}"

if [[ -n "${RESPECT_MCP_SERVER:-}" ]]; then
  server="$RESPECT_MCP_SERVER"
  if [[ ! -x "$server" ]]; then
    echo "RESPECT_MCP_SERVER is not executable: $server" >&2
    exit 1
  fi
else
  if [[ "${MCP_CONFORMANCE_SKIP_BUILD:-0}" != "1" ]]; then
    dotnet build "$repo_root/samples/Sample.Typed/Sample.Typed.csproj" \
      --configuration "$configuration" --nologo
  fi

  target_path="$(dotnet msbuild "$repo_root/samples/Sample.Typed/Sample.Typed.csproj" \
    -getProperty:TargetPath -p:Configuration="$configuration" -nologo | tail -n 1)"
  server="${target_path%.dll}"
  if [[ -x "$server" ]]; then
    :
  elif [[ -x "${server}.exe" ]]; then
    server="${server}.exe"
  elif [[ -x "$target_path" ]]; then
    server="$target_path"
  else
    echo "Built Sample.Typed server not found at $server or $target_path" >&2
    exit 1
  fi
fi

if [[ ! -d "$here/node_modules" ]]; then
  (cd "$here" && npm ci --no-audit --no-fund)
fi

node "$here/conformance.mjs" --server "$server" "$@"
