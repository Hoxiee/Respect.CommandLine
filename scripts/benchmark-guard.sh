#!/usr/bin/env bash
#
# Deterministic allocation guard for the MCP in-process benchmark.
#
# Wall-clock timings depend on host load; the allocation counts in the benchmark runner are
# deterministic. This gate fails if tools/list, describe, or tools/call regress back toward
# rebuilding JSON node trees on every request.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

command -v jq >/dev/null 2>&1 || {
    echo "benchmark-guard: jq is required." >&2
    exit 1
}

dotnet build benchmarks/Respect.CommandLine.McpBenchmarks/Runner/Runner.csproj \
    --configuration Release --nologo >/dev/null

json="$(dotnet benchmarks/Respect.CommandLine.McpBenchmarks/Runner/bin/Release/net10.0/Runner.dll \
    --suite inprocess --requests 4 --json)"

printf '%s\n' "$json" | jq -r '.inProcess[] | "benchmark-guard: \(.scenario): \(.bytesPerOperation) B/op"'

printf '%s\n' "$json" | jq -e '
    (.inProcess | map(select(.scenario | test("tools/list")) | .bytesPerOperation) | all(. <= 65536))
    and (.inProcess | map(select(.scenario | test("tools/call")) | .bytesPerOperation) | all(. <= 40960))
    and (.inProcess | map(select(.scenario | test("warm projection")) | .bytesPerOperation) | all(. <= 12000000))
    and (.inProcess | map(select((.scenario | test("cold projection")) and (.scenario | test("1000"))) | .bytesPerOperation) | all(. <= 18000000))
' >/dev/null || {
    echo "benchmark-guard: allocation threshold exceeded; inspect the MCP projection/response caches." >&2
    exit 1
}

echo "benchmark-guard: MCP allocation thresholds passed."
