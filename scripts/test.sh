#!/usr/bin/env bash
#
# Runs every test executable directly.
#
# The projects are xunit.v3 / Microsoft.Testing.Platform self-contained executables. `dotnet test`
# has to translate the solution into those executables; on some SDK servicing builds that
# handshake fails before a single test runs (exit 5, "Handshake failures"). Running the produced
# executable is the same test host without the translation layer, so it is what this repository
# uses locally and in CI.
#
# Usage:
#   scripts/test.sh [Debug|Release] [--no-build]
#
# Set TEST_TARGET_FRAMEWORK=net8.0 to build and run the test executables against .NET 8
# instead of the default net10.0.
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/.."

configuration=${1:-Debug}
framework=${TEST_TARGET_FRAMEWORK:-net10.0}
build_args=()
if [[ "$framework" != "net10.0" ]]; then
    build_args+=("-p:TestTargetFramework=$framework")
fi

if [[ "${2:-}" != "--no-build" ]]; then
    dotnet build Respect.CommandLine.slnx --configuration "$configuration" --nologo "${build_args[@]}"
fi

projects=(
    Respect.CommandLine.Tests
    Respect.CommandLine.Completion.Tests
    Respect.CommandLine.Conformance.Tests
    Respect.CommandLine.Integration.Tests
    Respect.CommandLine.Process.Tests
    Respect.CommandLine.Typed.Tests
    Respect.CommandLine.Mcp.Tests
    Respect.CommandLine.Mcp.AspNetCore.Tests
    Respect.CommandLine.Analyzers.Tests
    Respect.CommandLine.Testing.Tests
    Respect.CommandLine.Migration.Tests
)

total=0
for project in "${projects[@]}"; do
    executable="tests/$project/bin/$configuration/$framework/$project"
    [[ -f "$executable" ]] || executable="$executable.exe"
    [[ -f "$executable" ]] || {
        echo "test: missing test executable for $project (build $configuration first)" >&2
        exit 1
    }

    echo "== $project"
    set +e
    output=$("$executable" 2>&1)
    status=$?
    set -e
    printf '%s\n' "$output"
    [[ "$status" -eq 0 ]] || {
        echo "test: $project failed with exit code $status" >&2
        exit "$status"
    }
    count=$(printf '%s\n' "$output" | sed -n 's/.*Total: \([0-9][0-9]*\).*/\1/p' | tail -n1)
    [[ -n "$count" ]] || {
        echo "test: $project produced no test summary" >&2
        exit 1
    }
    total=$((total + count))
done

[[ "$total" -gt 0 ]] || { echo "test: no tests ran" >&2; exit 1; }
echo "test: $total passed"
