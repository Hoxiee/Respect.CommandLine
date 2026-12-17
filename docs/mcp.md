# MCP server

`Respect.CommandLine.Mcp` turns the command catalog into a [Model Context Protocol](https://modelcontextprotocol.io)
server without a second declaration. Add the package and one call; the same descriptors that drive
routing, help, completion, and `--json` become tools, resources, annotations, and JSON Schemas.

```sh
dotnet add package Respect.CommandLine.Mcp
```

```csharp
var application = StaticCommandLineApplication.Create("acme", "1.0.0", "Acme developer tools.")
    .Command("acme.build", build => build
        .Summary("Compile a project.")
        .Option("jobs", option => option
            .Short('j')
            .Takes(ValueTypeRef.Int32)
            .Default(1)
            .Summary("Number of parallel jobs."))
        .Argument("project", argument => argument
            .Required()
            .OfType(ValueTypeRef.Path)
            .Summary("Project to compile.")),
        context => 0)
    .AddMcp()
    .Build();

return await application.RunAsync(args);
```

For a mutable `CommandLineApplication` the same call is `application.AddMcp()`. The package adds
two commands to the application:

| Command | Purpose |
|---|---|
| `acme mcp serve` | Reads newline-delimited JSON-RPC 2.0 MCP messages from standard input and writes responses to standard output. |
| `acme mcp describe` (alias `manifest`) | Prints the MCP projection as JSON: server identity, protocol versions, capabilities, tools with schemas and annotations, resources, and resource templates. |

An MCP client config is just an ordinary stdio command:

```json
{
  "mcpServers": {
    "acme": {
      "command": "acme",
      "args": ["mcp", "serve"]
    }
  }
}
```

The server owns standard output while it runs. Passing the global `--json` to `mcp serve` does not
append an envelope to the protocol stream, because the command suppresses the framework envelope
for its run. Diagnostics and usage errors that happen before the server starts still obey the
normal `--json` rules.

## Tools

Every visible leaf command in the current catalog becomes one tool. Group commands (commands with
subcommands) are not tools; use their children. Built-in completion commands and the `mcp` commands
themselves are excluded by default; `McpOptions.IncludeBuiltInCommands` includes completion, never
`mcp`. Hidden commands are excluded unless `McpOptions.IncludeHidden` is set, and
`McpOptions.ToolFilter` can remove more.

### Identity and description

| Tool field | Source |
|---|---|
| `name` | The stable `CommandId`, such as `acme.build`. It never changes when names are remapped, and is valid for MCP (`a-z`, `0-9`, `.`, `-`). Ids longer than 128 characters are truncated with a stable hash suffix. |
| `title` | `<program> <command path>`, such as `acme repo sync`. |
| `description` | `Summary`, then `Description` when present, with a deprecation notice for deprecated commands. Falls back to `Run '<path>'.` |
| `_meta` | Absent. Tool names already carry the stable identifier. |

### Input schema

The tool input is always an object. Properties are the command's effective option and argument
names without leading dashes; `additionalProperties` is `false`. The schema is generated from the
descriptor, not from reflection.

| Declaration | JSON Schema |
|---|---|
| Option flag (`Arity.Zero`, not repeatable) | `boolean`; `false` omits the option, or emits the negated spelling for a negatable flag. |
| Repeatable flag | `integer` with `minimum: 0`; the value is the number of occurrences (`-vvv`). |
| Option with a value (`Takes`) | The value type: `string`, `integer` with width bounds for integer types, `number`, or `boolean`. |
| Option with `AllowedValues` | `type: "string"` with `enum` of the declared spellings. |
| Repeatable or variadic option (`Repeatable`, `TakesMany`) | `array` with `items`, `minItems`/`maxItems` from arity where bounded. |
| Positional argument | Scalar value schema; variadic arguments are arrays with arity bounds. |
| `DefaultValue` | `default` in the schema's JSON type, except for secret values and arrays. |
| `Secret` | `writeOnly: true`; the default is omitted from the schema and masked in resources. |
| Recursive option | Included on every descendant command as an inherited property. |
| Hidden option | Omitted unless `McpOptions.IncludeHidden`. |
| `AllowUnmatchedTokens` | Adds an optional `passthrough` array of strings; its tokens are forwarded after `--`. If a declaration already uses the name `passthrough`, the special property is omitted. |

Type mapping is explicit: built-in integer widths get their numeric bounds, `guid` uses
`format: "uuid"`, `uri` uses `format: "uri"`, date/time types use RFC 3339 formats, and custom
converter types map to `string` because the converter reads a CLI token. `path` is a string.

Required options and arguments appear in the root `required` array. `ConflictsWith` and `DependsOn`
are enforced by the engine at call time and reported as structured diagnostics instead of being
duplicated in the schema.

Omitted properties emit no tokens, so the normal binding precedence still applies: command line
from the tool arguments, then environment variable, then configuration, then declared default.
Argument values that would look like a CLI option are passed after `--`; command arguments are
never shell-split and response-file expansion is skipped for programmatic execution.

### Tool annotations

Annotations describe the declaration's `Execution` and `Effects`; they are hints, not a sandbox.
The [security policy](#security) uses the same declarations for allowlists, read-only mode, and
confirmation, but none of these options makes a handler safe: a handler must still honor its own
declarations.

| Annotation | Rule |
|---|---|
| `readOnlyHint` | `true` only when the command is `ReadOnly()` and no option or argument declares `FileWrite` or `FileDelete` (local or inherited). |
| `destructiveHint` | `false` and `idempotentHint: true` for a read-only command; `true` when a non-read-only command declares `FileWrite` or `FileDelete`; omitted otherwise (the MCP default is `true`). |
| `openWorldHint` | `true` when any declared effect includes `Network` or `Process`; omitted otherwise (the MCP default is `true`). |

### Tool results

A successful call returns the normal Respect result envelope in `structuredContent`, so agents see
the same contract as `--json`:

```json
{
  "resultType": "complete",
  "content": [
    { "type": "text", "text": "Building src/App.csproj with 4 jobs." },
    { "type": "text", "text": "{\"contractVersion\":2,\"command\":\"build\",\"commandId\":\"acme.build\",\"status\":\"Success\",\"exitCode\":0,\"data\":{\"jobs\":4},\"nextCommands\":[],\"diagnostics\":[]}" }
  ],
  "structuredContent": {
    "contractVersion": 2,
    "command": "build",
    "commandId": "acme.build",
    "status": "Success",
    "exitCode": 0,
    "data": { "jobs": 4 },
    "nextCommands": [],
    "diagnostics": []
  },
  "isError": false
}
```

`content` carries up to three text blocks, in order:

1. handler prose from `IOutput.Write`/`WriteLine` and explicit error output, secrets redacted;
2. formatted non-hidden diagnostics (`error RCL…: …` with suggestions, remedies, and next lines);
3. the compact JSON serialization of the envelope, for clients that do not read
   `structuredContent`.

A command that fails, throws, reports a usage error, or is cancelled returns a normal tool result
with `isError: true`; the envelope carries the stable diagnostic codes, suggestions, remedies,
`nextCommands`, and exit code. Invalid tool arguments are the same kind of tool error, so the model
sees the message and can correct them. JSON-RPC protocol errors are reserved for malformed
requests, unknown tools, and unsupported protocol versions.

Every tool advertises an `outputSchema` for the Respect envelope. `properties.data` is open by
default; when the command descriptor declares `OutputSchema` — set with
`CommandBuilder.OutputSchema(...)`, `CommandBuilder.OutputSchema<T>(JsonTypeInfo<T>)`, or
`[Command(OutputType = typeof(T))]` on a typed command — a conditional schema applies the payload
schema to `data` only when `status` is `Success`. Failure results (`isError: true`) may carry
`null` or partial diagnostic `data` without failing output validation. The generic envelope schema
is also exposed as the `respect://schema/output` resource. The diagnostic schema includes the
optional `details` field for host-defined machine-readable evidence. Read
[Machine-readable output](json-output.md) for the envelope keys, and use
`context.Output.AddData` / `CommandResult.Data` in handlers exactly as for `--json`.

### Progress notifications

When a `tools/call` request carries `params._meta.progressToken`, the engine passes a progress
reporter to the handler through `CommandContext.Progress`. Calls to
`context.Progress?.Report(progress, total, message)` are written as MCP
`notifications/progress` frames with the same token before the final tool response:

```csharp
context.Progress?.Report(1, 3, "compiling");
```

`progress` and `total` are finite numbers; `total` and `message` are optional. Without a token the
reporter is not created and no notification is sent. Ordinary CLI runs leave `Progress` null, so
handlers treat progress as optional and never depend on it for correctness.

### Client configuration

`acme mcp config` prints a copy-paste stdio client snippet for this executable:

```sh
acme mcp config --client claude
```

```json
{
  "mcpServers": {
    "acme": {
      "command": "/usr/local/bin/acme",
      "args": ["mcp", "serve"]
    }
  }
}
```

`--client vscode` uses VS Code's `servers` shape with `"type": "stdio"`; `claude`, `cursor`, and
`generic` use `mcpServers`. `--name NAME` changes the server key (defaults to the application
name), and `--command PATH` overrides the executable path (useful for containers or wrapper
scripts). When invoked through the .NET host, the generated command and arguments include the
entry assembly before `mcp serve`.

### Dynamic catalogs

For a mutable `CommandLineApplication`, the server advertises `capabilities.tools.listChanged:
true` and emits `notifications/tools/list_changed` when the registry raises `CatalogChanged`
(registration, removal, provider invalidation). Clients should then call `tools/list` again; the
next request also reads a fresh catalog snapshot. `StaticCommandLineApplication` has no mutable
catalog, so it omits `listChanged` and never sends the notification.

Shape checks happen before invocation and use CLI diagnostic codes:

| Situation | Diagnostic |
|---|---|
| Property not declared by the command | `RCL1002` with close-name suggestions |
| Wrong JSON type, bad array element, out-of-range value count | `RCL1006` |
| A later positional argument supplied while an earlier optional one is omitted | `RCL1008` |

Missing required values, conflicts, dependencies, converter failures, validators, and handler
failures are produced by the ordinary engine pipeline, so their diagnostics and remedies are
identical to the command-line run. Secret arguments are redacted in prose, data, envelopes, and
resources.

## Security

Security is configured with `McpOptions.Security` (`McpSecurityOptions`). Policy applies to
discovery (`tools/list`, `respect://commands`, `mcp describe`), resource reads, and
`tools/call`; a denied tool is omitted from listings and calling it returns a tool error with
`isError: true` and the `RCL4001` diagnostic rather than invoking the handler.

### Access policy

| Option | Default | Behavior |
|---|---|---|
| `AllowedTools` | `null` | When not `null`, only matching tools are exposed. An empty list permits no tools. |
| `DeniedTools` | `null` | Matching tools are denied even when they also match `AllowedTools`. |
| `ReadOnlyMode` | `false` | Exposes and allows only tools that are declared read-only (`CommandExecutionMode.ReadOnly` with no `FileWrite` or `FileDelete` effect on the command or its parameters). |

Patterns match the MCP tool name (the command's stable `CommandId`) and support `*` for any
sequence and `?` for one character; matching is ordinal. Patterns are matched against the stable
command id as well as the (possibly truncated) tool name. Empty or whitespace patterns fail at
`McpServer` construction. A tool denied by the policy is kept only in memory for a clear denial
message and audit event; it is never listed or included in `respect://commands/{id}`.

The read-only and destructive classifications are declarative metadata. Mark commands with
`.ReadOnly()` and `.Effects(...)` accurately; a handler that performs an undeclared write is not
stopped by the framework.

### Destructive confirmation

`McpSecurityOptions.Confirmation` selects which calls need confirmation:

| Value | Default | Requires confirmation |
|---|---|---|
| `McpConfirmationPolicy.None` | | Never. Use only when the host enforces consent elsewhere. |
| `McpConfirmationPolicy.Destructive` | **yes** | Non-read-only tools with a `FileWrite` or `FileDelete` effect (the same condition as `destructiveHint`). |
| `McpConfirmationPolicy.AllNonReadOnly` | | Every tool that is not declared read-only. |

Confirmation is fail-closed and uses this order:

1. **Host handler.** If `ConfirmationHandler` is set, it is called with a
   `McpConfirmationRequest` whose `Arguments` object has declared secrets and `passthrough`
   tokens replaced with `[redacted]` and unknown properties redacted. It returns
   `McpConfirmationDecision.Allow` or `Deny`. Exceptions and timeouts are refusals.
2. **MCP client elicitation.** On a legacy session whose `initialize` declared the client
   `elicitation` capability, the server sends a server-to-client `elicitation/create` request in
   form mode asking for a `confirm` boolean. On the modern 2026-07-28 protocol, if the client's
   per-request `clientCapabilities` includes `elicitation`, the server returns an
   `InputRequiredResult` (`resultType: "input_required"`) with a confirmation input request and
   an opaque HMAC-signed `requestState`. The client retries the tool call with
   `requestState` and `inputResponses.confirm = { "action": "accept", "content": { "confirm": true } }`.
3. **Otherwise deny with `RCL4002`.** A destructive call never runs without either a host
   decision or an accepted client confirmation.

Modern `requestState` is bound to the tool name, the exact converted command tokens, and an
expiry derived from `ConfirmationTimeout`; changing arguments, reusing a state, or tampering with
it is rejected. A state is single-use per server instance. Legacy requests are bound to the
pending JSON-RPC request id and expire after `ConfirmationTimeout`. The cancellation token passed
to `RunAsync` and `notifications/cancelled` cancel confirmation waits; a graceful end of input
cancels outstanding server-to-client requests.

Policy and confirmation failures use these package diagnostic codes in the ordinary Respect
envelope (exit code `1`, `isError: true`):

| Code | Meaning |
|---|---|
| `RCL4001` | Denied by allowlist, denylist, or read-only mode. |
| `RCL4002` | Confirmation is required but no confirmation handler, client elicitation, or usable client response is available. |
| `RCL4003` | Confirmation was declined, cancelled, malformed, tampered with, reused, or did not match the tool call. |
| `RCL4004` | Confirmation timed out or expired. |
| `RCL4005` | The audit sink failed; a pre-execution event refuses the call. |

### Audit log

Set `McpSecurityOptions.AuditSink` to an `IMcpAuditSink`. The server writes a structured
`McpAuditEvent` for:

- `ToolCallDenied` — policy denial and unknown tool names (confirmation refusals use
  `ConfirmationDenied` instead);
- `ConfirmationRequested`, `ConfirmationApproved`, `ConfirmationDenied`;
- `ToolCallFailed` — shape validation failed before the handler;
- `ToolCallCompleted` — after the handler, with exit code, duration, success, and first error
  diagnostic code;
- `ResourceRead` — resource reads, with success/failure.

Every event has a UTC timestamp, tool name and stable command id where applicable, and the
redacted argument object. Declared secret values, unknown properties, and `passthrough` tokens
are redacted before the event reaches the sink; handler output/data is not copied into audit
events. The built-in `McpJsonLinesAuditSink` writes one compact JSON object per line and can wrap
a stream or a file:

```csharp
using var audit = McpJsonLinesAuditSink.OpenFile("/var/log/acme-mcp.jsonl");

var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Command("acme.delete", /* ... */)
    .AddMcp(new McpOptions
    {
        Security = new McpSecurityOptions
        {
            AllowedTools = ["acme.read*", "acme.delete"],
            DeniedTools = ["acme.delete.production"],
            Confirmation = McpConfirmationPolicy.Destructive,
            ConfirmationTimeout = TimeSpan.FromSeconds(30),
            AuditSink = audit,
        },
    })
    .Build();
```

A custom sink must be thread-safe because `tools/call` runs concurrently. If the sink fails on
`ConfirmationRequested` or `ConfirmationApproved`, the tool call is refused with `RCL4005` before
the handler runs. A failure recording a resource read returns a JSON-RPC internal error instead of
the resource contents. If the sink fails only when recording the completed tool result after a
handler ran, the result is returned with an `RCL4005` warning diagnostic because the side effect
cannot be undone.

### Runtime flags for `mcp serve`

`mcp serve` accepts policy flags so the server operator can tighten security without changing host
code:

| Flag | Effect |
|---|---|
| `--read-only` | Enables `ReadOnlyMode`; it cannot disable a read-only policy already configured in code. |
| `--allow PATTERN` | Repeats for multiple patterns. An explicit flag replaces the configured `AllowedTools` list. |
| `--deny PATTERN` | Repeats; patterns are appended to the configured `DeniedTools` list. Deny always wins. |
| `--confirm MODE` | `none`, `destructive`, or `all`; overrides the configured confirmation policy. |
| `--audit FILE` | Opens a `McpJsonLinesAuditSink` in append mode and writes to it alongside any configured `AuditSink`. |

The `--audit` file is opened before the server starts and disposed when it stops. All flags are
ordinary options of the built-in command, so `mcp serve --help` documents them and standard
diagnostics apply to malformed values. They are process operator controls, not model-controlled
tool arguments.

## Resources

When `McpOptions.ExposeResources` is `true` (the default), the server advertises `resources` and
exposes:

| URI | Content |
|---|---|
| `respect://commands` | `application/json`: `{ "contractVersion": 1, "server": "acme", "commands": [{ "id", "path", "sourceId", "descriptor" }] }` for every exposed tool. Descriptors use the same wire shape as `--help --json`; secret defaults are masked. |
| `respect://commands/{id}` | `application/json`: one command descriptor by stable id, with its `path`, `sourceId`, and inherited recursive options; also masks secret defaults. |
| `respect://schema/output` | `application/schema+json`: the generic Respect envelope schema; individual tools add their command-specific `data` schema when declared. |

`resources/templates/list` advertises `respect://commands/{id}` as a resource template. Unknown
URIs use `-32602` on the modern protocol and `-32002` on legacy revisions, matching each
revision's error contract. Set `ExposeResources = false` to remove the capability and answer
`resources/*` with method-not-found (`-32601`).

## Protocol support

`McpServer.RunAsync(Stream input, Stream output, CancellationToken)` is the transport entry point
used by `mcp serve`; `McpServer.Create(application, options)` lets a host supply its own streams or
embed the server in a test. The wire format is JSON-RPC 2.0, one compact message per newline, UTF-8.
`McpOptions.MaxFrameBytes` bounds an input frame (4 MiB by default); an oversized frame gets a
parse error and the reader resynchronizes at the next newline. The server only writes protocol
messages to `output`.

### Modern: 2026-07-28

The server implements the stateless revision. Every request carries
`params._meta["io.modelcontextprotocol/protocolVersion"]` and
`params._meta["io.modelcontextprotocol/clientCapabilities"]`; there is no handshake. Supported
methods are `server/discover`, `tools/list`, `tools/call`, `resources/list`,
`resources/templates/list`, and `resources/read`. Results include `resultType: "complete"` and
`_meta["io.modelcontextprotocol/serverInfo"]`. List and read results include `ttlMs: 0` and
`cacheScope: "public"` so clients never cache a catalog that runtime plugins can change.

`server/discover` returns `supportedVersions: ["2026-07-28"]`, capabilities, identity in `_meta`,
instructions, and caching fields. A missing required `_meta` field is `-32602`; an unsupported
version is `-32022` with `{ "supported": ["2026-07-28"], "requested": "…" }`. `supportedVersions`
lists only modern versions because legacy revisions use the handshake below rather than per-request
metadata. If a destructive tool needs confirmation and the request's
`_meta["io.modelcontextprotocol/clientCapabilities"]` includes `elicitation`, `tools/call`
returns an `InputRequiredResult` (`resultType: "input_required"`, `inputRequests`, `requestState`)
instead of running the handler; the retry carries `requestState` and `inputResponses`.

### Legacy: 2025-11-25 and earlier

On a connection opened with `initialize`, the server negotiates the requested revision when it is
one of `2025-11-25`, `2025-06-18`, `2025-03-26`, or `2024-11-05`; otherwise it answers with
`2025-11-25` (the latest legacy revision it speaks). `ping`, `tools/*`, and `resources/*` work as in
those revisions, without `resultType` or modern `_meta`. Feature shape follows the negotiated
revision: `title`, `outputSchema`, and `structuredContent` appear from `2025-06-18`; tool
`annotations` appear from `2025-03-26`; `2024-11-05` gets the minimal tool shape. The server also
answers legacy-style requests that omit `initialize` using the latest legacy revision. If
`initialize` declares `capabilities.elicitation`, destructive confirmation uses server-initiated
`elicitation/create` form requests; the server accepts the client's JSON-RPC response with the
matching server request id. Clients that do not declare elicitation fall back to the host
confirmation handler or fail closed.

### Dispatch, concurrency, cancellation, and notifications

`tools/call` requests run concurrently, so a slow command cannot block another call or a
cancellation notification. `notifications/cancelled` cancels the matching request token; the
engine unwinds the handler and the server sends no response for that id. Handler progress becomes
`notifications/progress` when the request carried a `progressToken`. A mutable catalog raises
`notifications/tools/list_changed` on registry changes. Closing input is a graceful shutdown:
requests already received are allowed to finish and write their responses, then `RunAsync` returns.
Cancelling the token passed to `RunAsync` cancels in-flight requests and returns `130`.
`mcp serve` exits with the server's exit code.

Malformed JSON, invalid JSON-RPC objects, unknown methods, and unsupported protocol versions return
standard JSON-RPC errors and do not end the session. A broken output stream ends with exit `1`.
The server does not write logs to `stdout`; diagnostic stderr output is whatever the host or
handlers already write there.

### What is not implemented

- This package provides stdio only; the optional `Respect.CommandLine.Mcp.AspNetCore` package
  provides the Streamable HTTP transport with JSON/SSE responses, sessions, origin/Host checks,
  and authorization hooks — see [MCP over Streamable HTTP](mcp-http.md).
- Capabilities for prompts, completions, logging, resource subscriptions, and tasks are not
  advertised and their methods return method-not-found.
- `resources/list`, `resources/templates/list`, and `tools/list` return all entries without
  pagination; non-null cursors are rejected as invalid.
- Group commands are not exposed as tools, and hidden commands/options follow the options above.
- Annotations and the security policy are declarative metadata, not an OS sandbox: the server runs
  with the process's permissions, and handlers must honor their declared effects. Use
  `AllowedTools`/`DeniedTools`/`ReadOnlyMode`, confirmation, and application authorization or
  validators together.
- Elicitation supports form mode with the boolean confirmation field; URL-mode elicitation,
  sampling, and arbitrary form schemas are not implemented.
- `mcp serve --audit` covers the built-in JSON Lines sink; custom sinks and confirmation handlers
  are configured in host code. Do not point an audit sink at standard output, which is the
  protocol channel.

## Options

`McpOptions` is a record passed to `AddMcp(options)` or `McpServer.Create(application, options)`:

| Property | Default | Meaning |
|---|---|---|
| `ServerName` | `ApplicationOptions.Name` | Name in `serverInfo` and resources. |
| `ServerTitle` | server name | Human-readable title in revisions that support it. |
| `Instructions` | generated guidance | Text sent in `initialize` and `server/discover`. The generated text explains the result envelope, diagnostics, and resources. |
| `IncludeHidden` | `false` | Expose hidden commands and hidden options. |
| `ExposeResources` | `true` | Advertise and serve `respect://` resources. |
| `IncludeBuiltInCommands` | `false` | Include optional-package commands such as completion. MCP commands are always excluded. |
| `ToolFilter` | `null` | Additional predicate over `CatalogCommand`, applied after structural rules. |
| `Security` | `new McpSecurityOptions()` | Allowlist/denylist, read-only mode, confirmation policy, timeout, confirmation handler, and audit sink. See [Security](#security). |
| `MaxFrameBytes` | `4194304` | Maximum accepted input line size. Must be positive. |

## Deployment and embedding

The package targets .NET 8 and .NET 10, depends only on `Respect.CommandLine` and its abstractions, and is
trim- and Native AOT compatible. `samples/Sample.Typed` includes `.AddMcp()` and CI publishes it
with Native AOT and pipes a `server/discover` request through the binary.

`McpServer.DescribeAsync()` returns the same manifest `mcp describe` prints, for build tools or
client-config generators. For a mutable `CommandLineApplication`, `McpServer` and `mcp serve` read
a fresh catalog snapshot per request/list call; `McpServer.Create(application)` is reusable across
`RunAsync` calls, each of which is a separate stdio session.

For remote or hosted servers, add [Respect.CommandLine.Mcp.AspNetCore](mcp-http.md). External
protocol verification is described in [MCP conformance](mcp-conformance.md). See
[Architecture](architecture.md), [Machine-readable output](json-output.md), and
[Versioning](versioning.md) for the contracts this package reuses.
