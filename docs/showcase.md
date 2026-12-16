# Showcase

These are runnable first-party examples from this repository. They are real projects built and
tested in CI, not mock-ups, and they show what Respect.CommandLine does today.

First-party samples stay labeled as first-party examples. Third-party production users are added
when they meet the [criteria below](#criteria-for-listing-real-users); no unverified logos, quotes,
or adopters are listed.

## Runnable examples

### Sample.Cookbook — the broad tour

[`samples/Sample.Cookbook`](../samples/Sample.Cookbook/Program.cs) is a compiled host with static
and dynamic recipes: descriptor options, validation, schema and structured output, a typed command,
grouped commands with completion, MCP projection, and a hidden in-process self-check.

```sh
dotnet build samples/Sample.Cookbook/Sample.Cookbook.csproj
samples/Sample.Cookbook/bin/Debug/net10.0/cookbook --help
samples/Sample.Cookbook/bin/Debug/net10.0/cookbook build -j 4 src/App.csproj --json
samples/Sample.Cookbook/bin/Debug/net10.0/cookbook greet Ada --times 2 --style jsonl
samples/Sample.Cookbook/bin/Debug/net10.0/cookbook mcp describe
samples/Sample.Cookbook/bin/Debug/net10.0/cookbook self-check
```

The `self-check` command exercises dynamic registration, plugins, testing helpers, captured
execution, and observability in process. See the [Cookbook](cookbook.md) guide for the recipes.

### Sample.Typed — attributes, source generation, and AOT

[`samples/Sample.Typed`](../samples/Sample.Typed/Program.cs) declares a command with attributes
and `[Command]`/`[Option]`/`[Argument]`/`[Flag]`/`[Passthrough]` plus `[TypedHandler]` and a
`[TypedApplication]` host; the source generator produces the descriptor, binder, enum mapping,
generated `CreateBuilder()`/`Build()` host, and the same command is exposed as an MCP tool.

```sh
dotnet build samples/Sample.Typed/Sample.Typed.csproj
samples/Sample.Typed/bin/Debug/net10.0/Sample.Typed greet Ada --times 2 --upper
samples/Sample.Typed/bin/Debug/net10.0/Sample.Typed greet Ada --style jsonl
samples/Sample.Typed/bin/Debug/net10.0/Sample.Typed greet --help
samples/Sample.Typed/bin/Debug/net10.0/Sample.Typed mcp describe
```

The project enables `PublishAot`, and CI publishes it to prove the generated descriptor, binder,
enum switch, passthrough handling, and MCP projection compile under Native AOT with trim/AOT
warnings treated as errors. The same binary is the target of the MCP conformance harness; see
[MCP conformance](mcp-conformance.md).

### Sample.McpHttp — Streamable HTTP MCP host

[`samples/Sample.McpHttp`](../samples/Sample.McpHttp/Program.cs) is a minimal ASP.NET Core host
that registers a Respect application with `.AddRespectMcp()` and `.MapRespectMcp()`, binds an
ephemeral loopback port, and prints the MCP endpoint URL.

```sh
dotnet run --project samples/Sample.McpHttp
# prints: RESPECT_MCP_HTTP_URL=http://127.0.0.1:<port>/mcp
```

Use the printed URL from an MCP HTTP client; the server exposes the read-only `sample.greet` tool
with a declared output schema and serves JSON/SSE responses, session handling, and the transport
guards described in [MCP over Streamable HTTP](mcp-http.md). Stop it with Ctrl+C. Package behavior
is covered by the ASP.NET Core test suite, and the external HTTP conformance harness drives this
sample over a real loopback endpoint with the official SDK transport and raw modern requests:

```sh
bash scripts/mcp-conformance/run-http.sh --strict
```

See [MCP conformance](mcp-conformance.md#streamable-http-conformance) for coverage and limits.

### Sample.Aot — Native AOT engine proof

[`samples/Sample.Aot`](../samples/Sample.Aot/Program.cs) is a small registry-based host published
as a native executable to demonstrate that the engine's registration, routing, parsing, help,
`--json`, and completion paths work under Native AOT.

```sh
dotnet publish samples/Sample.Aot -c Release -o aot
./aot/Sample.Aot echo --upper hello
./aot/Sample.Aot echo hello --json
./aot/Sample.Aot echo --help
```

On Windows the published executable is `aot/Sample.Aot.exe`. `Sample.Aot` pairs with
`Sample.CompletionFrontend` for the cached-completion walkthrough in
[Cached completion](completion-cache.md).

### Migration tooling — `Respect.CommandLine.Migration` and analyzers

The migration scanner is a `dotnet tool` that reports concrete Respect equivalents for
System.CommandLine constructs without modifying source files:

```sh
dotnet tool install --global Respect.CommandLine.Migration
respect-migrate scan src --format markdown
respect-migrate scan . --json --fail-on blockers
```

For in-IDE diagnostics and safe code fixes, add the analyzer package to the project being
migrated:

```sh
dotnet add package Respect.CommandLine.Analyzers
```

The scanner and analyzers complement each other: the scanner inventories a tree without building
it, while the analyzer uses the compiler's semantic model for `RCLM001`–`RCLM024` diagnostics and
code fixes where a direct conversion is well defined. See [Migration tool](migration-tool.md) and
[Analyzers](analyzers.md) for rules, limitations, and exit codes.

## Other first-party samples

| Sample | What it demonstrates |
|---|---|
| [`Sample.Cli`](../samples/Sample.Cli/Program.cs) | Static CLI host (`acme`) with grouped commands, completion, and plugin discovery. |
| [`Sample.Plugin`](../samples/Sample.Plugin/SamplePlugin.cs) | A plugin referencing only `Respect.CommandLine.Abstractions`. |
| [`Sample.Worker`](../samples/Sample.Worker/Program.cs) | Out-of-process worker over the stdio protocol. |
| [`Sample.CompletionFrontend`](../samples/Sample.CompletionFrontend/Program.cs) | AOT-published completion frontend for cached completion. |

## Criteria for listing real users

Third-party entries are added only when all of these are true:

1. A real organization or project uses a published Respect.CommandLine package in production or
   in an actively maintained project.
2. The use is publicly verifiable through a repository, product page, or public case study, and
   the organization has given permission to be listed.
3. A maintainer has verified the description and that it refers to actual usage, not an
   evaluation or a dependency without integration.
4. The listing is a short factual description with a link; it is not a paid endorsement.

Entries are removed on request. To nominate a project, open an issue with the link and a short
description of how it uses Respect.CommandLine.
