# MCP Streamable HTTP

`Respect.CommandLine.Mcp.AspNetCore` serves the same Respect.CommandLine MCP projection over the
Streamable HTTP transport on ASP.NET Core minimal APIs. It reuses `McpServer`'s catalog projection,
tool policy, confirmation, audit, progress, resources, annotations, and output schemas; only the
JSON-RPC framing and session transport are HTTP-specific.

```sh
dotnet add package Respect.CommandLine.Mcp.AspNetCore
```

The package targets `net8.0` and `net10.0`, uses the `Microsoft.AspNetCore.App` framework reference,
and adds no runtime NuGet packages.

## Setup

Register the application and map the endpoint:

```csharp
using Respect.CommandLine;

var application = StaticCommandLineApplication.Create("acme", "1.0.0", "Acme developer tools.")
    .Command(
        "acme.echo",
        command => command
            .Summary("Echo a value.")
            .ReadOnly()
            .Argument("value", argument => argument.Required()),
        context =>
        {
            var value = context.Values.GetValue<string>("value");
            context.Output.AddData("value", value);
            return 0;
        })
    .Build();

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRespectMcp(application, new McpHttpOptions
{
    Path = "/mcp",
});
var app = builder.Build();
app.MapRespectMcp();
app.Run();
```

`AddRespectMcp` accepts a mutable `CommandLineApplication`, a sealed
`StaticCommandLineApplication`, or an existing `McpServer`. `MapRespectMcp()` resolves the
registered endpoint; `MapRespectMcp(application, options)` or `MapRespectMcp(server, options)` maps
one without service registration. The returned `IEndpointConventionBuilder` supports ordinary
ASP.NET Core conventions, including `RequireAuthorization()` and authorization middleware.

The endpoint handles:

| Method | Behavior |
|---|---|
| `POST` | Accepts a JSON-RPC request, notification, client response, or batch array. Requests return `application/json` or an SSE stream; notification-only and response-only posts return `202 Accepted` with no body. |
| `GET` | Opens an SSE stream carrying `notifications/tools/list_changed` for a mutable catalog. Requires `Accept: text/event-stream`. Concurrency is bounded by `MaxEventStreams`; additional streams receive `503 Service Unavailable`. |
| `DELETE` | Terminates the legacy session named by `Mcp-Session-Id` and returns `200 OK`. Missing header is `400`; unknown session is `404`. |

Other methods return `405 Method Not Allowed` with `Allow: GET, POST, DELETE`.

## HTTP protocol behavior

- `POST` requires `Content-Type: application/json` (otherwise `415`) and an `Accept` header that
  accepts both `application/json` and `text/event-stream` (otherwise `406`).
- Single JSON-RPC requests are answered with a JSON response unless the call needs an active stream.
  `tools/call` uses `text/event-stream` when the request has a progress token or when a legacy
  session negotiated elicitation and may need a server-to-client confirmation request. SSE events
  are JSON-RPC messages in `data:` lines (`event: message`); the stream closes after the final
  response event.
- JSON-RPC batches return one JSON array response in request order. Notifications and client
  responses inside a batch produce no array entry. A batch with only notifications or responses is
  `202 Accepted`. Stream mode is planned across the batch: a legacy `initialize` that declares
  elicitation followed by a destructive `tools/call` uses the SSE stream, and a batch containing
  `initialize` sets `Mcp-Session-Id` before any response body starts even if an earlier batch
  message emits progress.
- Malformed JSON or an empty body is `400`; an invalid UTF-8 body is `400`; a body over the limit is
  `413 Payload Too Large`. Structural JSON-RPC errors are returned as normal JSON-RPC error objects.
  Unexpected server exceptions return JSON-RPC `-32603` with the generic message `Internal error.`
  and no exception details.
- `notifications/cancelled` cancels the matching in-flight request for a legacy session and
  suppresses its JSON-RPC response, including when cancellation arrives during a hanging handler or
  before any progress write. Other requests continue normally. Client disconnect cancels the
  request token and running handler without leaving the server faulted.
- Legacy session creation is bounded by `MaxSessions`; when full (after opportunistic expiry
  pruning) `initialize` receives `503 Service Unavailable`. Idle sessions are evicted after
  `SessionIdleTimeout`.

### Legacy sessions

Legacy revisions (through `2025-11-25`) use the initialization handshake:

1. `POST` `initialize` without `Mcp-Session-Id`. A successful response includes a generated
   `Mcp-Session-Id` header.
2. Send that header on every subsequent legacy `POST`, `GET`, and `DELETE`.
3. A legacy request that needs a session but omits the header receives `400 Bad Request`; an
   unknown or terminated session receives `404 Not Found`.

Sessions live in process memory until `DELETE`, idle eviction, or endpoint shutdown. A session
tracks the negotiated legacy revision, whether the client declared elicitation, active request
cancellations, and pending server-initiated requests. With
`Confirmation = McpConfirmationPolicy.Destructive` and no host confirmation handler, an
elicitation-capable legacy client receives `elicitation/create` on the call's SSE stream and POSTs
the confirmation response back with the same request id and session header. A batch may combine
`initialize` and later legacy requests; the batch shares the in-flight session state and response
header.

### Modern stateless mode (2026-07-28)

Modern requests carry per-request metadata in `params._meta`:

```json
{
  "io.modelcontextprotocol/protocolVersion": "2026-07-28",
  "io.modelcontextprotocol/clientCapabilities": {}
}
```

No `initialize` handshake or `Mcp-Session-Id` is required; `server/discover`, `tools/list`,
`tools/call`, and resource methods are stateless per request and omit the session response header.
Modern destructive confirmation returns the ordinary `resultType: "input_required"` envelope, so it
does not need a server-to-client stream. A deployment with multiple replicas does not share session
state, pending confirmations, or legacy `Mcp-Session-Id` values; use sticky routing for legacy
sessions or modern stateless requests for multi-instance hosting.

## Configuration

`McpHttpOptions` is a record:

| Property | Default | Meaning |
|---|---|---|
| `Path` | `/mcp` | Route pattern; must start with `/`. |
| `Mcp` | `new McpOptions()` | Projection, security, confirmation, audit, and schema options used when the server is created from an application. Ignored when an existing `McpServer` is supplied. |
| `AllowedOrigins` | `null` | Exact origins allowed in the `Origin` header, or `*`. `null` accepts only same-origin browser requests (`http`/`https` scheme, host, and port matching the request). Requests without an `Origin` header are allowed. A disallowed or malformed Origin is `403 Forbidden`. |
| `AllowedHosts` | `null` | Host header allowlist for DNS-rebinding protection. When `null`, only loopback Host values (`localhost`, `127.0.0.1`, `::1`, optionally bracketed/with port, case-insensitive) are accepted; configure an explicit allowlist for hosted deployments. Entries match the full `Host` value with optional port, the host name without port, `*.example.com`, or `*` (explicit opt-in to any Host). A disallowed Host is `403 Forbidden`. |
| `MaxRequestBodyBytes` | `null` | Maximum POST body size; when `null`, `Mcp.MaxFrameBytes` (4 MiB by default) is used. Must be positive. |
| `MaxSessions` | `1024` | Maximum retained legacy sessions. New `initialize` receives `503 Service Unavailable` at capacity. Must be positive. |
| `SessionIdleTimeout` | `30 minutes` | Idle window before a legacy session is opportunistically evicted on lookup or creation. Sessions with in-flight requests or open GET streams are not idle. Must be positive. |
| `MaxEventStreams` | `64` | Maximum concurrent GET SSE streams. Additional GET streams receive `503 Service Unavailable` until a stream closes. Must be positive. |
| `AuthorizeAsync` | `null` | Optional request authorization hook; see below. |

The endpoint validates Host first, then Origin, then calls `AuthorizeAsync` before protocol
processing. The authorization hook is invoked for every `POST`, `GET`, and `DELETE`:

```csharp
var options = new McpHttpOptions
{
    AuthorizeAsync = async (context, cancellationToken) =>
    {
        if (context.Request.Headers["X-Api-Key"] == "secret")
        {
            return McpHttpAuthorizationResult.Allow;
        }

        return McpHttpAuthorizationResult.Deny(401, "API key required.");
    },
};
```

`Deny` defaults to `401 Unauthorized`; pass a status code such as `403` for a forbidden decision.
ASP.NET Core authentication/authorization (`RequireAuthorization()`, policies, middleware) remains
available on the mapped endpoint and is often the right place for bearer tokens; the hook is for
endpoint-local API-key or custom checks.

### Security, confirmation, progress, and audit

The HTTP endpoint delegates request handling to the same dispatcher as stdio `McpServer`, so the
following work identically:

- `McpOptions.ToolFilter`, `IncludeHidden`, `ExposeResources`, `IncludeBuiltInCommands`.
- `McpSecurityOptions` `AllowedTools`, `DeniedTools`, `ReadOnlyMode`, `Confirmation`,
  `ConfirmationTimeout`, `ConfirmationHandler`, and `AuditSink`.
- Legacy `--read-only`, `--allow`, `--deny`, `--confirm`, and `--audit` flags only affect the `mcp`
  command group itself; configure HTTP policy through `McpSecurityOptions` in host code.
- Modern `InputRequiredResult` confirmation retries and legacy SSE elicitation.
- `params._meta.progressToken` progress notifications on the POST SSE stream.
- `structuredContent`, text content blocks, diagnostics, remedies, and `outputSchema`.

Audit events from HTTP calls include tool name, command id, redacted arguments, outcome, and
duration exactly as described in [MCP server](mcp.md).

## Limitations

- Sessions are process-local and bounded in memory by `MaxSessions` with opportunistic
  `SessionIdleTimeout` eviction; there is no distributed session store.
- `GET` streams deliver catalog change notifications only and are capped by `MaxEventStreams`.
  Resource subscriptions, tasks, prompts, completion, and logging are not advertised; their methods
  return JSON-RPC method-not-found.
- Server-to-client legacy confirmation requests are sent on the `tools/call` POST SSE stream, not
  over a standalone `GET` stream.
- The endpoint does not configure CORS. Add ASP.NET Core CORS middleware if browser clients call it
  from another origin, and configure `AllowedOrigins` accordingly.
- TLS termination, reverse-proxy path prefixes, and rate limiting are host/runtime concerns. Size
  limits apply to the request body read by the endpoint; configure Kestrel's limits as well.
- Only one `McpHttpEndpoint` registration is resolved by parameterless `MapRespectMcp()`. Pass the
  server or application explicitly if you need multiple endpoints in one process.

## Conformance

`scripts/mcp-conformance/run-http.sh --strict` builds and drives `samples/Sample.McpHttp` with the
official TypeScript SDK's `StreamableHTTPClientTransport` plus raw HTTP checks for the
`2026-07-28` revision, session behavior, and default Host/Origin guards. See
[MCP conformance verification](mcp-conformance.md#streamable-http-conformance) for coverage and
limitations.

## Smoke commands

Build and test the package directly from the repository:

```sh
dotnet build src/Respect.CommandLine.Mcp.AspNetCore/Respect.CommandLine.Mcp.AspNetCore.csproj -f net10.0
dotnet build tests/Respect.CommandLine.Mcp.AspNetCore.Tests/Respect.CommandLine.Mcp.AspNetCore.Tests.csproj -f net10.0
dotnet build tests/Respect.CommandLine.Mcp.Tests/Respect.CommandLine.Mcp.Tests.csproj -f net10.0
./tests/Respect.CommandLine.Mcp.AspNetCore.Tests/bin/Debug/net10.0/Respect.CommandLine.Mcp.AspNetCore.Tests
./tests/Respect.CommandLine.Mcp.Tests/bin/Debug/net10.0/Respect.CommandLine.Mcp.Tests
```

With a host such as the setup snippet listening on `http://127.0.0.1:5080`, smoke the endpoint
with curl:

```sh
# Modern stateless request (no session handshake).
curl -sS -X POST http://127.0.0.1:5080/mcp \
  -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"server/discover","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}'

# Legacy initialize; copy the Mcp-Session-Id response header for later requests.
curl -sS -D - -o /dev/null -X POST http://127.0.0.1:5080/mcp \
  -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"curl","version":"1.0"}}}'

# Legacy tools/list with the returned session id.
curl -sS -X POST http://127.0.0.1:5080/mcp \
  -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' \
  -H 'Mcp-Session-Id: <session-id>' \
  -d '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'

# DNS-rebinding / origin rejection should return 403.
curl -sS -o /dev/null -w '%{http_code}\n' -X POST http://127.0.0.1:5080/mcp \
  -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' \
  -H 'Origin: https://evil.example' \
  -d '{"jsonrpc":"2.0","id":3,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}'
```

For authenticated hosts add `-H 'X-Api-Key: secret'` or the bearer token expected by your
middleware. For legacy destructive confirmation, stream the call with `curl -N` and POST the
`elicitation/create` response JSON-RPC message back with the session header.
