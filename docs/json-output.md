# Machine-readable output

Every command supports `--json`. Under it, standard output carries exactly one JSON document and
nothing else, so this is always safe:

```sh
acme build -j 8 App.csproj --json | jq -e '.status == "Success"'
```

Progress, logs, and anything a handler writes as prose go to **standard error** instead, which is
what [CLIG](https://clig.dev) asks for and what makes the pipe above work.

## The envelope

```json
{
  "contractVersion": 1,
  "command": "build",
  "commandId": "acme.build",
  "status": "Success",
  "exitCode": 0,
  "data": { "command": "build", "values": { "jobs": { "value": 8, "source": "CommandLine" } } },
  "diagnostics": []
}
```

Those seven keys are always present, `null` and `[]` included. Descriptors omit absent members; the
envelope does not. A descriptor is read by something that knows the model, an envelope by a `jq`
expression written blind — and a key that disappears when it is empty turns every such expression
into a special case. The same rule governs any payload documented key by key, including the `data`
the framework's own commands produce: a key that has been promised is there, `null` when it has no
value. It is only a handler's undocumented `data` that is free to vary, and it varies as a whole.

| Key | |
|---|---|
| `contractVersion` | Integer. Bumped only for a breaking change to this shape. |
| `command` | The invoked path, space separated, or `null` if no command was resolved. |
| `commandId` | The stable identifier — what to switch on. `command` is what the user typed. |
| `status` | `Success`, `Failure`, `UsageError`, or `Cancelled`. |
| `exitCode` | The number the shell saw. A handler may return any; `status` is the closed set. |
| `data` | Whatever the handler produced, or `null`. Its shape is the command's business, and the engine never fills it in — see [Writing to it](#writing-to-it). |
| `diagnostics` | Every diagnostic in the order reported, errors and warnings alike. |

Exit codes follow the GNU convention: `0` success, `1` failure, `2` usage error, `130` interrupted.

## Errors are in the envelope too

A failing run still writes one valid document. This is the part people get wrong: a tool that
prints JSON on success and a bare error message on failure forces every caller to parse two
formats, so most callers parse one and misread the other.

```json
{
  "contractVersion": 1,
  "command": "build",
  "commandId": "acme.build",
  "status": "UsageError",
  "exitCode": 2,
  "data": null,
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

`code`, `severity` and `message` are always there. `target` (the option or argument at fault),
`tokenIndex` (which `argv` element, so a caller can point at it) and `suggestions` appear when the
diagnostic knows them — unlike the envelope, a diagnostic omits what does not apply, because here
the code tells you in advance which fields to expect.

Codes are stable strings and are the thing to match on. Messages are for people and may be
reworded in any release.

| | |
|---|---|
| `RCL1xxx` | Usage. Reported at parse or validation time; always exit `2`. |
| `RCL2xxx` | Registration. A contributed command is wrong, not an invocation. |
| `RCL3xxx` | Execution. Missing handler, handler failure, cancellation, deprecation, preview. |

[diagnostics.md](diagnostics.md) lists every code with what to do about it. Every one of them is
asserted by at least one test, so none is aspirational.

## Writing to it

A handler writes to two lanes and never to `Console`:

```csharp
context.Output.WriteLine("Building with 8 jobs.");   // prose: stderr under --json, stdout otherwise
context.Output.AddData("jobs", 8);                   // data: one key in the envelope's `data`
```

`AddData(string, JsonNode?)` adds a key; `SetData(JsonNode?)` replaces the whole object. For a typed
payload use `SetData<T>(T, JsonTypeInfo<T>)` and pass a generated `JsonTypeInfo` — there is no
reflective overload, so nothing here breaks under trimming or native AOT.

A handler that writes only prose leaves `data` as `null`. Nothing is auto-filled, deliberately: a
payload that appeared whenever an author forgot `AddData` would have a shape that depended on what
the author remembered, which is worse to consume than one key that must be asked for. The
`values` object in the envelope above is therefore the command's own, and asking for it is one line:

```csharp
context.Output.AddData("values", context.DescribeValues());
```

`DescribeValues()` returns a `JsonNode` carrying every bound value with the source it came from,
which is the one thing the values alone cannot say: an explicit `--jobs 8` and a default of `8`
are the same number. Put it under another key or reshape it — it is data either way, and `data`
stays the command's business.

Building nodes by hand is the same discipline: match on the type you have rather than letting
`JsonValue.Create<object>` defer to the reflection resolver, which throws in an AOT binary.
`DescribeValues()` is written that way, which is half of why it exists — `samples/Sample.Cli` had
thirty lines doing it by hand, and the version they replaced stringified a `DateTimeOffset` in
whatever culture the machine happened to have.

Check `context.Output.IsMachineReadable` when the two lanes need genuinely different content — a
progress spinner, say. Prefer writing both unconditionally; the framework routes them.
