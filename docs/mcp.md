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

Every tool advertises the same `outputSchema`: the Respect envelope. `data` is open because a
command's payload is its own contract. Read [Machine-readable output](json-output.md) for the
envelope keys, and use `context.Output.AddData` / `CommandResult.Data` in handlers exactly as for
`--json`.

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

## Resources

When `McpOptions.ExposeResources` is `true` (the default), the server advertises `resources` and
exposes:

| URI | Content |
|---|---|
| `respect://commands` | `application/json`: `{ "contractVersion": 1, "server": "acme", "commands": [{ "id", "path", "sourceId", "descriptor" }] }` for every exposed tool. Descriptors use the same wire shape as `--help --json`; secret defaults are masked. |
| `respect://commands/{id}` | `application/json`: one command descriptor by stable id, with its `path`, `sourceId`, and inherited recursive options; also masks secret defaults. |
| `respect://schema/output` | `application/schema+json`: the JSON Schema returned in every tool's `outputSchema`. |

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
metadata.

### Legacy: 2025-11-25 and earlier

On a connection opened with `initialize`, the server negotiates the requested revision when it is
one of `2025-11-25`, `2025-06-18`, `2025-03-26`, or `2024-11-05`; otherwise it answers with
`2025-11-25` (the latest legacy revision it speaks). `ping`, `tools/*`, and `resources/*` work as in
those revisions, without `resultType` or modern `_meta`. Feature shape follows the negotiated
revision: `title`, `outputSchema`, and `structuredContent` appear from `2025-06-18`; tool
`annotations` appear from `2025-03-26`; `2024-11-05` gets the minimal tool shape. The server also
answers legacy-style requests that omit `initialize` using the latest legacy revision.

### Dispatch, concurrency, and cancellation

`tools/call` requests run concurrently, so a slow command cannot block another call or a
cancellation notification. `notifications/cancelled` cancels the matching request token; the
engine unwinds the handler and the server sends no response for that id. Closing input is a
graceful shutdown: requests already received are allowed to finish and write their responses, then
`RunAsync` returns. Cancelling the token passed to `RunAsync` cancels in-flight requests and returns
`130`. `mcp serve` exits with the server's exit code.

Malformed JSON, invalid JSON-RPC objects, unknown methods, and unsupported protocol versions return
standard JSON-RPC errors and do not end the session. A broken output stream ends with exit `1`.
The server does not write logs to `stdout`; diagnostic stderr output is whatever the host or
handlers already write there.

### What is not implemented

- Only stdio is provided; Streamable HTTP and SSE are not.
- Capabilities for prompts, completions, logging, resource subscriptions, and tasks are not
  advertised and their methods return method-not-found.
- `resources/list`, `resources/templates/list`, and `tools/list` return all entries without
  pagination; non-null cursors are rejected as invalid.
- Group commands are not exposed as tools, and hidden commands/options follow the options above.
- Annotations describe declared effects; they are not an enforced sandbox and the server runs
  with the process's permissions. Use `ToolFilter`, `IncludeHidden`, and ordinary application
  authorization/validators for policy.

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
| `MaxFrameBytes` | `4194304` | Maximum accepted input line size. Must be positive. |

## Deployment and embedding

The package targets .NET 10, depends only on `Respect.CommandLine` and its abstractions, and is
trim- and Native AOT compatible. `samples/Sample.Typed` includes `.AddMcp()` and CI publishes it
with Native AOT and pipes a `server/discover` request through the binary.

`McpServer.DescribeAsync()` returns the same manifest `mcp describe` prints, for build tools or
client-config generators. For a mutable `CommandLineApplication`, `McpServer` and `mcp serve` read
a fresh catalog snapshot per request/list call; `McpServer.Create(application)` is reusable across
`RunAsync` calls, each of which is a separate stdio session.

See [Architecture](architecture.md), [Machine-readable output](json-output.md), and
[Versioning](versioning.md) for the contracts this package reuses.
