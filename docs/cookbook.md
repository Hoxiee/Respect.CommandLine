# Cookbook

Runnable recipes for the patterns a Respect.CommandLine application usually needs. Every snippet
uses the public API in this repository; the complete, compiling version of the main patterns lives
in [`samples/Sample.Cookbook`](../samples/Sample.Cookbook/Program.cs).

The sample has a `build` command (descriptor options, validation, schema, structured output), a
typed `greet` command, a `repo sync` group with completion, MCP commands, and a hidden
`self-check` command that exercises dynamic registration, plugins, testing, captured execution,
and observability in process.

```sh
dotnet build samples/Sample.Cookbook/Sample.Cookbook.csproj
samples/Sample.Cookbook/bin/Debug/net10.0/cookbook --help
samples/Sample.Cookbook/bin/Debug/net10.0/cookbook build -j 4 src/App.csproj --json
samples/Sample.Cookbook/bin/Debug/net10.0/cookbook mcp describe
samples/Sample.Cookbook/bin/Debug/net10.0/cookbook self-check
```

## Static CLI

Commands are immutable descriptors; handlers are plain objects or delegates. For a closed
application, `StaticCommandLineApplication` validates the tree, builds one immutable catalog, and
returns a `StaticCommandLineApplication` with no registration methods.

```csharp
using Respect.CommandLine;

var build = CommandBuilder.Create("acme.build", "build")
    .Summary("Compile a project.")
    .Option("configuration", option => option
        .Short('c')
        .Takes(ValueTypeRef.String)
        .AllowedValues("debug", "release")
        .Default("debug")
        .ValueName("NAME"))
    .Option("jobs", option => option
        .Short('j')
        .Takes(ValueTypeRef.Int32)
        .Default(1)
        .ValueName("N"))
    .Argument("project", argument => argument
        .Required()
        .OfType(ValueTypeRef.Path)
        .CompletesFiles("*.csproj"))
    .Build();

var application = StaticCommandLineApplication.Create("acme", "1.0.0", "Acme developer tools.")
    .Command(build, context =>
    {
        var project = context.Values.GetValueOrDefault<string>("project") ?? string.Empty;
        var configuration = context.Values.GetValueOrDefault<string>("configuration") ?? "debug";
        var jobs = context.Values.GetValueOrDefault<int>("jobs");

        context.Output.WriteLine($"Building {project} ({configuration}, {jobs} jobs).");
        context.Output.AddData("project", project);
        context.Output.AddData("configuration", configuration);
        context.Output.AddData("jobs", jobs);
        return ExitCodes.Success;
    })
    .Build();

return await application.RunAsync(args).ConfigureAwait(false);
```

Inline subcommands are part of the same descriptor tree. Register a handler for each inline
subcommand's stable identifier:

```csharp
var repo = CommandBuilder.Create("acme.repo", "repo")
    .Summary("Manage repositories.")
    .Subcommand("acme.repo.sync", "sync", sync => sync
        .Summary("Synchronize with the remote.")
        .Argument("remote", argument => argument.Optional()))
    .Build();

var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Command(repo)
    .Handler("acme.repo.sync", context =>
    {
        var remote = context.Values.GetValueOrDefault<string>("remote") ?? "origin";
        context.Output.WriteLine($"Synchronizing {remote}.");
        return ExitCodes.Success;
    })
    .Build();
```

`Build()` throws `CommandRegistrationException` with every declaration error (for example a
duplicate option or a required option with a default). Let the exception reach the host so a broken
application fails loudly instead of silently dropping a command.

## Dynamic CLI and runtime registration

Use `CommandLineApplication` over a mutable `CommandRegistry` when commands are composed at runtime,
including plugins and out-of-process transports. Handlers live in `CommandHandlerRegistry` (also
available as `application.Handlers`).

```csharp
using Respect.CommandLine;

var registry = new CommandRegistry();
var build = CommandBuilder.Create("acme.build", "build")
    .Summary("Compile a project.")
    .Argument("project", argument => argument.Required())
    .Build();

using var registration = registry.Register(new CommandContribution
{
    Descriptor = build,
    SourceId = "acme",
    Priority = CommandContribution.BuiltInPriority,
});

var application = new CommandLineApplication(registry, new ApplicationOptions
{
    Name = "acme",
    Version = "1.0.0",
    Summary = "Acme developer tools.",
});

application.Handlers.Add(build.Id, context =>
{
    var project = context.Values.GetValueOrDefault<string>("project") ?? string.Empty;
    context.Output.WriteLine($"Building {project}.");
    context.Output.AddData("project", project);
    return ExitCodes.Success;
});

return await application.RunAsync(args).ConfigureAwait(false);
```

Dispose a registration token to remove its contributions. `CommandRegistry.CatalogChanged` fires
when the catalog changes, which is what the MCP server uses to emit
`notifications/tools/list_changed`. Use `StaticCommandLineApplication` when the tree is fixed: it
has no registry, no provider registration surface, and no invoker chain to mutate.

## Options, environment, and validation

Declare value constraints on the descriptor where the parser can enforce them, then add a host
validator for rules that depend on several bound values.

```csharp
var build = CommandBuilder.Create("acme.build", "build")
    .Summary("Compile a project.")
    .Option("configuration", option => option
        .Short('c')
        .Takes(ValueTypeRef.String)
        .AllowedValues("debug", "release")
        .Default("debug"))
    .Option("jobs", option => option
        .Short('j')
        .Takes(ValueTypeRef.Int32)
        .FromEnvironment("ACME_JOBS")
        .Default(1))
    .Option("cache", option => option
        .Negatable()
        .Summary("Use the build cache; --no-cache disables it."))
    .Option("verbose", option => option
        .Short('v')
        .Repeatable()
        .Summary("Increase verbosity."))
    .Option("token", option => option
        .Takes(ValueTypeRef.String)
        .Secret()
        .Summary("Secret value; redacted from output, diagnostics, and data."))
    .Option("output", option => option
        .Takes(ValueTypeRef.Path)
        .CompletesDirectories())
    .Argument("project", argument => argument
        .Required()
        .OfType(ValueTypeRef.Path)
        .CompletesFiles("*.csproj"))
    .Build();

var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Command(build, context =>
    {
        var jobs = context.Values.GetValueOrDefault<int>("jobs");
        context.Output.WriteLine($"Building with {jobs} jobs.");
        context.Output.AddData("jobs", jobs);
        context.Output.AddData("cache", context.Values.HasFlag("cache"));
        context.Output.AddData("verbosity", context.Values.GetOccurrenceCount("verbose"));
        return ExitCodes.Success;
    })
    .Validator("acme.build", validation =>
    {
        if (validation.Values.GetValueOrDefault<int>("jobs") > 64)
        {
            validation.AddError("--jobs cannot exceed 64.", "jobs");
        }

        if (validation.Values.HasFlag("cache")
            && validation.Values.GetOccurrenceCount("verbose") > 0)
        {
            validation.AddWarning("Verbose output can make cache diagnostics noisy.", "verbose");
        }
    })
    .Build();
```

Binding precedence is command line, then the option's environment variable, then host
configuration sources, then the declared default. `context.Values.GetSource("jobs")` reports which
source won. `AddError` emits `RCL1017`, prevents the handler from running, and exits with
`ExitCodes.UsageError` (`2`); `AddWarning` reports the warning and lets the handler run.

Useful descriptor constraints:

- `Required()` for a value that must come from some source;
- `AllowedValues(...)` for a case-insensitive closed set, binding the declared spelling;
- `ConflictsWith(...)` and `DependsOn(...)` for option relationships;
- `Recursive()` to make an option available on every descendant command;
- `Repeatable()` / `TakesMany(...)` for repeated values;
- `Negatable()` for a flag that also accepts `--no-name`;
- `Secret()` for values redacted everywhere the framework writes;
- `CompletesFiles(...)`, `CompletesDirectories()`, and `CompletesWith(...)` for completion hints.

Custom configuration sources implement `IConfigurationSource` and are registered in
`ApplicationOptions.ConfigurationSources`. Register custom types through
`ApplicationOptions.Converters` (for example with a `ValueConverterRegistry` built by
`options.Converters.With(new MyConverter())`), and use `DescriptorValidator.Validate(descriptor)` to
inspect a declaration before registering it.

## Typed commands and output schemas

Declare a command with attributes instead of builder calls. The source generator emits a plain
`CommandDescriptor`, a reflection-free binder, enum mappings, and completion hooks; register the
generated `Converters` when the command declares custom converters or enum mappings.

```csharp
using System.Collections.Immutable;
using Respect.CommandLine;
using Respect.CommandLine.Typed;

public enum GreetingStyle
{
    Plain,

    [Value("jsonl")]
    JsonLines,
}

public sealed record GreetResult
{
    public required string Message { get; init; }
    public int Times { get; init; }
    public required string Style { get; init; }
}

[Command("acme.greet", "greet", Summary = "Greet someone.", OutputType = typeof(GreetResult))]
public sealed partial class GreetArgs
{
    [Argument(Required = true, Summary = "Who to greet.")]
    public string Name { get; set; } = string.Empty;

    [Option("times", Short = 'n', Default = "1", Summary = "How many times.")]
    public int Times { get; set; }

    [Flag("loud", Short = 'l', Negatable = true, Summary = "Shout the greeting.")]
    public bool Loud { get; set; }

    [Option("style", Default = "plain", Summary = "Output style.")]
    public GreetingStyle Style { get; set; }

    [Passthrough]
    public ImmutableArray<string> Extra { get; set; } = ImmutableArray<string>.Empty;
}

internal sealed class GreetHandler : ITypedCommandHandler<GreetArgs>
{
    public ValueTask<CommandResult> ExecuteAsync(
        GreetArgs arguments,
        CommandContext context,
        CancellationToken cancellationToken)
    {
        var message = (arguments.Loud ? "HELLO" : "Hello") + ", " + arguments.Name + "!";
        context.Output.WriteLine(message);
        context.Output.AddData("message", message);
        context.Output.AddData("times", arguments.Times);
        context.Output.AddData("style", arguments.Style == GreetingStyle.JsonLines ? "jsonl" : "plain");
        return ValueTask.FromResult(CommandResult.Success);
    }
}
```

Register the generated descriptor and pass the generated converters through the host:

```csharp
var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Configure(options => options with { Converters = options.Converters.With(GreetArgs.Converters) })
    .Command(GreetArgs.Descriptor, new TypedCommandHandler<GreetArgs>(new GreetHandler()))
    .Build();
```

Or generate the application host itself. Mark the command with
`[TypedHandler(typeof(GreetHandler))]`, then declare a partial host:

```csharp
[TypedApplication("acme", Version = "1.0.0", Summary = "Acme developer tools.")]
public static partial class AcmeHost
{
}

var application = AcmeHost.CreateBuilder()
    .AddMcp()
    .Build();
return await application.RunAsync(args);
```

`AcmeHost.RunAsync(args)` is the direct invocation entry point for CLIs that do not need MCP on
the current run. It uses the compile-time route table and fast typed invocation for ordinary
arguments, and falls back to the full generated static application for help, `--json`,
diagnostics, response files, defaults, environment variables, collections, secrets, and other
complex declarations. `CreateBuilder()` and `Build()` always construct the complete application
with every generated command, converters, and handlers.

`OutputType` on `[Command]` emits a JSON Schema for the public properties of `GreetResult`
(camelCase names, honoring `[JsonPropertyName]` and `[JsonIgnore]`). A non-typed command uses the
same idea with `CommandBuilder.OutputSchema(...)`. For an AOT-safe typed payload, build the schema
from source-generated metadata and write the same metadata at runtime:

```csharp
using System.Text.Json.Serialization;

public sealed record BuildResult
{
    public required string Project { get; init; }
    public int Jobs { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BuildResult))]
internal sealed partial class AcmeJsonContext : JsonSerializerContext;
```

```csharp
var build = CommandBuilder.Create("acme.build", "build")
    .Summary("Compile a project.")
    .Argument("project", argument => argument.Required())
    .OutputSchema(AcmeJsonContext.Default.BuildResult)
    .Build();

var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Command(build, context =>
    {
        var result = new BuildResult
        {
            Project = context.Values.GetValueOrDefault<string>("project") ?? string.Empty,
            Jobs = 4,
        };

        context.Output.SetData(result, AcmeJsonContext.Default.BuildResult);
        return ExitCodes.Success;
    })
    .Build();
```

A raw schema is also accepted: `.OutputSchema("""{"type":"object","properties":{"project":{"type":"string"}},"required":["project"]}""")`.
The schema is metadata only; the engine never reshapes `data` to fit it. MCP exposes it as a
conditional `outputSchema` constraint applied to `data` when `status` is `Success` (error results
may carry null or partial data), and `respect://schema/output` carries the generic envelope
schema.
The full descriptor schema is in [`docs/schema/README.md`](schema/README.md).

## JSON output and captured execution

Every command accepts `--json`. Standard output then contains one envelope and nothing else;
prose, progress, and logs go to standard error. The envelope always has the same eight keys:
`contractVersion`, `command`, `commandId`, `status`, `exitCode`, `data`, `nextCommands`, and
`diagnostics`.

```sh
acme build -j 8 src/App.csproj --json | jq -e '.status == "Success" and .data.jobs == 8'
```

Handlers should write through `context.Output`, never `Console`. `WriteLine` is the prose lane;
`AddData` contributes to `data`; `SetData` replaces the payload; `IOutput.IsMachineReadable` is set
when `--json` is active. A failure still produces a valid envelope with diagnostics:

```csharp
internal sealed class BuildHandler : ICommandHandler
{
    public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var project = context.Values.GetValueOrDefault<string>("project") ?? string.Empty;

        if (project.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
        {
            return ValueTask.FromResult(CommandResult.Failure(
                Diagnostic.Error("ACME0001", "Build a project, not a solution."),
                ExitCodes.Failure));
        }

        context.Output.WriteLine($"Building {project}.");
        context.Output.AddData("project", project);
        context.Output.AddData("values", context.DescribeValues());

        return ValueTask.FromResult(CommandResult.Success.WithNext(new NextCommand
        {
            Command = "acme test",
            Arguments = [project],
            Title = "Run tests",
        }));
    }
}
```

A diagnostic can carry machine-readable evidence for hosts and scripts in `Details`, any
`JsonElement` value (usually an object); the framework carries it into JSON envelopes and the
process transport, and text rendering ignores it. The element is cloned when assigned, so it stays
valid after the source `JsonDocument` is disposed:

```csharp
using System.Text.Json;

using var document = JsonDocument.Parse("""{"path":"src/App.sln"}""");
var diagnostic = Diagnostic.Error("ACME0001", "Build a project, not a solution.") with
{
    Details = document.RootElement,
};
```

For an embedded host, library, or test that needs the outcome without configuring writers, use
the captured `ExecuteAsync` pair on `StaticCommandLineApplication` / `CommandLineApplication`.
Arguments are literal tokens: no response-file expansion and no shell splitting.

```csharp
var result = await application.ExecuteAsync(
    ["build", "--jobs", "4", "src/App.csproj"],
    cancellationToken).ConfigureAwait(false);

if (result.ExitCode != ExitCodes.Success)
{
    Console.Error.WriteLine(result.Text);
    foreach (var diagnostic in result.Envelope.Diagnostics)
    {
        Console.Error.WriteLine($"{diagnostic.Code}: {diagnostic.Message}");
    }

    return result.ExitCode;
}

var jobs = result.Envelope.Data?["jobs"]?.GetValue<int>();
var json = result.Envelope.ToJsonString(indented: true);
```

`CommandExecutionResult` carries `ExitCode`, the redacted `Envelope`, and the human `Text`.
`CommandExecutionOptions` can supply host services such as a progress reporter:

```csharp
var result = await application.ExecuteAsync(
    ["build", "src/App.csproj"],
    new CommandExecutionOptions { Progress = myReporter },
    cancellationToken).ConfigureAwait(false);
```

Inside a handler, report optional progress with `context.Progress?.Report(done, total, message)`.
Ordinary CLI runs leave `Progress` null; MCP turns updates into `notifications/progress` when a
`tools/call` request carries a `progressToken`.

## Structured invocation for hosts

A GUI shell, daemon, MCP server, or other embedded host can accept JSON structured input without
synthesizing argv. Property names are the declared option and argument names without dashes; a
command with `AllowUnmatchedTokens()` also accepts a `passthrough` array when that name is not
already declared. Input may be a `JsonElement`, `JsonObject`, or
`IReadOnlyDictionary<string, JsonNode?>`.

```csharp
using System.Text.Json;
using Respect.CommandLine;

using var document = JsonDocument.Parse(
    """{"configuration":"release","jobs":8,"dry-run":false,"project":"src/App.csproj"}""");

var bound = StructuredInvocation.Bind(build, document.RootElement);
if (bound.HasErrors)
{
    foreach (var diagnostic in bound.Diagnostics)
    {
        Console.Error.WriteLine($"{diagnostic.Code}: {diagnostic.Message}");
    }

    return ExitCodes.UsageError;
}

var configuration = bound.Values.GetValue<string>("configuration");
var jobs = bound.Values.GetValue<int>("jobs");
var dryRun = bound.Values.HasFlag("dry-run");
```

Conversion uses the same parser and binder as argv, so flags, negatable flags, repeatable
options, enums expressed as `AllowedValues`, positional arguments, defaults, conflicts,
dependencies, and passthrough produce the same bound values and stable `RCL` diagnostics as an
equivalent command line. A non-repeatable option with an optional value (`Arity.ZeroOrOne`) takes
its attached value as a scalar or one-element array, and an empty array for the bare option
(`[]` maps to `--pager`); JSON `null` is not accepted. An argument may share a name with an
injected, global, or inherited option: the argument owns the property, matching argv's separate
option and operand namespaces and the MCP projection. A descriptor that declares an option and an
argument with the same name on the command itself reports `RCL2001` instead of silently dropping
one of them. Duplicate property names in a raw `JsonElement` object follow argv repetition rules:
repeatable options accumulate their values, a non-repeatable option last-wins or reports
`RCL1011` under `StrictRepeats`, and duplicate unknown names produce one diagnostic.

A `CommandCatalog` snapshot can be used instead of a single descriptor to resolve inherited
recursive options and the command path:

```csharp
var bound = StructuredInvocation.Bind(
    application.Catalog,
    new CommandId("acme.build"),
    new JsonObject { ["jobs"] = 8, ["project"] = "src/App.csproj" });
```

To run a command through the normal pipeline and receive the same `OutputEnvelope` as `--json`,
call the structured `ExecuteAsync` overload with the command identifier and structured arguments:

```csharp
using var document = JsonDocument.Parse("""{"jobs":8,"project":"src/App.csproj"}""");
var result = await application.ExecuteAsync(
    new CommandId("acme.build"),
    document.RootElement,
    cancellationToken: cancellationToken).ConfigureAwait(false);

var envelopeJson = result.Envelope.ToJsonString(indented: true);
```

Structured execution reports shape errors and unknown command identifiers as a `UsageError`
envelope with the same fixed keys as any other failed run. Cancellation before or during catalog
retrieval returns the cancelled result (`exitCode` 130, `status` `Cancelled`, `RCL3003`, with
registered host secrets redacted), and an early failure whose secret values cannot all be
registered fails closed with `RCL1019` without emitting input-derived diagnostics.

## Offline help and completion from a catalog snapshot

A passive host, GUI shell, or second process can render help and completion from a serialized
`CommandCatalogSnapshot` without constructing or running an application. Capture a live application
or create a snapshot from descriptors, write it, and load it wherever needed:

```csharp
using Respect.CommandLine;

// Capture from a built application, or from descriptors with no application:
var snapshot = CommandCatalogSnapshot.Capture(application);
// var snapshot = CommandCatalogSnapshot.Create(
//     new ApplicationOptions { Name = "acme", Summary = "Acme developer tools." },
//     [buildDescriptor]);
var json = snapshot.Serialize(indented: true);
File.WriteAllText("catalog.json", json);

if (!CommandCatalogSnapshot.TryDeserialize(
        File.ReadAllText("catalog.json"), out var loaded, out var diagnostics))
{
    foreach (var diagnostic in diagnostics)
    {
        Console.Error.WriteLine($"{diagnostic.Code}: {diagnostic.Message}");
    }

    return ExitCodes.ConfigurationError;
}

// Help: empty/omitted path is root help; pass argv tokens for a command path.
var request = loaded.CreateHelpRequest(["build"]);
Console.WriteLine(TextHelpRenderer.Render(HelpModel.For(request)));
var machineHelp = JsonHelpRenderer.Render(loaded.CreateHelpRequest(["build"]), indented: true);

// Completion: use the snapshot's catalog and effective parser.
// The completion calls require the Respect.CommandLine.Completion package.
var completion = CompletionEngine.Complete(
    CompletionRequest.ForLine(loaded.Catalog, "acme build --")
        with { Parser = loaded.Parser });

// Structured invocation binds against the snapshot with its captured parser and global options.
var bound = StructuredInvocation.Bind(
    loaded,
    new CommandId("acme.build"),
    new JsonObject { ["jobs"] = 8, ["project"] = "src/App.csproj" });
```

The snapshot's `commands` are the canonical `CommandModelJson` descriptor shape, including group,
order, output schema, metadata, aliases, hidden and deprecated declarations; host metadata and
snapshot format/model versions sit beside them. Descriptors, handlers, and providers are not
executed by loading; provider-backed completion still returns `PendingProvider` for the host to
resolve with `CompletionService`. The snapshot does not define product scope, generation, trust, or
freshness rules — a host that caches it owns those checks. See
[architecture.md](architecture.md), [help-output.md](help-output.md), and
[completion.md](completion.md).

## Shell completion

Reference `Respect.CommandLine.Completion` and call `AddCompletion()`. The static builder accepts
providers before `Build()`; a dynamic application calls `application.AddCompletion(providers)` after
registration. The application then has `completion bash|zsh|fish|powershell [--install]` and
`completion complete -- "<line>"`.

```csharp
var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Command(build, context => ExitCodes.Success)
    .AddCompletion([new BranchProvider()])
    .Build();
```

Runtime values are supplied by an `ICompletionProvider` and referenced by name:

```csharp
using System.Collections.Immutable;
using Respect.CommandLine;

internal sealed class BranchProvider : ICompletionProvider
{
    public string Name => "branches";

    public ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
        CompletionContext context,
        CancellationToken cancellationToken)
    {
        var candidates = context.GetArgument("remote")?.Value is "upstream"
            ? new[] { "main", "next" }
            : new[] { "main", "develop" };

        return ValueTask.FromResult(
            candidates
                .Where(branch => branch.StartsWith(context.Word, StringComparison.Ordinal))
                .Select(branch => CompletionItem.For(branch, "Branch."))
                .ToImmutableArray());
    }
}
```

Point the descriptor at the provider with `.CompletesWith("branches")`:

```csharp
.Option("branch", option => option
    .Short('b')
    .Takes(ValueTypeRef.String)
    .CompletesWith("branches"))
```

Named providers that are not registered complete to nothing; they cannot launch a program named
by a descriptor. Install the script with `acme completion bash --install` (or `zsh`, `fish`,
`powershell`). See [Shell completion](completion.md) and
[Cached completion](completion-cache.md) for the full protocol, cache snapshot, and shell support
details.

## MCP server, client config, and security

Reference `Respect.CommandLine.Mcp` and call `AddMcp()` on either kind of application. The package
adds `mcp serve`, `mcp describe` (alias `manifest`), and `mcp config`. The same command descriptors
become MCP tools, input and output schemas, annotations, and `respect://` resources.

```csharp
var application = StaticCommandLineApplication.Create("acme", "1.0.0", "Acme developer tools.")
    .Command("acme.build", build => build
        .Summary("Compile a project.")
        .Option("jobs", option => option
            .Short('j')
            .Takes(ValueTypeRef.Int32)
            .Default(1))
        .Argument("project", argument => argument.Required().OfType(ValueTypeRef.Path)),
        context => ExitCodes.Success)
    .AddMcp()
    .Build();

return await application.RunAsync(args).ConfigureAwait(false);
```

For a dynamic `CommandLineApplication`, call `application.AddMcp()` after creation. Serve over
stdio by configuring a client to run the executable with `mcp serve`:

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

Generate that snippet for a specific client with:

```sh
acme mcp config --client claude
acme mcp config --client vscode --command /usr/local/bin/acme --name acme
acme mcp describe | jq '.tools[].name'
```

Security is configured on `McpOptions.Security` (`McpSecurityOptions`). Denied tools are omitted
from discovery and rejected with `RCL4001`; `ReadOnlyMode` allows only commands declared
`ReadOnly()` with no `FileWrite`/`FileDelete` effects; destructive confirmation is fail-closed; and
an `IMcpAuditSink` receives structured events. `McpJsonLinesAuditSink.OpenFile` provides the
built-in append-only JSON Lines sink.

```csharp
using var audit = McpJsonLinesAuditSink.OpenFile("/var/log/acme-mcp.jsonl");

var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Command(
        "acme.build",
        build => build.Summary("Compile a project."),
        context => ExitCodes.Success)
    .AddMcp(new McpOptions
    {
        ServerTitle = "Acme developer tools",
        Security = new McpSecurityOptions
        {
            AllowedTools = ["acme.read*", "acme.build"],
            DeniedTools = ["acme.delete.production"],
            ReadOnlyMode = false,
            Confirmation = McpConfirmationPolicy.Destructive,
            ConfirmationTimeout = TimeSpan.FromSeconds(30),
            ConfirmationHandler = static (request, cancellationToken) =>
                ValueTask.FromResult(McpConfirmationDecision.Allow),
            AuditSink = audit,
        },
    })
    .Build();

return await application.RunAsync(args).ConfigureAwait(false);
```

The confirmation handler is the host's authorization point: replace the unconditional `Allow`
with a real prompt or policy check of `McpConfirmationRequest` (including its redacted
`Arguments`, `CommandId`, `Effects`, and `Destructive` flag). When no handler is configured,
destructive calls require MCP client elicitation and otherwise fail with `RCL4002`. Runtime
operators can tighten a server without rebuilding it:

```sh
acme mcp serve --read-only
acme mcp serve --allow 'acme.read*' --allow 'acme.build' --deny 'acme.delete*'
acme mcp serve --confirm all --audit /var/log/acme-mcp.jsonl
```

For tests or embedding, construct the server directly and use the same manifest or stdio methods:

```csharp
var server = McpServer.Create(application);
var manifest = await server.DescribeAsync(cancellationToken).ConfigureAwait(false);
```

`McpServer.RunAsync(Stream input, Stream output, CancellationToken)` serves newline-delimited
JSON-RPC 2.0 over any pair of streams. See [MCP server](mcp.md) for protocol revisions, resources,
input/output schema mapping, annotations, dynamic catalogs, and the full security/diagnostic
contract.

## Testing host

`Respect.CommandLine.Testing` runs an application in process through the same captured execution
path as `ExecuteAsync`, without touching configured writers. Assertions throw
`CommandAssertionException` (with the captured `Result`) and are framework-agnostic.

```csharp
using Respect.CommandLine;
using Respect.CommandLine.Testing;

var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Command(
        "acme.build",
        command => command.Option("jobs", option => option.Takes(ValueTypeRef.Int32).Required()),
        context =>
        {
            context.Output.WriteLine("building");
            context.Output.AddData("jobs", context.Values.GetValue<int>("jobs"));
            return ExitCodes.Success;
        })
    .Build();

var host = new CommandTestHost(application);

var success = await host.RunAsync("build", "--jobs", "4");
success
    .AssertSuccess()
    .AssertNoErrors();

var missing = await host.RunAsync("build");
missing
    .AssertFailure()
    .AssertExitCode(ExitCodes.UsageError)
    .AssertDiagnostic(DiagnosticCodes.MissingRequiredOption);

// The result is also available for direct inspection.
var json = success.Envelope.ToJsonString();
```

`CommandTestHost` has constructors for both `StaticCommandLineApplication` and mutable
`CommandLineApplication`; the mutable host reads a fresh catalog snapshot for each run. Arguments
are literal tokens (no response-file expansion, no shell splitting). Pass `CommandExecutionOptions`
and a `CancellationToken` through the explicit overload:

```csharp
var result = await host.RunAsync(
    ["build", "src/App.csproj"],
    new CommandExecutionOptions { Progress = reporter },
    cancellationToken);
```

See [Testing commands](testing.md) for the complete assertion table and captured execution
details.

## Observability

The engine emits standard .NET `Activity` spans and `System.Diagnostics.Metrics` instruments under
`RespectDiagnostics.SourceName` (`"Respect.CommandLine"`). With no listener attached there is no
recording cost beyond the listener check. Spans are named `respect.command` and carry
`respect.command.id`, `respect.command.name`, `respect.exit_code`, and `respect.status`. Metrics
are `respect.command.executions` (counter) and `respect.command.duration` (histogram, seconds),
tagged with the stable command id and status.

```csharp
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Respect.CommandLine;

using var activityListener = new ActivityListener
{
    ShouldListenTo = source => source.Name == RespectDiagnostics.SourceName,
    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
    ActivityStopped = activity =>
    {
        if (activity.DisplayName == "respect.command")
        {
            Console.WriteLine(
                $"{activity.GetTagItem("respect.command.id")} " +
                $"{activity.GetTagItem("respect.status")} " +
                $"{activity.GetTagItem("respect.exit_code")}");
        }
    },
};
ActivitySource.AddActivityListener(activityListener);

using var meterListener = new MeterListener
{
    InstrumentPublished = (instrument, listener) =>
    {
        if (instrument.Meter.Name == RespectDiagnostics.SourceName)
        {
            listener.EnableMeasurementEvents(instrument);
        }
    },
};
meterListener.Start();

return await application.RunAsync(args).ConfigureAwait(false);
```

For OpenTelemetry, add the same names to the SDK:

```csharp
builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing.AddSource(RespectDiagnostics.SourceName))
    .WithMetrics(metrics => metrics.AddMeter(RespectDiagnostics.SourceName));
```

Only handler execution is measured: parsing, help, and completion are not counted. MCP tool calls
wrap the same invocation, so the same spans and metrics cover CLI and MCP runs. See
[Observability](observability.md) for the complete tag and instrument reference.

## Plugins and out-of-process commands

Plugin support is optional and explicit. A plugin references only
`Respect.CommandLine.Abstractions`, declares commands as data through `ICommandProvider`, and
supplies handlers through `ICommandHandlerResolver`. The host decides how assemblies are trusted
and loaded; `StaticCommandLineApplication` has no plugin registration surface.

```csharp
using Respect.CommandLine;

[assembly: PluginContract(ContractVersion.Current)]

public sealed class SamplePlugin : ICommandProvider, ICommandHandlerResolver
{
    public string SourceId => "sample-plugin";

    public ValueTask<IReadOnlyList<CommandContribution>> GetCommandsAsync(CancellationToken cancellationToken)
        => ValueTask.FromResult<IReadOnlyList<CommandContribution>>(
        [
            new CommandContribution
            {
                SourceId = SourceId,
                Descriptor = CommandBuilder.Create("sample.greet", "greet")
                    .Summary("Greet someone.")
                    .Argument("name", argument => argument.Optional())
                    .Build(),
            },
        ]);

    public bool TryResolve(CommandId commandId, out ICommandHandler? handler)
    {
        handler = commandId.Value == "sample.greet" ? new GreetHandler() : null;
        return handler is not null;
    }

    private sealed class GreetHandler : ICommandHandler
    {
        public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
        {
            var name = context.Values.GetValueOrDefault<string>("name") ?? "world";
            context.Output.WriteLine($"Hello, {name}.");
            context.Output.AddData("message", $"Hello, {name}.");
            return ValueTask.FromResult(CommandResult.Success);
        }
    }
}
```

Register one instance as both command source and handler resolver on a dynamic host:

```csharp
using Respect.CommandLine;

var registry = new CommandRegistry();
var application = new CommandLineApplication(registry, new ApplicationOptions
{
    Name = "acme",
    Version = "1.0.0",
});

var plugin = new SamplePlugin();
using var commandRegistration = registry.RegisterSource(plugin);
using var handlerRegistration = application.Handlers.AddResolver(plugin);

return await application.RunAsync(args).ConfigureAwait(false);
```

A plugin can mount under an existing command with `CommandContribution.ParentPath = ["build"]`.
When loading assemblies with `AssemblyLoadContext`, check
`PluginContractAttribute.Version` with `ContractVersion.IsSupported(...)` before touching plugin
types, give each plugin a collectible context, and share the host's
`Respect.CommandLine.Abstractions` assembly. Send loader failures through
`ApplicationOptions.InitialDiagnostics` so they obey `--json`. See [Plugins](plugins.md) and
[`samples/Sample.Cli/PluginLoader.cs`](../samples/Sample.Cli/PluginLoader.cs) for a complete
loader and trust discussion.

Out-of-process commands keep the host's parser, help, and envelope while handlers run in a worker
speaking newline-delimited JSON on stdio. Reference `Respect.CommandLine.Process`; use the mutable
host because it owns the invoker chain. Host side:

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

return await application.RunAsync(args).ConfigureAwait(false);
```

Worker side:

```csharp
using Respect.CommandLine;

var greet = CommandBuilder.Create("worker.greet", "greet")
    .Summary("Greet someone from a worker process.")
    .Argument("name", argument => argument.Required())
    .Build();

var handlers = new CommandHandlerRegistry();
handlers.Add(greet.Id, context =>
{
    var name = context.Values.GetValueOrDefault<string>("name") ?? string.Empty;
    context.Output.WriteLine($"Hello {name}.");
    context.Output.AddData("message", $"Hello {name}.");
    return ExitCodes.Success;
});

return await new CommandWorker([greet], handlers).RunAsync().ConfigureAwait(false);
```

`ProcessCommandProvider.GetCommandsAsync` asks the worker for descriptors and tags each with the
`process:NAME` invocation target; `ProcessInvoker` runs one worker per invocation and streams
output/data/diagnostics back into the host's `IOutput`. Worker handlers can call the host through
`ProcessHost.CallAsync(method, payload, cancellationToken)` when `ProcessHost.IsAvailable`; set
`ProcessInvoker.HostCallHandler` on the host and `ProcessInvoker.Timeout` /
`ProcessCommandProvider.Timeout` for bounds. Workers are trusted code with the host's permissions
and are not a sandbox. The runnable pair is
[`samples/Sample.Worker`](../samples/Sample.Worker/Program.cs); see
[Out-of-process commands](out-of-process.md) for the protocol and limits.

## Migration scan

`Respect.CommandLine.Migration` is a `dotnet tool` guidance scanner for System.CommandLine code.
It reads C# files syntactically, never modifies source, and reports the Respect equivalent for each
construct it recognizes.

```sh
dotnet tool install --global Respect.CommandLine.Migration
respect-migrate scan src --format markdown --output migration-report.md
respect-migrate scan . --format json --fail-on blockers
respect-migrate scan . --json | jq '.data.counts'
```

From this repository, run the tool project directly:

```sh
dotnet run --project tools/Respect.CommandLine.Migration -- scan src --format text
```

`PATH` defaults to `.`; `--format` accepts `text`, `json`, or `markdown`; `--fail-on` accepts
`never`, `blockers`, or `warnings`; and `--output FILE` writes the report atomically (refusing
symlinks and existing files unless `--force` is supplied). Exit `0` means the threshold was not
reached, `1` means a scan/output error or a threshold hit, `2` is a usage error, and `130` is
cancellation. The rule map covers `RootCommand`, `Command`, `Option`/`Argument`, `SetAction`,
`AddCommand`, validators, completion, `Parse`/`Invoke`, response files, directives, and more.
Review findings before rewriting: handler signatures, root/command layout, directives, and
validation behavior still need a person. See
[System.CommandLine migration tool](migration-tool.md) for the full rule map and report shape.
