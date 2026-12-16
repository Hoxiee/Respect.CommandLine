# Getting started

This guide builds a CLI whose commands are known at compile time. It does not use plugin loading,
reflection, or assembly discovery. For a concept mapping from System.CommandLine, including
deliberate differences, see
[System.CommandLine compatibility](system-command-line-compatibility.md).

## Scaffold a project

To start from a working host instead of copying the snippets below:

```sh
dotnet new install Respect.CommandLine.Templates
dotnet new respect-cli -n MyCli
```

Pass `--Framework net8.0` to target .NET 8 instead of the default `net10.0` (both LTS frameworks
are supported), and `--RespectVersion X.Y.Z` to select a different Respect package version (the
template defaults to the version it ships with). The template creates `Program.cs` and `MyCli.csproj` with a `greet` command, an output schema,
`--help`/`--json`, and `.AddMcp()` already wired. Run `dotnet run -- greet --name Ada` or
`dotnet run -- mcp describe`; publish with `dotnet publish -c Release -p:PublishAot=true` if you
need a native binary. Continue with the manual setup below to add your own commands.

## Create a command

An application references `Respect.CommandLine`. Define each command as an immutable descriptor:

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
```

The first builder argument is a stable `CommandId`; the second is what the user types. Handlers
are resolved by ID, so renaming the user-facing command does not silently select different code.

## Build and run it

For a static CLI, use `StaticCommandLineApplication`. Its builder compiles and seals the command
tree at `Build()`:

```csharp
var application = StaticCommandLineApplication.Create("acme", "1.0.0", "Acme developer tools.")
    .Command(build, context =>
    {
        var project = context.Values.GetValueOrDefault<string>("project");
        var configuration = context.Values.GetValueOrDefault<string>("configuration");
        var jobs = context.Values.GetValueOrDefault<int>("jobs");

        context.Output.WriteLine($"Building {project} ({configuration}, {jobs} jobs).");
        context.Output.AddData("project", project);
        context.Output.AddData("configuration", configuration);
        context.Output.AddData("jobs", jobs);

        return 0;
    })
    .Build();

return await application.RunAsync(args);
```

The builder also accepts an identifier instead of a built descriptor, with the user-facing name
taken from its last segment (`acme.build` → `build`):

```csharp
.Command("acme.build", configure => configure
    .Summary("Compile a project.")
    .Argument("project", argument => argument.Required()),
    context => 0)
```

Pass an explicit name with `CommandBuilder.Create("acme.build", "build")` when it differs from the
identifier. `Command` and `Handler` accept handlers returning `int`, `ValueTask<int>`, or
`ValueTask<CommandResult>`.

Use `context.Output` instead of `Console`. In normal mode, `WriteLine` writes user-facing output.
Under `--json`, prose goes to standard error and `AddData` contributes to the single JSON document
on standard output.

For an application that needs runtime registration or plugins, use `CommandLineApplication` over
a mutable `CommandRegistry` instead; that path is documented in [Plugins](plugins.md).

## Add subcommands

Declare a self-contained command tree inline:

```csharp
var repository = CommandBuilder.Create("acme.repo", "repo")
    .Summary("Manage repositories.")
    .Subcommand("acme.repo.clone", "clone", clone => clone
        .Summary("Clone a repository.")
        .Argument("url", argument => argument.Required().OfType(ValueTypeRef.String))
        .Option("depth", option => option.Takes(ValueTypeRef.Int32).ValueName("N")))
    .Subcommand("acme.repo.sync", "sync", sync => sync
        .Summary("Synchronize with the remote."))
    .Build();
```

Add the root with `Command(repository)` and register handlers for the inline subcommand IDs with
`Handler`:

```csharp
var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Command(repository)
    .Handler("acme.repo.clone", context =>
    {
        var url = context.Values.GetValueOrDefault<string>("url") ?? string.Empty;
        var depth = context.Values.GetValueOrDefault<int>("depth", 0);
        context.Output.WriteLine($"Cloning {url} (depth {depth}).");
        return 0;
    })
    .Handler("acme.repo.sync", context =>
    {
        context.Output.WriteLine("Synchronizing repository.");
        return 0;
    })
    .Build();
```

`acme repo clone URL` now routes to `acme.repo.clone`. The generated help and completion use the
same tree.

## Validate declarations and values

`StaticCommandLineApplicationBuilder.Build()` validates the complete tree and throws
`CommandRegistrationException` with every error rather than dropping a broken command. Name
conflicts and duplicate identifiers are also errors here. (A dynamic `CommandRegistry.Register`
validates each descriptor at registration time and reports cross-plugin conflicts through the
catalog.) Typical declaration errors include duplicate option names, a required option with a
default, or a positional argument after an optional one.

Runtime input is validated before the handler runs:

- built-in converters cover `string`, `bool`, `char`, `sbyte`, `byte`, `short`, `ushort`, `int`,
  `uint`, `long`, `ulong`, `float`, `double`, `decimal`, `guid`, `path`, `uri`, `version`,
  `timespan`, `datetime`, `dateonly`, and `timeonly`; register domain types through
  `ApplicationOptions.Converters`;
- `AllowedValues` rejects values outside a declared set, matching without regard to case and binding the declared spelling;
- required values, arity, option conflicts, and dependencies produce usage diagnostics;
- invalid command lines exit with `ExitCodes.UsageError` (`2`).

Use `DescriptorValidator.Validate(descriptor)` directly when a tool needs to inspect a declaration
without registering it.

### Add custom validation

Declarative checks cover individual values; a host validator runs on the fully bound invocation
just before the handler. It can inspect every value and cross-field rules:

```csharp
var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Command(build, context => 0)
    .Validator("acme.build", context =>
    {
        if (context.Values.GetValueOrDefault<int>("jobs") > 64)
            context.AddError("--jobs cannot exceed 64.", "jobs");
    })
    .Build();
```

`AddError` reports `RCL1017` and prevents the handler from running (exit `2`); `AddWarning` reports
the warning and lets it run. A validator receives the command descriptor, bound values, typed
command path, original raw arguments, and the host service provider. Register several validators
for one command with repeated `Validator` calls; they run in registration order. On a dynamic
`CommandLineApplication`, use `application.Validators.Add(new CommandId("acme.build"), ...)`.
Validator exceptions follow `RethrowHandlerExceptions`: contained as `RCL3002` (exit `1`) by
default, or rethrown when the host opts in.

## Split command-line text and expand response files

`RunAsync` accepts either process arguments or one command-line string:

```csharp
return await application.RunAsync("build --configuration release \"src/App.csproj\"");
```

`CommandLineTokenizer` performs a small, shell-independent split: whitespace separates arguments,
single and double quotes group, `\"` and `\\` escape inside double quotes, and a backslash escapes
whitespace or a line break outside them. It never expands variables, globs, or command
substitution. `Tokenize` returns `RCL1018` diagnostics for unterminated quotes, oversized lines, or
too many arguments; `Split` throws `FormatException` for the same cases.

Response files are enabled by default. An argument beginning with `@` names a UTF-8 file whose
arguments are inserted in place before routing, binding, and `--json` prescan:

```text
# args.rsp
--configuration release
"src/App.csproj"
```

```csharp
return await application.RunAsync(["build", "@args.rsp"]);
```

Expansion is deliberately bounded: 1 MiB per file, 4 MiB total, depth 8, 65,536 arguments, cycle
detection, directory rejection, strict UTF-8, and `#` comments at token start. Relative paths
resolve against `ResponseFileOptions.BaseDirectory` (the process working directory by default),
including nested `@file` references. `@` after `--` is literal. Tune or disable expansion through
`ApplicationOptions.ResponseFiles`. A host that scans global options before building its catalog
can call `ResponseFileExpander.Expand` first; a malformed or missing response file fails with
`RCL1015`/`RCL1016` before any handler or help output.

## Inherit options and forward unmatched tokens

Mark an option `Recursive()` to make it available on the declaring command and every descendant:

```csharp
var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Command(
        CommandBuilder.Create("acme.repo", "repo")
            .Option("verbose", option => option.Short('v').Recursive())
            .Subcommand("acme.repo.sync", "sync", sync => sync)
            .Build(),
        context => 0)
    .Handler("acme.repo.sync", context =>
    {
        if (context.Values.HasFlag("verbose"))
            context.Output.WriteLine("Synchronizing verbosely.");
        return 0;
    })
    .Build();
```

`acme repo sync --verbose` and `acme --verbose repo sync` both bind the option. A descendant may
redeclare the option to override it; the nearest declaration wins. Inherited options appear under
`INHERITED OPTIONS` in text help and `data.inheritedOptions` in `--help --json`, and completion
offers them for descendants.

By default an unknown option or excess operand is a usage error (`RCL1002`/`RCL1007`). A wrapper
command that forwards its tail to another program opts out per command:

```csharp
var wrap = CommandBuilder.Create("acme.run", "run").AllowUnmatchedTokens().Build();
```

Unknown options, excess operands, and everything after `--` then appear in
`context.Values.UnparsedTokens` in source order, while the command's own declared options and
arguments still parse normally. Response files are expanded first, so the forwarded tail contains
the actual tokens.

## Add environment and configuration fallbacks

An option may name an environment variable in its descriptor:

```csharp
.Option("jobs", option => option
    .Takes(ValueTypeRef.Int32)
    .FromEnvironment("ACME_JOBS")
    .Default(1))
```

Configuration sources are host-provided implementations of `IConfigurationSource`; they receive
the resolved command path and option name. Binding uses this precedence order:

```text
command line > environment variable > configuration source > declared default
```

`context.Values.GetSource(name)` reports which source supplied the winning value. Configuration
providers are registered through `ApplicationOptions.ConfigurationSources`; Respect.CommandLine
does not require a particular configuration library.

## Read global options before composition

A host that must act on an option before it can build its command tree — a profile directory,
a configuration root — declares it as a global parser option and scans the raw arguments with
`GlobalOptionParser`:

```csharp
var parser = ParserOptions.Default with
{
    GlobalOptions =
    [
        new OptionDescriptor
        {
            Name = "profile",
            Arity = Arity.ExactlyOne,
            ValueType = ValueTypeRef.String,
            ValueName = "DIR",
            Summary = "Use a separate profile directory.",
        },
    ],
};

var scan = GlobalOptionParser.Parse(args, parser);
if (scan.HasErrors)
{
    foreach (var diagnostic in scan.Diagnostics)
        Console.Error.WriteLine(diagnostic.Message);
    return ExitCodes.UsageError;
}

string? profile = null;
if (scan.TryGetOption("profile", out var option))
    profile = option.Last.Values[0].Text;

// Build the catalog with the same parser options; pass the original args unchanged.
var app = new CommandLineApplication(registry, new ApplicationOptions
{
    Name = "acme",
    Parser = parser,
});
return await app.RunAsync(args);
```

The scan uses the same long/short resolution, value consumption, abbreviation rule and `--`
terminator as the application parser. `scan.Remaining` contains the tokens not consumed by a global
option, retaining their original indices, which is useful for lazy composition decisions. Unknown
command options are left in `Remaining` and out of `Diagnostics`: the scanner runs before routing
and must not reject an option that belongs to a command.

## Enable shell completion

Reference `Respect.CommandLine.Completion`, then opt in:

```csharp
var application = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Command(build, context => 0)
    .AddCompletion()
    .Build();
```

On a runtime-extensible `CommandLineApplication`, call `application.AddCompletion()` after
registration.

This adds the `completion` command. For example:

```console
acme completion bash --install
acme completion zsh --install
```

Command, option, `AllowedValues`, file, and directory completion comes from the descriptors. Values
known only at runtime can use a host-registered `ICompletionProvider`; see
[Shell completion](completion.md).

## Declare typed commands

Reference `Respect.CommandLine.Typed` when you prefer attributed argument classes over building
descriptors by hand. The generator runs at build time and emits a pure `CommandDescriptor`, a
reflection-free binder, enum mappings and provider registrations; nothing about the model changes.

```csharp
using Respect.CommandLine;
using Respect.CommandLine.Typed;

[Command("acme.greet", "greet", Summary = "Greet someone.")]
public sealed partial class GreetArgs
{
    [Argument(Required = true)]
    public string Name { get; set; } = string.Empty;

    [Option("style", Default = "plain")]
    public GreetingStyle Style { get; set; }

    [Flag("upper", Short = 'u', Negatable = true)]
    public bool Upper { get; set; }

    [Passthrough]
    public ImmutableArray<string> Extra { get; set; } = [];
}

public enum GreetingStyle
{
    Plain,
    [Value("jsonl")] JsonLines,
}

sealed class GreetHandler : ITypedCommandHandler<GreetArgs>
{
    public ValueTask<CommandResult> ExecuteAsync(
        GreetArgs arguments, CommandContext context, CancellationToken cancellationToken)
        => ValueTask.FromResult(CommandResult.Success);
}
```

Register it like any other command:

```csharp
var app = StaticCommandLineApplication.Create("acme", "1.0.0")
    .Configure(options => options with { Converters = options.Converters.With(GreetArgs.Converters) })
    .Command(GreetArgs.Descriptor, new TypedCommandHandler<GreetArgs>(new GreetHandler()))
    .Build();
```

For a fixed typed-only CLI, let the generator assemble the host instead. Add
`[TypedHandler(typeof(GreetHandler))]` to the command and declare a partial application class:

```csharp
[TypedApplication("acme", Version = "1.0.0", Summary = "Acme developer tools.")]
public static partial class AcmeHost
{
}

// Program.cs
return await AcmeHost.RunAsync(args);
```

The generated `AcmeHost` exposes `CreateBuilder()`, `Build()`, and `RunAsync(args)` with every
`[Command]` type in the compilation. Simple invocations take a compiled route table and direct
fast path without constructing the full catalog; help, `--json`, MCP, validation failures, and
complex declarations fall back to the complete `StaticCommandLineApplication`. Use
`AcmeHost.CreateBuilder().AddMcp().Build()` when the process needs MCP or other builder extensions.

Attributes map to the same descriptor fields: `Requires`-style dependencies via `DependsOn`,
`[Completion]`/`[CompletionProvider]` hints, `[ValueConverter]` custom types, `Secret`,
`Effects`, `Group`/`Order`, `PayloadType`, `ReadOnly`, recursive options, passthrough and
`AllowUnmatchedTokens`. Enum tokens become `AllowedValues` with kebab-case defaults overridable by
`[Value("…")]`; invalid combinations produce generator diagnostics `RCLT001`–`RCLT010`. See
[`samples/Sample.Typed`](../samples/Sample.Typed/Program.cs) for a native-AOT-published example.

### Describe the result payload

A command can declare a JSON Schema for its structured `data` payload. Non-typed commands use
`CommandBuilder.OutputSchema(string)` with JSON text, or `OutputSchema<T>(JsonTypeInfo<T>)` with
source-generated metadata. Typed commands set `OutputType`:

```csharp
public sealed record GreetResult
{
    public string Message { get; init; } = string.Empty;
    public int Times { get; init; }
}

[Command("acme.greet", "greet", OutputType = typeof(GreetResult))]
public sealed partial class GreetArgs
{
    // ...
}
```

The generator emits a schema for the public properties using camelCase names, honoring
`[JsonPropertyName]` and `[JsonIgnore]`. The schema is stored as `CommandDescriptor.OutputSchema`
and surfaced in MCP as a conditional `outputSchema` constraint on `data` when `status` is
`Success`; error results may carry null or partial data. It does not change input parsing. The
descriptor schema is documented in [Command descriptor schema](schema/README.md).

### Report progress

Handlers can report progress when their host supplies a reporter:

```csharp
context.Progress?.Report(1, 3, "compiling");
```

Ordinary CLI runs leave `context.Progress` null. Captured hosts can pass
`new CommandExecutionOptions { Progress = reporter }` to `ExecuteAsync`; the MCP server creates one
when a `tools/call` carries a `progressToken` and turns updates into `notifications/progress`. See
[MCP server](mcp.md#progress-notifications).

## Run commands out of process

For handlers that live in a worker process, reference `Respect.CommandLine.Process`, install a
`ProcessInvoker` for the worker's target, and contribute its descriptors with
`ProcessCommandProvider`. The host still parses, binds, renders help, and owns the output envelope;
see [Out-of-process commands](out-of-process.md).

## Why the static application is closed

`StaticCommandLineApplication` exposes only `Options`, the immutable `Catalog`, `RunAsync`, and the
static `Create` methods. It has no `Registry`, no handler registry, no `AddInvoker`, no
`Register`/`RegisterSource`, and no provider hook. `Build()` validates the descriptors, compiles
one immutable catalog, copies the handlers, and returns an application that has no command-tree
mutation path. Continuing to use the builder after `Build()` cannot change an application already
built, and no framework code scans assemblies or loads plugins behind its back.

In-process reflection is outside this boundary: code already running with full trust in the same
process can reach private fields. Use process isolation if the worker or plugin is not trusted.

For fast process startup, publish with ReadyToRun:

```sh
dotnet publish -c Release -r linux-x64 --self-contained false -p:PublishReadyToRun=true
```

Replace `linux-x64` with the deployment target's runtime identifier. ReadyToRun stays
framework-dependent and precompiles the IL so the runtime does not JIT the startup path on every
launch; see [Benchmarks](benchmarks.md#readytorun-and-native-aot) for measurements.

For Native AOT publishing, see the complete [Sample.Aot](../samples/Sample.Aot/Program.cs). Dynamic
assembly loading is incompatible with Native AOT, but ordinary command registration is supported
and verified in CI.
