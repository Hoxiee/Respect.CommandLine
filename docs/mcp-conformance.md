# MCP conformance verification

`Respect.CommandLine.Mcp` is verified from the outside by versioned harnesses in
`scripts/mcp-conformance/` that drive `samples/Sample.Typed` over the real stdio transport and
`Respect.CommandLine.Mcp.AspNetCore` through `samples/Sample.McpHttp` over real loopback Streamable
HTTP. Both use the official TypeScript SDK (`@modelcontextprotocol/sdk`, pinned to `1.32.2` in
`scripts/mcp-conformance/package.json` and `package-lock.json`) as the primary client, plus direct
JSON-RPC 2.0 frames for the protocol revision that the pinned SDK does not yet speak.

The server's stateless `2026-07-28` revision is newer than the latest revision implemented by SDK
`1.32.2` (`2025-11-25`). The harness therefore uses the official SDK for the legacy `initialize`
handshake, tools, resources, and security behavior, and sends hand-built newline-delimited
JSON-RPC 2.0 frames for `2026-07-28` (`server/discover`, per-request `_meta`, `resultType`, caching,
and `input_required` confirmation). It also drives older legacy revisions and confirmation
requests at the wire level. No automated test claims that a desktop MCP client or a newer SDK
supports `2026-07-28` today.

## Run it

Prerequisites:

- .NET SDK satisfying `global.json` (10.0.x; this checkout uses 10.0.113) to build `samples/Sample.Typed`.
- Node.js 20 or newer and npm (the harness was run locally on Node 26.12.0 / npm 12.2.1; CI uses Node 22).
- A POSIX shell (`bash`) for `run.sh`; the Node harness itself only needs Node and the built executable.

Exact command from the repository root:

```sh
bash scripts/mcp-conformance/run.sh
```

`run.sh` builds `samples/Sample.Typed` in Debug (unless `MCP_CONFORMANCE_SKIP_BUILD=1`), resolves
the built executable through MSBuild, runs `npm ci` if `scripts/mcp-conformance/node_modules` is
missing, and launches `conformance.mjs` with `--server`. When `RESPECT_MCP_SERVER` is set, it
uses that executable directly, skips the sample build and MSBuild resolution, and still requires
the path to be executable. It does not commit `node_modules`.

The Streamable HTTP harness is a separate entry point so the default stdio run stays unchanged:

```sh
bash scripts/mcp-conformance/run-http.sh --strict
```

`run-http.sh` builds `samples/Sample.McpHttp` in Debug (unless `MCP_CONFORMANCE_SKIP_BUILD=1`),
resolves the built executable through MSBuild, runs `npm ci` if needed, and launches
`http-conformance.mjs`; `RESPECT_MCP_HTTP_SERVER` overrides the executable, and
`CONFIGURATION` selects the build configuration. The sample binds `http://127.0.0.1:0`, prints one
`RESPECT_MCP_HTTP_URL=http://127.0.0.1:<port>/mcp` line when ready, and exits cleanly on
SIGTERM/SIGINT. The harness parses that line, runs its checks, and terminates the child in
`finally`. Direct invocation after a build and `npm ci`:

```sh
cd scripts/mcp-conformance
node http-conformance.mjs --server ../../samples/Sample.McpHttp/bin/Debug/net10.0/Sample.McpHttp
```

To run the Node harness directly after a build and `npm ci`:

```sh
cd scripts/mcp-conformance
npm ci --no-audit --no-fund
node conformance.mjs --server ../../samples/Sample.Typed/bin/Debug/net10.0/Sample.Typed
```

Other entry points:

- `RESPECT_MCP_SERVER=/path/to/Sample.Typed bash scripts/mcp-conformance/run.sh`
- `cd scripts/mcp-conformance && npm test` (uses the default Debug `net10.0` sample output)
- `bash scripts/mcp-conformance/run.sh --strict` is accepted for compatibility and runs the same
  hard assertions; the harness exits non-zero on any failure.

## Automated coverage

The harness exits `0` against the current server (`24 passed, 0 failed` locally). It covers:

- **Official SDK / legacy `2025-11-25`**
  - `initialize` handshake, negotiated server info, capabilities, instructions, and `ping`.
  - `tools/list` shape: stable command id `sample.greet`, title, description, JSON input schema
    (`required`, property types, bounds, enum, defaults, `passthrough`, `additionalProperties:
    false`), `outputSchema` with open `properties.data` and a root `if`/`then` conditional that
    applies the command payload schema only to `status: "Success"`, and annotations.
  - `tools/call` success returning `structuredContent` with the contract-version 2 envelope, human
    text blocks, and a trailing JSON text block matching `structuredContent`.
  - Defaults, enum values (`style: "jsonl"`), and `passthrough` array binding.
  - Invalid argument shape failures (`RCL1002` unknown argument, `RCL1008` missing required
    argument, `RCL1006` wrong JSON type), each returning `isError: true` with diagnostics and
    exit code `2`.
  - Unknown tool name as a JSON-RPC `-32602` protocol error.
  - `resources/list`, `resources/templates/list`, and `resources/read` for `respect://commands`,
    `respect://commands/sample.greet`, and `respect://schema/output`, including MIME types and
    document shapes.
  - Unknown resource URI returning the legacy error code `-32002`.
- **Official SDK / security and runtime flags**
  - `--deny sample.greet` removes the tool from `tools/list` and refuses calls with `RCL4001`.
  - `--read-only` hides non-read-only tools and refuses calls with `RCL4001`.
  - `--allow sample.*` exposes and permits the matching tool.
  - `--confirm all` without client elicitation fails closed with `RCL4002` and a remedy.
- **Raw legacy wire**
  - Negotiated feature gates for `2024-11-05`, `2025-03-26`, and `2025-06-18` (title,
    annotations, output schema, and structured content appear at their documented revisions).
  - Unknown requested protocol version negotiates `2025-11-25`.
  - Legacy client elicitation: server sends `elicitation/create` (`mode: "form"`, boolean
    `confirm` field); accept runs the handler, decline returns `RCL4003`, and a client without
    elicitation gets `RCL4002`.
  - `--audit FILE` writes JSON Lines records for completed calls, failed tool validation, and
    resource reads.
- **Raw modern `2026-07-28` wire**
  - `server/discover` returns `supportedVersions: ["2026-07-28"]`, capabilities, instructions,
    `serverInfo` in `_meta`, `ttlMs: 0`, `cacheScope: "public"`, and `resultType: "complete"`.
  - Missing `_meta` or client capabilities is `-32602`; unsupported requested version is `-32022`
    with `{supported, requested}` data; `ping` is method-not-found `-32601`; non-null cursors
    are rejected with `-32602`; unknown modern resources use `-32602`.
  - `tools/list` and `tools/call` carry `resultType`, `serverInfo`, and caching fields; success
    and failure envelopes match the wire content, including failure diagnostics.
  - Resources list/templates/read include modern caching and result metadata.
  - Modern confirmation: without elicitation capability returns `RCL4002`; with
    `clientCapabilities.elicitation` returns `resultType: "input_required"` with
    `inputRequests.confirm` and a `requestState`; an accepted retry succeeds once, reuse and
    tampering return `RCL4003`, and a declined response returns `RCL4003`.
  - `--deny` hides and refuses tools on the modern path with `RCL4001`.
- **CLI surfaces**
  - `mcp describe` returns the manifest (server identity, modern and legacy protocol versions,
    tools, resources, templates).
  - `mcp config --client claude`, `cursor`, and `vscode` emit the expected `mcpServers` or
    `servers` JSON (`type: "stdio"` for VS Code), including `--name` and `--command`.

The stdio harness does not test Streamable HTTP; that transport has its own harness below.

## Streamable HTTP conformance

`http-conformance.mjs` (`11 passed, 0 failed` locally) drives `samples/Sample.McpHttp` over a real
loopback Kestrel endpoint with the official SDK's `StreamableHTTPClientTransport` and
`Client`. The sample exposes one read-only `sample.greet` command with a declared payload
`outputSchema` and returns the standard Respect result envelope. Coverage:

- **Process and transport**
  - Spawns the sample, waits for the parseable `RESPECT_MCP_HTTP_URL=...` line on an ephemeral
    loopback port, and parses/validates the HTTP endpoint.
- **Official SDK HTTP / negotiated legacy `2025-11-25`**
  - `StreamableHTTPClientTransport` connects with the `initialize` handshake, receives a non-empty
    `Mcp-Session-Id`, negotiates `2025-11-25`, exposes server info/capabilities, and answers
    `ping`.
  - `tools/list` asserts title, description, `readOnlyHint`, input schema (`required`,
    property types, defaults, `additionalProperties: false`), and `outputSchema` with the
    conditional Success payload schema for `message`/`times`. The harness compiles that schema
    with `AjvJsonSchemaValidator` and validates success and failure envelopes.
  - High-level `tools/call` success returns `structuredContent` matching the trailing JSON text
    block, plus defaults/flag handling. Invalid arguments (`RCL1002` unknown argument,
    `RCL1008` missing argument, `RCL1006` wrong type) return `isError: true` envelopes with
    diagnostics through high-level `callTool`. Unknown tool (`-32602`) and unknown resource
    (`-32002`) are protocol errors.
  - High-level `resources/list`, `resources/templates/list`, and `resources/read` cover
    `respect://commands`, `respect://commands/sample.greet`, and `respect://schema/output`
    with their MIME types and document shapes.
  - Session behavior at the wire level: a legacy request without `Mcp-Session-Id` is `400`,
    unknown session is `404`, `DELETE` terminates (`200`), subsequent use is `404`, and a second
    `DELETE` is `404`.
- **Raw modern HTTP / `2026-07-28` wire**
  - Stateless `server/discover`, `tools/list`, and `tools/call` success/failure with per-request
    `_meta`, `resultType: "complete"`, caching fields, and no `Mcp-Session-Id` response header.
- **HTTP security and methods**
  - Default loopback guards reject a foreign `Host` and foreign `Origin` with `403`; matching
    loopback `Host`, same-origin `Origin`, and omitted `Origin` succeed. Unsupported methods
    return `405` with `Allow: GET, POST, DELETE`.

Limitations: this harness uses the official SDK's HTTP transport for the negotiated legacy
revision only; `2026-07-28` over HTTP is checked with raw HTTP JSON-RPC requests because SDK
`1.32.2` does not speak that revision yet. Interactive GUI MCP clients are not launched or
exercised. Prompts, completions, logging subscriptions, pagination, and arbitrary elicitation
schemas are not implemented by the server (see `docs/mcp.md`) and are not covered here.
Declarative annotations and policies are metadata; the harness verifies the protocol refusals,
not OS sandboxing.
Declarative annotations and policies are metadata; the harness verifies the protocol refusals,
not OS sandboxing.

## Output schema validation

Every typed tool advertises its envelope schema with `properties.data` left open (`{}`) and a
root conditional that applies the command payload schema only to success envelopes:

```json
{
  "if": {
    "properties": { "status": { "const": "Success" } },
    "required": ["status"]
  },
  "then": {
    "properties": {
      "data": { "type": "object", "properties": { "...": {} }, "required": ["..."] }
    }
  }
}
```

Success envelopes must carry the command's declared payload shape under `data`. Failure envelopes
(`isError: true`, status `UsageError`, `Failure`, or `Cancelled`) skip the `then` branch, so their
`data` may be `null` or partial/arbitrary without a client-side schema validation failure.

The harness asserts the schema shape from `tools/list` and compiles the advertised schema with the
official SDK's `AjvJsonSchemaValidator` to check that a valid Success payload validates, a missing
or wrong-typed Success payload is rejected, and failure envelopes with `data: null` or partial
failure data validate. It also runs `tools/list` before `tools/call` so the official SDK caches and
compiles the schema, then calls error-producing tools through high-level `callTool` and asserts
that `RCL1002`, `RCL1006`, `RCL1008`, `RCL4001`, and `RCL4002` results are returned as
`isError: true` envelopes with no client-side validation failure. `RCL4003` confirmation failures
are asserted at the wire level for legacy elicitation and modern `input_required` reuse/decline.

## CI workflow

`.github/workflows/mcp-conformance.yml` runs on pushes and pull requests to `master` and on
`workflow_dispatch` on `ubuntu-latest`:

1. checkout;
2. `actions/setup-dotnet` using `global.json`;
3. `actions/setup-node` with Node 22 and npm caching keyed by
   `scripts/mcp-conformance/package-lock.json`;
4. `dotnet build samples/Sample.Typed/Sample.Typed.csproj --configuration Debug --nologo`;
5. `npm ci --no-audit --no-fund` in `scripts/mcp-conformance`;
6. `bash scripts/mcp-conformance/run.sh` with `MCP_CONFORMANCE_SKIP_BUILD=1` so the workflow
   builds once and the script reuses the built executable.

The workflow requires no secrets, desktop applications, or network services beyond the standard
package restores; it validates the YAML workflow and runs only the external stdio harness, not the
full repository test suite. The HTTP harness can be run locally with
`bash scripts/mcp-conformance/run-http.sh --strict`; adding it to CI requires an extra sample build
and `run-http.sh` step in the same workflow.

## Manual client matrix

These interactive desktop/editor clients cannot be launched and completed headlessly in this
repository's automation (they need app installation, login, and user approval). No manual runs in
these clients are claimed here. The `mcp config` JSON shapes they consume are covered by the
automated CLI tests above.

| Client | Generate config | Where to add it | Manual checks | Automated status |
|---|---|---|---|---|
| Claude Desktop | `Sample.Typed mcp config --client claude --command /abs/path/Sample.Typed` | `claude_desktop_config.json` (`mcpServers.<name>`) | Restart the app; confirm the server shows `sample.greet`; call with `{"name":"Ada"}` and inspect the structured result; call with `{"name":"Ada","bogus":1}` and confirm the client surfaces `RCL1002` diagnostics instead of a structuredContent schema validation error | Not run; config shape automated only |
| Cursor | `Sample.Typed mcp config --client cursor --command /abs/path/Sample.Typed` | Cursor MCP settings (`mcpServers.<name>`) | Enable the server; run `sample.greet` from Agent; verify resources if exposed by the client; test a denied/confirmation setup with `args: ["mcp","serve","--deny","sample.greet"]` or `--confirm all` | Not run; config shape automated only |
| VS Code | `Sample.Typed mcp config --client vscode --command /abs/path/Sample.Typed` | `.vscode/mcp.json` (`servers.<name>`, `"type":"stdio"`) | Start the server from the MCP config; call `sample.greet`; verify `structuredContent` and JSON envelope content; restart and confirm no stale catalog assumptions | Not run; config shape automated only |

Desktop clients negotiate their own legacy/current protocol revisions and may differ in resource,
elicitation, or output-schema validation support. The `2026-07-28` revision is currently verified
at the wire level only until an official client ships support; legacy `2025-11-25` is verified
with the pinned official SDK. For manual confirmation checks, a client that does not declare
elicitation is expected to fail closed with `RCL4002` under `--confirm all`, not to execute the
tool.
