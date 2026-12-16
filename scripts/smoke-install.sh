#!/usr/bin/env bash
#
# Clean-cache installation smoke for the packed Respect.CommandLine packages.
#
# Installs the template and dotnet tool and restores compiled projects with an isolated NuGet cache
# and CLI home. PackageSourceMapping pins every Respect.* package to the local packed feed; only
# Microsoft/System framework targeting packs may fall back to nuget.org when the SDK lacks them.
#
# Usage:
#   scripts/smoke-install.sh [--packages-dir DIR]
#
# Defaults:
#   --packages-dir artifacts

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo_root"

fail() {
    echo "smoke-install: $*" >&2
    exit 1
}

packages_dir="artifacts"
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
        -h|--help)
            sed -n '1,13p' "${BASH_SOURCE[0]}"
            exit 0
            ;;
        *)
            fail "unknown argument: $1"
            ;;
    esac
done

version_prefix="$(sed -n 's:.*<VersionPrefix>\([^<]*\)</VersionPrefix>.*:\1:p' Directory.Build.props | head -n1 | tr -d '[:space:]')"
version_suffix="$(sed -n 's:.*<VersionSuffix>\([^<]*\)</VersionSuffix>.*:\1:p' Directory.Build.props | head -n1 | tr -d '[:space:]')"
version="$version_prefix${version_suffix:+-$version_suffix}"
[[ -n "$version" ]] || fail "could not read the version from Directory.Build.props."

[[ -d "$packages_dir" ]] || fail "package directory '$packages_dir' does not exist."
packages_dir="$(cd "$packages_dir" && pwd)"
for package in \
    "Respect.CommandLine.$version.nupkg" \
    "Respect.CommandLine.Mcp.AspNetCore.$version.nupkg" \
    "Respect.CommandLine.Testing.$version.nupkg" \
    "Respect.CommandLine.Analyzers.$version.nupkg" \
    "Respect.CommandLine.Templates.$version.nupkg" \
    "Respect.CommandLine.Migration.$version.nupkg"; do
    [[ -f "$packages_dir/$package" ]] || fail "missing package $package in $packages_dir. Run dotnet pack first."
done

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

export HOME="$tmp/home"
export DOTNET_CLI_HOME="$tmp/home"
export NUGET_PACKAGES="$tmp/nuget-packages"
export DOTNET_NOLOGO=1
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
mkdir -p "$HOME" "$NUGET_PACKAGES"

cat >"$tmp/NuGet.Config" <<EOF
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="respect-local" value="$packages_dir" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="respect-local">
      <package pattern="Respect.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="Microsoft.*" />
      <package pattern="System.*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
EOF

copy_config() {
    cp "$tmp/NuGet.Config" "$1/NuGet.Config"
}

echo "== template package: respect-cli"
template_hive="$tmp/template-hive"
dotnet new install "$packages_dir/Respect.CommandLine.Templates.$version.nupkg" \
    --debug:custom-hive "$template_hive" >/dev/null
dotnet new respect-cli -n SmokeCli -o "$tmp/SmokeCli" --Framework net10.0 --RespectVersion "$version" \
    --debug:custom-hive "$template_hive" >/dev/null
copy_config "$tmp/SmokeCli"
dotnet restore "$tmp/SmokeCli/SmokeCli.csproj" --configfile "$tmp/NuGet.Config" --nologo >/dev/null
dotnet build "$tmp/SmokeCli/SmokeCli.csproj" --no-restore --configuration Debug --nologo >/dev/null
smoke_cli="$tmp/SmokeCli/bin/Debug/net10.0/SmokeCli"
[[ -x "$smoke_cli" ]] || smoke_cli="$smoke_cli.dll"
if [[ "$smoke_cli" == *.dll ]]; then
    output="$(dotnet "$smoke_cli" greet --name Ada --json)"
else
    output="$("$smoke_cli" greet --name Ada --json)"
fi
grep -q '"status":"Success"' <<<"$output" || fail "generated template greet did not return a success envelope: $output"
grep -q '"message":"Hello, Ada!"' <<<"$output" || fail "generated template greet returned unexpected data: $output"
mcp_describe="$("${smoke_cli%.dll}" mcp describe 2>/dev/null || dotnet "$smoke_cli" mcp describe)"
grep -q '"name": *"smokecli.greet"' <<<"$mcp_describe" || fail "generated template mcp describe did not expose smokecli.greet."

echo "== analyzer package restores as a build-time asset"
dotnet add "$tmp/SmokeCli/SmokeCli.csproj" package Respect.CommandLine.Analyzers \
    --version "$version" --source "$packages_dir" --no-restore >/dev/null
dotnet restore "$tmp/SmokeCli/SmokeCli.csproj" --configfile "$tmp/NuGet.Config" --nologo >/dev/null
dotnet build "$tmp/SmokeCli/SmokeCli.csproj" --no-restore --configuration Debug --nologo >/dev/null

echo "== testing package and framework package restore and run"
mkdir -p "$tmp/SmokeTesting"
cat >"$tmp/SmokeTesting/SmokeTesting.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Respect.CommandLine" Version="VERSION" />
    <PackageReference Include="Respect.CommandLine.Testing" Version="VERSION" />
  </ItemGroup>
</Project>
EOF
sed -i "s/VERSION/$version/g" "$tmp/SmokeTesting/SmokeTesting.csproj"
cat >"$tmp/SmokeTesting/Program.cs" <<'EOF'
using Respect.CommandLine;
using Respect.CommandLine.Testing;

var application = StaticCommandLineApplication.Create("smoke")
    .Command("smoke.ok", command => command.Summary("Okay."), _ => 0)
    .Build();
var result = await new CommandTestHost(application).RunAsync("ok");
result.AssertSuccess();
Console.WriteLine("testing-ok");
EOF
copy_config "$tmp/SmokeTesting"
dotnet restore "$tmp/SmokeTesting/SmokeTesting.csproj" --configfile "$tmp/NuGet.Config" --nologo >/dev/null
dotnet build "$tmp/SmokeTesting/SmokeTesting.csproj" --no-restore --configuration Debug --nologo >/dev/null
testing_output="$(dotnet "$tmp/SmokeTesting/bin/Debug/net10.0/SmokeTesting.dll")"
[[ "$testing_output" == "testing-ok" ]] || fail "testing package smoke returned: $testing_output"

echo "== Streamable HTTP package restores and compiles"
mkdir -p "$tmp/SmokeHttp"
cat >"$tmp/SmokeHttp/SmokeHttp.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <AllowMissingPrunePackageData>true</AllowMissingPrunePackageData>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Respect.CommandLine.Mcp.AspNetCore" Version="VERSION" />
  </ItemGroup>
</Project>
EOF
sed -i "s/VERSION/$version/g" "$tmp/SmokeHttp/SmokeHttp.csproj"
cat >"$tmp/SmokeHttp/Program.cs" <<'EOF'
using Respect.CommandLine;

var builder = WebApplication.CreateBuilder(args);
var application = StaticCommandLineApplication.Create("smoke")
    .Command("smoke.ok", command => command.Summary("Okay."), _ => 0)
    .AddMcp()
    .Build();
builder.Services.AddRespectMcp(application);
var app = builder.Build();
app.MapRespectMcp();
Console.WriteLine("http-package-ok");
EOF
copy_config "$tmp/SmokeHttp"
dotnet restore "$tmp/SmokeHttp/SmokeHttp.csproj" --configfile "$tmp/NuGet.Config" --nologo >/dev/null
dotnet build "$tmp/SmokeHttp/SmokeHttp.csproj" --no-restore --configuration Debug --nologo >/dev/null

echo "== migration dotnet tool installs and runs"
dotnet tool install Respect.CommandLine.Migration --tool-path "$tmp/tools" \
    --add-source "$packages_dir" --version "$version" >/dev/null
tool_version="$("$tmp/tools/respect-migrate" --version)"
grep -q "$version" <<<"$tool_version" || fail "respect-migrate --version returned: $tool_version"
mkdir -p "$tmp/scan"
cat >"$tmp/scan/Program.cs" <<'EOF'
using System.CommandLine;
var root = new RootCommand("demo");
root.SetAction(_ => 0);
EOF
scan_output="$("$tmp/tools/respect-migrate" scan "$tmp/scan" --format json)"
grep -q '"rule": *"SCL001"' <<<"$scan_output" || fail "respect-migrate scan did not report SCL001."
grep -q '"rule": *"SCL005"' <<<"$scan_output" || fail "respect-migrate scan did not report SCL005."

echo "smoke-install: all clean-cache package checks passed."
