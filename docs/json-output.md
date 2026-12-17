# Machine-readable output

Every command supports `--json`. Standard output then contains exactly one JSON document; prose,
progress, and logs go to standard error.

```sh
acme build -j 8 App.csproj --json | jq -e '.status == "Success"'
```

## The envelope

```json
{
  "contractVersion": 2,
  "command": "build",
  "commandId": "acme.build",
  "status": "Success",
  "exitCode": 0,
  "data": { "jobs": 8 },
  "nextCommands": [
    { "command": "publish", "arguments": ["--target", "linux"], "title": "Publish" }
  ],
  "diagnostics": []
}
```

These eight keys are always present, including `null` and empty arrays:

| Key | Meaning |
|---|---|
| `contractVersion` | Version of this envelope shape (`2` for the `nextCommands` field). |
| `command` | The command path as typed, or `null` when routing failed. |
| `commandId` | Stable command identifier, or `null`. Scripts should switch on this. |
| `status` | `Success`, `Failure`, `UsageError`, or `Cancelled`. |
| `exitCode` | The process exit code. |
| `data` | Structured data produced by the handler, or `null`. |
| `nextCommands` | Follow-up command hints in order; empty when none. |
| `diagnostics` | Warnings and errors in reporting order. |

The usual exit codes are `0` success, `1` command failure, `2` usage error, and `130` interrupted.
The envelope's `contractVersion` is independent of the plugin ABI version. Output writes are
best-effort against a closed pipe: a write or flush failure is recorded instead of escaping
`RunAsync`, stops further writes, and turns an otherwise-successful run into exit `1`. If handler
data cannot be serialized, the engine emits one fallback envelope with `data: null` and an
`RCL3002` diagnostic instead of a second document.

## Errors use the same format

A failed run still writes one valid document:

```json
{
  "contractVersion": 2,
  "command": "build",
  "commandId": "acme.build",
  "status": "UsageError",
  "exitCode": 2,
  "data": null,
  "nextCommands": [],
  "diagnostics": [
    {
      "code": "RCL1002",
      "severity": "Error",
      "message": "Unknown option '--jobz'.",
      "target": "jobz",
      "tokenIndex": 1,
      "suggestions": ["--jobs"]
    }
  ]
}
```

Diagnostic `code` values are stable; messages are for people and may change. Optional diagnostic
fields are omitted when they do not apply. See [Diagnostics](diagnostics.md).

A diagnostic may carry an optional `details` JSON value with machine-readable evidence supplied
by the emitter (usually an object, but any JSON value is valid). It is cloned when assigned and
written after redaction when present, omitted when absent; text rendering ignores it, so consumers
that need the evidence read it from the envelope. Deeply nested details are redacted, compared, and
written iteratively without a model depth cap, preserving duplicate object keys and raw number
tokens; the out-of-process protocol's 128-level frame bound applies when carrying details across a
worker boundary.

## Write structured data

Handlers use `IOutput`, never `Console`:

```csharp
context.Output.WriteLine("Building with 8 jobs."); // prose; stderr under --json
context.Output.AddData("jobs", 8);                 // data in the envelope
```

`AddData(string, JsonNode?)` adds one key. `SetData(JsonNode?)` replaces the object. Typed payloads
can use `SetData<T>(T, JsonTypeInfo<T>)`, which remains trimming- and Native AOT-safe. A handler can
also return `CommandResult.Data` and `CommandResult.NextCommands`; the application applies them
after the handler returns, with result data winning over earlier streamed data.

Declare the payload shape with `CommandBuilder.OutputSchema(...)` or `[Command(OutputType = ...)]`
on typed commands; the JSON Schema is carried on the descriptor and MCP exposes it under each
tool's `outputSchema`: `data` stays open, while an `if status == Success / then data` conditional
applies the payload schema to success envelopes so error results may carry `null` or partial
diagnostic data. It documents the contract for consumers without changing the envelope shape.

Diagnostics may carry `remedy` and `nextCommand`, rendered as extra lines in text mode and carried
in the envelope's `diagnostics` array, plus optional `details`, which only appears in JSON.
Secret values declared with `Secret()` or registered on `context.Redaction` are replaced with
`[REDACTED]` (or another marker when that literal itself is a secret) in prose, diagnostics
(including string keys and values inside `details`), `data`, `nextCommands`, and process output;
worker input values stay raw so the handler can do its work.

The engine does not automatically copy parsed arguments into `data`; a command's payload is its
own contract. When useful, `context.DescribeValues()` returns every bound value together with its
source (`CommandLine`, environment, configuration, or default), with secret values redacted:

```csharp
context.Output.AddData("values", context.DescribeValues());
```

The same envelope is used for help, completion JSON, configuration failures, and plugin-loader
diagnostics, so callers never need a second error parser. The optional `Respect.CommandLine.Mcp`
package returns the same envelope in every MCP tool result's `structuredContent`, so agents receive
the same `status`, `data`, `nextCommands`, and `diagnostics` contract as `--json` consumers.
