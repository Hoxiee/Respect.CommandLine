# Getting started

This guide builds a CLI whose commands are known at compile time. It does not use plugin loading,
reflection, or assembly discovery.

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

- `ValueTypeRef.Int32`, `Boolean`, and other built-in types convert tokens to typed values;
- `AllowedValues` rejects values outside a declared set, matching without regard to case and binding the declared spelling;
- required values, arity, option conflicts, and dependencies produce usage diagnostics;
- invalid command lines exit with `ExitCodes.UsageError` (`2`).

Use `DescriptorValidator.Validate(descriptor)` directly when a tool needs to inspect a declaration
without registering it.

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
