#!/usr/bin/env bash
#
# Packs the solution and checks what a consumer would actually receive.
#
# The pack job is the last gate before a release, so it verifies the things a successful `dotnet
# pack` does not: that every project produced a package, that the README made it into each one, and
# that the dependency graph inside the nuspecs matches the projects that were packed. A missing
# package or a dependency on something that was not produced fails a release rather than being
# discovered after it.
#
# Usage:
#   scripts/verify-pack.sh [extra dotnet pack arguments]
#
# Packages are written to a temporary directory and removed on exit. Nothing is published.

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

if ! command -v unzip >/dev/null 2>&1; then
    echo "verify-pack: 'unzip' is required to inspect the packages." >&2
    exit 1
fi

output="$(mktemp -d "${TMPDIR:-/tmp}/respect-pack.XXXXXX")"
trap 'rm -rf "$output"' EXIT

echo "verify-pack: packing into $output"

# Restore the shipping projects only. The solution's samples and tests are not packable, and
# restoring them would make this package-shape gate fail on a toolchain advisory that belongs to a
# sample's PublishAot runtime pack — something the ordinary build/test jobs are the right place to
# catch. `dotnet pack` still runs against the solution, so the exact release command is exercised.
for project in \
    src/Respect.CommandLine.Abstractions/Respect.CommandLine.Abstractions.csproj \
    src/Respect.CommandLine/Respect.CommandLine.csproj \
    src/Respect.CommandLine.Completion/Respect.CommandLine.Completion.csproj \
    src/Respect.CommandLine.Process/Respect.CommandLine.Process.csproj \
    src/Respect.CommandLine.Typed/Respect.CommandLine.Typed.csproj \
    src/Respect.CommandLine.Mcp/Respect.CommandLine.Mcp.csproj \
    src/Respect.CommandLine.Mcp.AspNetCore/Respect.CommandLine.Mcp.AspNetCore.csproj \
    src/Respect.CommandLine.Analyzers/Respect.CommandLine.Analyzers.csproj \
    src/Respect.CommandLine.Testing/Respect.CommandLine.Testing.csproj \
    src/Respect.CommandLine.Templates/Respect.CommandLine.Templates.csproj \
    tools/Respect.CommandLine.Migration/Respect.CommandLine.Migration.csproj; do
    dotnet restore "$project" --nologo "$@"
done

dotnet pack Respect.CommandLine.slnx --configuration Release --no-restore --output "$output" --nologo "$@"

packages=(Respect.CommandLine.Abstractions Respect.CommandLine Respect.CommandLine.Completion Respect.CommandLine.Process Respect.CommandLine.Typed Respect.CommandLine.Mcp Respect.CommandLine.Mcp.AspNetCore Respect.CommandLine.Analyzers Respect.CommandLine.Testing Respect.CommandLine.Templates Respect.CommandLine.Migration)
declare -A nupkg=()
declare -A deps=()
failures=0

# One package and one symbol package per project. The [0-9] keeps
# `Respect.CommandLine.*` from also matching `Respect.CommandLine.Abstractions.*`.
for id in "${packages[@]}"; do
    mapfile -t found < <(find "$output" -maxdepth 1 -type f -name "${id}.[0-9]*.nupkg" ! -name '*.snupkg' | sort)

    if ((${#found[@]} != 1)); then
        echo "verify-pack: expected exactly one ${id} package, found ${#found[@]}." >&2
        failures=1
        continue
    fi

    nupkg[$id]="${found[0]}"

    if [[ "$id" != "Respect.CommandLine.Templates" && "$id" != "Respect.CommandLine.Analyzers" ]]; then
        mapfile -t symbols < <(find "$output" -maxdepth 1 -type f -name "${id}.[0-9]*.snupkg" | sort)

        if ((${#symbols[@]} != 1)); then
            echo "verify-pack: expected exactly one ${id} symbol package, found ${#symbols[@]}." >&2
            failures=1
        fi
    fi
done

for id in "${packages[@]}"; do
    package="${nupkg[$id]:-}"

    if [[ -z "$package" ]]; then
        continue
    fi

    if ! unzip -p "$package" README.md >/dev/null 2>&1; then
        echo "verify-pack: $id has no README.md at the package root." >&2
        failures=1
    fi

    if [[ "$id" != "Respect.CommandLine.Templates" && "$id" != "Respect.CommandLine.Migration" && "$id" != "Respect.CommandLine.Analyzers" ]]; then
        for target in net8.0 net10.0; do
            if ! unzip -l "$package" "lib/$target/$id.dll" >/dev/null 2>&1; then
                echo "verify-pack: $id has no lib/$target/$id.dll." >&2
                failures=1
            fi
        done
    fi

    nuspec="$output/$id.nuspec"

    if ! unzip -p "$package" '*.nuspec' > "$nuspec" 2>/dev/null; then
        echo "verify-pack: $id has no nuspec." >&2
        failures=1
        continue
    fi

    # Direct project dependencies are exactly what a consumer's NuGet restore will see. Collect
    # them so the graph can be checked against the packages that were actually produced.
    dependency_ids="$(grep -o '<dependency id="[^"]*"' "$nuspec" | sed -E 's/.*id="([^"]*)"/\1/' || true)"
    deps[$id]="$(printf '%s\n' "$dependency_ids" | tr '\n' ' ')"

    for dependency in $dependency_ids; do
        case "$dependency" in
            Respect.CommandLine*)
                if [[ " ${packages[*]} " != *" $dependency "* ]]; then
                    echo "verify-pack: $id depends on $dependency, which is not packed." >&2
                    failures=1
                fi
                ;;
        esac
    done
done

require_dependency() {
    local from="$1" to="$2"

    if [[ " ${deps[$from]:-} " != *" $to "* ]]; then
        echo "verify-pack: $from must depend on $to." >&2
        failures=1
    fi
}

require_dependency Respect.CommandLine Respect.CommandLine.Abstractions
require_dependency Respect.CommandLine.Completion Respect.CommandLine.Abstractions
require_dependency Respect.CommandLine.Completion Respect.CommandLine
require_dependency Respect.CommandLine.Process Respect.CommandLine.Abstractions
require_dependency Respect.CommandLine.Process Respect.CommandLine
require_dependency Respect.CommandLine.Typed Respect.CommandLine.Abstractions
require_dependency Respect.CommandLine.Mcp Respect.CommandLine.Abstractions
require_dependency Respect.CommandLine.Mcp Respect.CommandLine
require_dependency Respect.CommandLine.Mcp.AspNetCore Respect.CommandLine.Abstractions
require_dependency Respect.CommandLine.Mcp.AspNetCore Respect.CommandLine
require_dependency Respect.CommandLine.Mcp.AspNetCore Respect.CommandLine.Mcp
require_dependency Respect.CommandLine.Testing Respect.CommandLine.Abstractions
require_dependency Respect.CommandLine.Testing Respect.CommandLine

# The Typed package ships its source generator as an analyzer asset, not a runtime dependency.
typed_package="${nupkg[Respect.CommandLine.Typed]:-}"
if [[ -n "$typed_package" ]]; then
    if ! unzip -l "$typed_package" 'analyzers/dotnet/cs/Respect.CommandLine.Typed.Generators.dll' >/dev/null 2>&1; then
        echo "verify-pack: Respect.CommandLine.Typed has no analyzers/dotnet/cs/Respect.CommandLine.Typed.Generators.dll." >&2
        failures=1
    fi
fi

# The Analyzers package is a Roslyn analyzer/code-fix package: its payloads are analyzer DLLs.
analyzer_package="${nupkg[Respect.CommandLine.Analyzers]:-}"
if [[ -n "$analyzer_package" ]]; then
    for payload in \
        'analyzers/dotnet/cs/Respect.CommandLine.Analyzers.dll' \
        'analyzers/dotnet/cs/Respect.CommandLine.Analyzers.CodeFixes.dll' \
        'analyzers.md'; do
        if ! unzip -l "$analyzer_package" "$payload" >/dev/null 2>&1; then
            echo "verify-pack: Respect.CommandLine.Analyzers has no $payload." >&2
            failures=1
        fi
    done
fi

# The Templates package is a dotnet new template package, not a library: its payload is content.
template_package="${nupkg[Respect.CommandLine.Templates]:-}"
if [[ -n "$template_package" ]]; then
    if ! unzip -l "$template_package" 'content/respect-cli/.template.config/template.json' >/dev/null 2>&1; then
        echo "verify-pack: Respect.CommandLine.Templates has no content/respect-cli/.template.config/template.json." >&2
        failures=1
    fi
fi

# The Migration package is a dotnet tool: its payload is the bundled tool under tools/net8.0/any.
migration_package="${nupkg[Respect.CommandLine.Migration]:-}"
if [[ -n "$migration_package" ]]; then
    for payload in \
        'tools/net8.0/any/DotnetToolSettings.xml' \
        'tools/net8.0/any/Respect.CommandLine.Migration.dll' \
        'tools/net8.0/any/Respect.CommandLine.dll' \
        'tools/net8.0/any/Microsoft.CodeAnalysis.CSharp.dll' \
        'tools/net8.0/any/Microsoft.CodeAnalysis.dll'; do
        if ! unzip -l "$migration_package" "$payload" >/dev/null 2>&1; then
            echo "verify-pack: Respect.CommandLine.Migration has no $payload." >&2
            failures=1
        fi
    done
fi

if ((failures)); then
    echo "verify-pack: FAILED" >&2
    exit 1
fi

echo "verify-pack: ${#packages[@]} packages and $(( ${#packages[@]} - 2 )) symbol packages verified."
