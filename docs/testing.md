# Testing commands

`Respect.CommandLine.Testing` runs commands in-process through the same captured execution path
and returns a `CommandExecutionResult` — exit code, redacted envelope, and human text — without
writing to the configured standard writers. It depends only on `Respect.CommandLine` and the BCL.

```sh
dotnet add package Respect.CommandLine.Testing
```

## Test host

```csharp
using Respect.CommandLine;
using Respect.CommandLine.Testing;

var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Command(
        "acme.build",
        command => command
            .Option("jobs", option => option.Takes(ValueTypeRef.Int32).Required()),
        context =>
        {
            context.Output.WriteLine("building");
            context.Output.AddData("jobs", context.Values.GetValue<int>("jobs"));
            return 0;
        })
    .Build();

var host = new CommandTestHost(application);

var result = await host.RunAsync("build", "--jobs", "4");
result.AssertSuccess();

var missing = await host.RunAsync("build");
missing.AssertFailure()
    .AssertExitCode(ExitCodes.UsageError)
    .AssertDiagnostic(DiagnosticCodes.MissingRequiredOption);
```

`CommandTestHost` has constructors for both `StaticCommandLineApplication` and the mutable
`CommandLineApplication` (reads the current registry snapshot per run). Arguments are literal
tokens: no response-file expansion and no shell splitting. For cancellation or host services use
the explicit overloads:

```csharp
var result = await host.RunAsync(
    ["work"],
    new CommandExecutionOptions { Progress = reporter },
    cancellationToken);
```

The host exposes the application `Options` and never touches `Console`.

## Assertions

`CommandResultAssertions` are framework-agnostic extension methods that throw
`CommandAssertionException` with the captured result and a readable summary:

| Method | Checks |
|---|---|
| `AssertSuccess()` | Exit code is `0`. |
| `AssertFailure()` | Exit code is not `0`. |
| `AssertExitCode(int)` | Exact exit code. |
| `AssertDiagnostic(string code)` | An envelope diagnostic has the stable `RCL` code. |
| `AssertNoErrors()` | No error-severity diagnostics are present. |

The thrown exception carries `Result` for callers that want to inspect it further. They compose
with xUnit/NUnit/MSTest; no test framework is referenced by the package.

For protocol and MCP server tests, drive `McpServer.RunAsync(Stream, Stream, CancellationToken)` or
`McpServer.DescribeAsync` directly; see [MCP server](mcp.md).
