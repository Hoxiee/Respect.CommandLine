# Roadmap

This page describes the current direction of Respect.CommandLine. It is not a date-based
commitment: priorities follow user feedback, compatibility obligations in
[Versioning](docs/versioning.md), and what can be verified with runnable tests and benchmarks.
Released changes are recorded in [CHANGELOG.md](CHANGELOG.md); the current stable release and known
limits are in [README.md](README.md).

## Recently completed

- **1.0.0 stable foundation.** Immutable command descriptors, dynamic catalog registration, parsing,
  binding, help, `--json` output, diagnostics, shell completion, plugins, out-of-process workers,
  testing helpers, and observability.
- **MCP server and conformance harness.** `Respect.CommandLine.Mcp` projects the catalog over
  stdio with generated tool schemas, resources, security policy, confirmation, and audit. The
  external harness in `scripts/mcp-conformance/` drives `samples/Sample.Typed` with the pinned
  official TypeScript SDK and raw modern/legacy frames, and runs in CI; see
  [MCP conformance](docs/mcp-conformance.md).
- **MCP over Streamable HTTP.** `Respect.CommandLine.Mcp.AspNetCore` serves the same projection
  over ASP.NET Core minimal APIs, with a minimal loopback host in `samples/Sample.McpHttp`,
  package tests, and a loopback conformance harness (`scripts/mcp-conformance/run-http.sh`); see
  [MCP over Streamable HTTP](docs/mcp-http.md).
- **Migration path.** `Respect.CommandLine.Migration` (`respect-migrate scan`) inventories
  System.CommandLine source trees without building them, and `Respect.CommandLine.Analyzers`
  provides Roslyn diagnostics and safe code fixes; see [Migration tool](docs/migration-tool.md) and
  [Analyzers](docs/analyzers.md).
- **Documentation and benchmarks.** The dependency-free docs site, runnable cookbook and samples,
  and reproducible MCP/startup benchmarks; see [Showcase](docs/showcase.md) and
  [Benchmarks](docs/benchmarks.md).

## Now

- **Typed generator fast path.** `[TypedApplication]` + `[TypedHandler]` now generate a packed
  route table and direct fast invocation layer for fixed typed CLIs while retaining the full static
  application for help, MCP, diagnostics, and complex declarations. Benchmarks show 1000-command
  process startup at 27.6 ms and in-process invocation at 0.003 ms / 744 B; see
  [Benchmarks](docs/benchmarks.md). Next candidates are generated fast help/MCP paths and
  generator diagnostics for application-level conflicts.
- **1.1.0 release (prepared; signed publish pending).** The release changes include the HTTP MCP
  transport, migration tooling and analyzers, conformance harnesses, benchmarks, release
  automation, docs deployment, performance work, and docs site. The repository version and shipped
  public API baselines are updated for `1.1.0`, the changelog is finalized, and the release
  dry-run verifies format, tests, packages, SBOM, provenance attestations, and clean-cache package
  installs. Publishing to NuGet still requires the repository signing secrets
  (`NUGET_SIGNING_CERT_BASE64`, `NUGET_SIGNING_CERT_PASSWORD`) and the NuGet Trusted Publishing
  policy; until maintainers complete that step, the latest published stable version remains
  `1.0.0`.
- **GitHub Pages docs deployment.** `scripts/build-docs-site.mjs` builds the Markdown guides into a
  static site, `.github/workflows/docs.yml` builds and deploys it on pushes to `master`, and the
  repository's GitHub Pages source is set to GitHub Actions at
  <https://hoxiee.github.io/Respect.CommandLine/>.
- **External adoption (pending).** There are no verified third-party production users listed yet.
  We are looking for early adopters and will add entries to [Showcase](docs/showcase.md) only when
  they meet the stated criteria.

## Next

- **Learn from real 1.1.0 adopters.** Collect feedback from applications using the published
  packages, especially migration tooling, MCP integration, and Native AOT scenarios; turn
  reproducible defects and adoption blockers into fixes and docs.
- **Keep MCP conformance current.** Run the HTTP conformance harness in CI alongside the stdio
  job, re-run both harnesses against MCP protocol revisions, and update the documented client
  matrix (Claude Desktop, Cursor, VS Code) as clients and the specification change. Automated
  config-shape checks are not a substitute for manual client runs.
- **Improve the documented limits where justified.** Known gaps are listed in
  [README.md](README.md), including single-worker out-of-process invocation, host-owned HTTP
  concerns (TLS termination, CORS, rate limiting, distributed sessions), JSON Schema covering the
  wire shape rather than runtime validation, and MCP features not implemented (prompts,
  completions, resource subscriptions, logging, tasks).

## Later

- **Evaluate deeper process and MCP capabilities only with demonstrated demand**, such as worker
  reuse/pooling or additional MCP protocol features, without weakening the descriptor data model,
  diagnostics, or security boundaries.
- **Broaden performance and platform coverage** as real workloads appear, guided by reproducible
  benchmarks rather than unverified claims.

Have a concrete need or a production example that fits the criteria? Open an issue using the
repository templates or start a discussion via the issue tracker.
