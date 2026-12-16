# Respect.CommandLine documentation

Respect.CommandLine is a BCL-only command-line framework for .NET 8 and .NET 10. Commands are
declarative data, handlers stay ordinary code, and one command model drives routing, help,
completion, machine-readable output, and an optional MCP server.

## Quick start

```sh
dotnet new console -n acme
cd acme
dotnet add package Respect.CommandLine
```

```csharp
using Respect.CommandLine;

var application = StaticCommandLineApplication.Create("acme", "1.0.0", "Acme developer tools.")
    .Command(
        "acme.build",
        build => build
            .Summary("Compile a project.")
            .Option("jobs", option => option
                .Short('j')
                .Takes(ValueTypeRef.Int32)
                .Default(1)
                .Summary("Number of parallel jobs."))
            .Argument("project", argument => argument
                .Required()
                .OfType(ValueTypeRef.Path)
                .CompletesFiles("*.csproj")),
        context =>
        {
            var project = context.Values.GetValueOrDefault<string>("project");
            var jobs = context.Values.GetValueOrDefault<int>("jobs");

            context.Output.WriteLine($"Building {project} with {jobs} jobs.");
            context.Output.AddData("project", project);
            context.Output.AddData("jobs", jobs);
            return 0;
        })
    .Build();

return await application.RunAsync(args).ConfigureAwait(false);
```

Start with [Getting started](getting-started.html) for the static surface, or jump to the
[Cookbook](cookbook.html) for runnable recipes covering dynamic hosts, typed commands, validation,
JSON output, completion, MCP security, testing, observability, plugins, processes, and migration.
See [Showcase](showcase.html) for the runnable samples and migration tooling in this repository,
and [Roadmap](roadmap.html) for current direction and pending adoption work.

This documentation is published at <https://hoxiee.github.io/Respect.CommandLine/>.
The same declarations can be served as an MCP server once you add `Respect.CommandLine.Mcp` and
`.AddMcp()`; see [MCP server](mcp.html).

## Packages

| Package | Group | Use it for |
|---|---|---|
| `Respect.CommandLine` | Core | Applications and hosts: registration, parsing, binding, help, diagnostics, output, and execution. |
| `Respect.CommandLine.Abstractions` | Core | Plugin and shared-contract projects that must not depend on the engine. |
| `Respect.CommandLine.Completion` | Optional | bash, zsh, fish, and PowerShell completion scripts and custom providers. |
| `Respect.CommandLine.Typed` | Optional | Attribute-declared typed commands with a generated descriptor, binder, and enum mapping. |
| `Respect.CommandLine.Mcp` | Optional | Model Context Protocol server over stdio, with generated tool schemas, resources, security, confirmation, and audit. |
| `Respect.CommandLine.Mcp.AspNetCore` | Optional | Streamable HTTP MCP transport for ASP.NET Core with JSON/SSE, sessions, origin/Host checks, and authorization hooks. |
| `Respect.CommandLine.Analyzers` | Tooling | Roslyn diagnostics (`RCLM001`–`RCLM024`) and safe code fixes for System.CommandLine migration. |
| `Respect.CommandLine.Process` | Optional | Out-of-process command transport over stdio. |
| `Respect.CommandLine.Testing` | Optional | In-process `CommandTestHost` and framework-agnostic assertions. |
| `Respect.CommandLine.Templates` | Tooling | `dotnet new respect-cli` starter template. |
| `Respect.CommandLine.Migration` | Tooling | `respect-migrate scan` for System.CommandLine migration guidance. |

## Guides

<!-- site:page-list -->
