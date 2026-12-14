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

## Register and run it

```csharp
var registry = new CommandRegistry();
using var registration = registry.Register(new CommandContribution
{
    Descriptor = build,
    SourceId = "acme",
});

var application = new CommandLineApplication(registry, new ApplicationOptions
{
    Name = "acme",
    Version = "1.0.0",
    Summary = "Acme developer tools.",
});

application.Handlers.Add(build.Id, context =>
{
    var project = context.Values.GetValueOrDefault<string>("project");
    var configuration = context.Values.GetValueOrDefault<string>("configuration");
    var jobs = context.Values.GetValueOrDefault<int>("jobs");

    context.Output.WriteLine($"Building {project} ({configuration}, {jobs} jobs).");
    context.Output.AddData("project", project);
    context.Output.AddData("configuration", configuration);
    context.Output.AddData("jobs", jobs);

    return 0;
});

return await application.RunAsync(args);
```

Use `context.Output` instead of `Console`. In normal mode, `WriteLine` writes user-facing output.
Under `--json`, prose goes to standard error and `AddData` contributes to the single JSON document
on standard output.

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

Register the root descriptor once, then register handlers for the subcommand IDs:

```csharp
using var repositoryRegistration = registry.Register(new CommandContribution
{
    Descriptor = repository,
    SourceId = "acme",
});

application.Handlers
    .Add(new CommandId("acme.repo.clone"), context =>
    {
        var url = context.Values.GetValueOrDefault<string>("url") ?? string.Empty;
        var depth = context.Values.GetValueOrDefault<int>("depth", 0);
        context.Output.WriteLine($"Cloning {url} (depth {depth}).");
        return 0;
    })
    .Add(new CommandId("acme.repo.sync"), context =>
    {
        context.Output.WriteLine("Synchronizing repository.");
        return 0;
    });
```

`acme repo clone URL` now routes to `acme.repo.clone`. The generated help and completion use the
same tree.

## Validate declarations and values

`CommandRegistry.Register` validates the complete descriptor. If any descriptor is invalid, it
throws `CommandRegistrationException` and registers nothing from that call. Typical declaration
errors include duplicate option names, a required option with a default, or a positional argument
after an optional one.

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

## Enable shell completion

Reference `Respect.CommandLine.Completion`, then opt in:

```csharp
application.AddCompletion();
```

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

## Keep the application static

Nothing else is required. Do not implement a plugin loader and do not call `RegisterSource`; the
application will expose only the descriptors registered by its own code. `CommandRegistry` being
mutable does not create an external loading mechanism.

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
