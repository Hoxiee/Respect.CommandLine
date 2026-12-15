# Observability

The engine emits standard .NET `Activity` spans and `System.Diagnostics.Metrics` instruments under
the name `Respect.CommandLine` (`RespectDiagnostics.SourceName`). They are OpenTelemetry-compatible
when an exporter/listener is attached; with no listener there is no tracing or metric recording
cost beyond a listener check.

## Traces

`RespectDiagnostics.ActivitySource` starts an internal activity named `respect.command` around
each handler invocation. Tags:

| Tag | Value |
|---|---|
| `respect.command.id` | Stable `CommandId`, such as `acme.build`. |
| `respect.command.name` | Resolved command path as typed, such as `repo sync`. |
| `respect.exit_code` | Exit code returned by the handler (or `130` on cancellation, `1` on an exception). |
| `respect.status` | `Success`, `Failure`, `UsageError`, or `Cancelled`. |

An exception or non-zero exit code sets the activity status to `Error`.

## Metrics

`RespectDiagnostics.Meter` creates:

| Instrument | Kind | Unit | Tags |
|---|---|---|---|
| `respect.command.executions` | Counter | `{execution}` | `respect.command.id`, `respect.status` |
| `respect.command.duration` | Histogram | `s` | `respect.command.id`, `respect.status` |

Duration measures handler execution time; parsing, help rendering, and completion are not counted.

## Attaching a listener

With OpenTelemetry, add the source and meter names to your SDK setup:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(RespectDiagnostics.SourceName))
    .WithMetrics(metrics => metrics.AddMeter(RespectDiagnostics.SourceName));
```

With the BCL directly:

```csharp
using var listener = new ActivityListener
{
    ShouldListenTo = source => source.Name == RespectDiagnostics.SourceName,
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
    ActivityStopped = activity => Console.WriteLine($"{activity.DisplayName} {activity.GetTagItem("respect.status")}"),
};
ActivitySource.AddActivityListener(listener);

using var meter = new MeterListener
{
    InstrumentPublished = (instrument, l) =>
    {
        if (instrument.Meter.Name == RespectDiagnostics.SourceName)
        {
            l.EnableMeasurementEvents(instrument);
        }
    },
};
meter.Start();
```

MCP tool calls wrap the same invocation, so handlers instrumented for CLI runs are traced in MCP
mode too. MCP protocol-level progress notifications are covered in [MCP server](mcp.md).
