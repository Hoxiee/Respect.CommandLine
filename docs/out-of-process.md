# Out-of-process commands

Out-of-process execution is optional. Reference `Respect.CommandLine.Process` and install its
invoker; an application that runs every handler in process does not need the package.

The split is the same one the engine already uses: the **host** owns routing, parsing, binding,
help, and the output envelope, while a **worker process** owns handlers and the descriptors they
implement. A process target is declared on the contribution, so the parser, registry, and help
renderer do not change.

Out-of-process commands need the open host: `StaticCommandLineApplication` has no invoker chain or
provider registration surface by design. Use `CommandLineApplication` and `CommandRegistry` for a
host that composes dynamic or worker-backed commands.

```csharp
using System.Diagnostics;
using Respect.CommandLine;

var workerStart = new ProcessStartInfo { FileName = "acme-worker" };

var registry = new CommandRegistry();
registry.RegisterSource(new ProcessCommandProvider("acme-worker", "acme-worker", workerStart));

var application = new CommandLineApplication(registry, new ApplicationOptions
{
    Name = "acme",
    Version = "1.0.0",
});

application.AddInvoker(new ProcessInvoker("acme-worker", workerStart));
```

The worker declares the same descriptors and registers its handlers by `CommandId`:

```csharp
using Respect.CommandLine;

var greet = CommandBuilder.Create("worker.greet", "greet")
    .Summary("Greet someone from a worker process.")
    .Argument("name", argument => argument.Required())
    .Build();

var handlers = new CommandHandlerRegistry();
handlers.Add(greet.Id, context =>
{
    var name = context.Values.GetValueOrDefault<string>("name");
    context.Output.WriteLine($"Hello {name}.");
    context.Output.AddData("message", $"Hello {name}.");
    return 0;
});

return await new CommandWorker([greet], handlers).RunAsync();
```

The full runnable pair is [`samples/Sample.Worker`](../samples/Sample.Worker/Program.cs) invoked from
the process transport tests.

## Invocation targets

A contribution reaches a worker through `CommandContribution.InvocationTarget`:

```csharp
new CommandContribution
{
    Descriptor = greetDescriptor,
    SourceId = "acme-worker",
    InvocationTarget = ProcessInvocationTargets.For("acme-worker"), // "process:acme-worker"
}
```

`ProcessCommandProvider` does this for every descriptor it discovers from the worker. A host that
owns its descriptors can contribute them itself and install only `ProcessInvoker`.

`ProcessInvoker` answers exactly one target string. The in-process invoker stays first in the chain,
so commands with `InvocationTargets.InProcess` are unaffected and a command with an unregistered
process target fails with [`RCL3001`](diagnostics.md).

## Execution semantics

- **One worker process per invocation.** The host starts the worker, writes one `invoke` frame, and
  reads frames until the result while keeping the worker's input open for host call answers. It
  closes that input after the result or on failure; a worker serves requests sequentially until its
  input closes, so it exits after the one request. Pooling and multiplexing are not implemented
  yet; the `id` field is already carried on requests and results.
- **The host parses and binds.** The worker receives the command id, the resolved command path, the
  raw arguments, the bound values with their sources and occurrence counts, and the host's output
  settings. It does not re-parse the command line.
- **Handlers can call back into the host.** While a handler runs, `ProcessHost.CallAsync(method,
  payload, cancellationToken)` sends a request to the host's `ProcessHostCallHandler` and waits for
  its JSON answer. The handler runs in the host process and can use host-only services or
  interaction surfaces, such as the host's prompts. The callback is scoped to the current handler:
  `ProcessHost.IsAvailable` is false outside it, and a late call fails with
  `InvalidOperationException` even if a background task retained the channel. A host call failure
  is an ordinary handler failure, not a transport failure. Cancelling the invocation interrupts a
  callback that ignores its token. Cancelling a per-call token after the request is on the wire
  surfaces after the host's reply has been drained, so a late answer cannot become the next
  request's response. The host call is answered on the same stdio session, so the host must keep
  the worker's input open until the result arrives.
- **Output streams into the host's `IOutput`.** `Write`, `WriteLine`, `WriteError`,
  `WriteErrorLine`, `WriteDiagnostic`, and structured data become protocol events. Large text writes
  are split into bounded frames without cutting a surrogate pair, and a frame that cannot be encoded
  within 1 MiB becomes a handler failure instead of corrupting the stream. The host applies events
  to the same `ConsoleOutput` it uses in process, so `--json` keeps prose on standard error and puts
  data in the envelope, and diagnostics keep their normal rendering and envelope positions. A worker
  whose output stream fails exits with code `1`.
- **Structured results and diagnostics return unchanged, within the frame depth bound.** A worker
  result frame carries the exit code, diagnostics (including `remedy`, `nextCommand`, and
  `details`), `data`, and `nextCommands`; the host applies `data`/`nextCommands` and renders
  diagnostics through its own output boundary, so registered secrets are redacted there even when
  a worker reported them raw. A process frame is bounded at 128 levels of JSON nesting, including
  the message, diagnostics array, diagnostic object, and any `details` value. Diagnostic details
  nested deeply enough to exceed that bound fail the frame explicitly: the worker reports an
  error frame and the host surfaces `RCL3006`, rather than truncating or silently corrupting the
  evidence. Deeper details remain available in-process (envelopes, redaction, equality, and
  hashing).
- **Exit codes and diagnostics return unchanged.** A handler that throws becomes `RCL3002`, a
  handler that reports failure keeps its exit code, and cancellation becomes exit `130` with
  `RCL3003`. The worker catches handler exceptions; a worker that crashes or violates the protocol
  is a transport failure.
- **Cancellation and timeouts kill the worker's process tree.** `ProcessInvoker.Timeout` bounds one
  invocation; a non-positive or `null` value means no limit. Expiry kills the worker and reports
  `RCL3006` (`did not finish within ...`), while caller cancellation still returns `130` with
  `RCL3003`. `ProcessCommandProvider.Timeout` bounds a describe session and turns expiry into
  `RCL2007`. The host does not wait for a cooperative handler when either limit fires.
- **The worker template is cloned per invocation.** Arguments, working directory, environment, and
  Windows user credentials configured on `ProcessStartInfo` are preserved; standard input, output,
  and error are redirected to the protocol.
- **The worker supplies its own services.** `CommandContext.Services` is the worker's
  `IServiceProvider` passed to `CommandWorker`, not the host's. `CommandContext.Descriptor` is the
  worker's descriptor for the command id.

## Discovery

`ProcessCommandProvider.GetCommandsAsync` asks the worker with a `describe` frame and receives its
top-level descriptor trees. Each descriptor becomes a root `CommandContribution` with the
provider's `SourceId` and `process:NAME` target. Inline subcommands travel inside their tree, and
the registry validates the descriptors as it does any provider's.

The provider is asked again whenever the registry materializes it. A worker that cannot be started,
exits before describing, times out under `ProcessCommandProvider.Timeout`, or answers with an error
makes the provider throw; the registry reports [`RCL2007`](diagnostics.md) and keeps the host's
other commands. A running host fails an invocation with [`RCL3006`](diagnostics.md) when a worker
cannot be started, crashes, times out under `ProcessInvoker.Timeout`, sends an invalid frame, or
reports a protocol error.

## Protocol version 1

The transport is stdio: UTF-8 JSON, one object per line, terminated by `\n`. Every frame carries
`"protocol": 1` and a non-empty `"type"`; missing fields, a blank type, or a different protocol
version are rejected. A frame, including its newline, may not exceed **1 MiB**; both the writer and
the reader enforce the same bound. Error frames truncate peer-controlled ids and messages so a
protocol failure still fits. Both sides ignore unknown members, so additive optional fields stay
compatible.

### Requests

Describe the worker's commands:

```json
{"protocol":1,"type":"describe"}
```

Invoke a command:

```json
{
  "protocol": 1,
  "type": "invoke",
  "id": "1",
  "commandId": "worker.greet",
  "commandPath": ["greet"],
  "rawArguments": ["greet", "--count", "2", "Ada"],
  "output": {"isMachineReadable": false, "supportsColor": false, "width": 80},
  "values": {
    "entries": [
      {
        "name": "name",
        "source": "CommandLine",
        "occurrences": 1,
        "values": [{"kind": "string", "text": "Ada"}]
      },
      {
        "name": "count",
        "source": "Default",
        "occurrences": 0,
        "values": [{"kind": "int", "text": "2"}]
      }
    ],
    "unparsedTokens": []
  }
}
```

`commandId` is required. `commandPath`, `rawArguments`, `values`, and `output` may be omitted; an
absent `values` object means no bound values and an absent `output` uses plain, non-machine output.
`source` is the `ValueSource` name (`CommandLine`, `EnvironmentVariable`, `Configuration`, `Default`,
or `None`).

Bound values carry an explicit `kind` so typed reads on the worker side (`GetValueOrDefault<int>`
and friends) return the same type the host bound:

| `kind` | Value in `text` |
|---|---|
| `null` | absent |
| `string` | text; the built-in `path` converter also produces strings |
| `bool` | `true` or `false` |
| `int`, `long` | invariant integer |
| `double`, `decimal` | invariant number, round-trip spelling |
| `guid` | hyphenated GUID |
| `uri` | original URI text, absolute or relative |
| `timespan` | invariant constant (`c`) format |
| `datetime` | round-trip (`O`) format |
| `dateonly` | `yyyy-MM-dd` |

A custom `IValueConverter` that returns a type outside this table cannot cross the boundary. The
host refuses the invocation with `RCL3006` rather than silently turning the value into a string.

### Responses and events

Describe succeeds with the same descriptor shape as
[`command-descriptor.schema.json`](schema/command-descriptor.schema.json):

```json
{"protocol":1,"type":"descriptors","commands":[{"id":"worker.greet","name":"greet"}]}
```

While a handler runs, the worker streams output events:

```json
{"protocol":1,"type":"writeLine","text":"Hello Ada."}
{"protocol":1,"type":"diagnostic","diagnostic":{"code":"RCL3004","severity":"Warning","message":"..."}}
{"protocol":1,"type":"setData","data":{"message":"Hello Ada.","count":2}}
```

The event types are `write`, `writeLine`, `writeError`, `writeErrorLine`, `diagnostic`, and
`setData`. `setData` carries the whole structured payload, replacing any previous payload, which is
how `SetData` and `AddData` reach the host with the same object-or-null rules as in process.

While a handler runs it may send a host call and wait for the matching answer:

```json
{"protocol":1,"type":"hostCall","id":"host-1","method":"prompt.ask","payload":{"label":"Name"}}
{"protocol":1,"type":"hostCallResult","id":"host-1","payload":"Ada"}
```

The host answers a failed call with an `error` frame carrying the same `id`; the worker turns it
into an exception inside the handler, so the invocation still ends normally with a result. Calls
are serialized, and the `Error`/`hostCallResult` frame must match the pending `id`. Set
`ProcessInvoker.HostCallHandler` to answer calls; without it the worker receives an error answer.
Handlers call `ProcessHost.CallAsync` while `CommandWorker` invokes them; `ProcessHost.IsAvailable`
reports whether a handler is active.

The invocation ends with exactly one result:

```json
{"protocol":1,"type":"result","id":"1","exitCode":0,"diagnostics":[]}
```

`diagnostics` is omitted when empty. A protocol or request error ends the exchange with:

```json
{"protocol":1,"type":"error","id":"1","message":"The worker does not declare command 'worker.missing'."}
```

The host treats an `error` frame, an unexpected frame, a frame over the limit, or EOF before a
result as `RCL3006`. Standard error from the worker is drained concurrently and up to 4,096
characters are attached to a transport failure diagnosis.

## Trust and limits

The worker is trusted code running with the host user's permissions, like an in-process plugin. The
transport isolates process lifetime and failures; it is not a security sandbox. Use operating-system
restrictions if a worker is not trusted.

Current limits, kept deliberately small for version 1:

- one worker process per invocation; no pool or multiplexing;
- built-in converter value types only across the boundary;
- a worker serves requests sequentially, and host calls are serialized within one handler;
- host call payloads and results use the same 1 MiB frame bound and are opaque to the transport;
- `ProcessInvoker.Timeout` and `ProcessCommandProvider.Timeout` are opt-in; `null` or a non-positive
  value means no limit, and values beyond the runtime timer ceiling are clamped to it;
- worker descriptor trees reject null nested declarations; worker diagnostics reject unknown
  severities, null suggestions and malformed nested next commands; non-finite floating-point values
  are rejected before the request frame is sent;
- worker shutdown after a kill is bounded, so a stuck process or an inherited stderr pipe cannot
  hold the host forever;
- descriptors are discovered at catalog materialization time, not hot-reloaded from a running
  worker.
