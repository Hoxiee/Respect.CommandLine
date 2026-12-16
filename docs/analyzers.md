# Roslyn analyzers and code fixes

`Respect.CommandLine.Analyzers` is an optional Roslyn analyzer and code-fix package that flags
System.CommandLine constructs in C# and reports the Respect.CommandLine replacement. It complements
the `respect-migrate scan` CLI: the scanner inventories a source tree without building it, while the
analyzer uses the compiler's semantic model to give in-IDE diagnostics and safe code fixes where a
direct conversion is well defined.

The package targets `netstandard2.0`, contains no runtime dependency on `Respect.CommandLine` or
`System.CommandLine`, and ships both assemblies under `analyzers/dotnet/cs/`:

- `Respect.CommandLine.Analyzers.dll` — `SystemCommandLineMigrationAnalyzer` with diagnostics
  `RCLM001`–`RCLM024`.
- `Respect.CommandLine.Analyzers.CodeFixes.dll` — `SystemCommandLineMigrationCodeFixProvider`.

The analyzer is built against Microsoft.CodeAnalysis.CSharp 4.14.0 and the code-fix assembly also
references Microsoft.CodeAnalysis.CSharp.Workspaces 4.14.0; both are compile-time assets only and are
not listed as package dependencies.

## Install

```sh
dotnet add package Respect.CommandLine.Analyzers
```

Or add it to a project file:

```xml
<ItemGroup>
  <PackageReference Include="Respect.CommandLine.Analyzers" PrivateAssets="all" />
</ItemGroup>
```

The diagnostics appear in `dotnet build` and in C# IDEs that load NuGet analyzers (Visual Studio,
Rider, Visual Studio Code with C# Dev Kit, OmniSharp). Code fixes are offered in the IDE lightbulb
menu. The analyzer requires the project to restore the System.CommandLine assembly it is migrating
from, because detection is semantic; a using directive is still reported when its namespace text
matches `System.CommandLine` even if the assembly is missing. A project that only removes a using
directive and never resolved System.CommandLine types should use `respect-migrate` for text-level
scanning.

Code fixes emit code that references `Respect.CommandLine`, so add the
[`Respect.CommandLine` package](getting-started.md) to the project when applying a fix. The analyzer
package itself does not add that dependency.

## Rules

Severity is the analyzer default. Every rule has category `Respect.CommandLine.Migration`, is
enabled by default, and carries a help link to the corresponding rule below.

| Rule | Severity | Detected System.CommandLine construct | Respect.CommandLine direction |
|---|---|---|---|
| <a id="rclm001"></a>`RCLM001` | Info | `using System.CommandLine...` directive (including aliases and static usings) | Respect.CommandLine does not provide the System.CommandLine namespace; use Respect descriptors and builder APIs. |
| <a id="rclm002"></a>`RCLM002` | Info | `RootCommand` | `StaticCommandLineApplication.Create(name, version)` or `new CommandLineApplication(registry, options)`; move a root action to a named command. |
| <a id="rclm003"></a>`RCLM003` | Info | `Command` | `CommandBuilder.Create(id, name)`, `.Subcommand(...)`, or `CommandContribution.ParentPath` with a stable `CommandId`. |
| <a id="rclm004"></a>`RCLM004` | Info | `Option<T>` / `Option` | `CommandBuilder.Option(name, o => ...)` or `OptionDescriptor` with `ValueTypeRef`, `Short`, `Alias`, `Repeatable`, `Recursive`, `Negatable`, `Default`, `Required`, and `AllowedValues`. |
| <a id="rclm005"></a>`RCLM005` | Info | `Argument<T>` / `Argument` | `CommandBuilder.Argument(name, a => ...)` or `ArgumentDescriptor` with `.OfType(...)`, `.Required()`/`.Optional()`/`.Many(...)`, and `context.Values` binding by name. |
| <a id="rclm006"></a>`RCLM006` | Warning | `SetAction` / `SetHandler` | Handlers registered with `StaticCommandLineApplicationBuilder.Command`/`Handler` or `CommandLineApplication.Handlers.Add`; handlers receive `CommandContext`, and Respect's root is a dispatcher with no root action. |
| <a id="rclm007"></a>`RCLM007` | Info | `AddOption` / `AddArgument` | `.Option(name, ...)` / `.Argument(name, ...)` while building the descriptor, or `.Options(...)` / `.Arguments(...)` for shared descriptors. |
| <a id="rclm008"></a>`RCLM008` | Info | `AddCommand` | `CommandBuilder.Subcommand(id, name, ...)` for an inline tree or `CommandContribution.ParentPath` to mount under another command. |
| <a id="rclm009"></a>`RCLM009` | Info | `Command.Add(...)`, `Options.Add`, `Arguments.Add`, `Subcommands.Add` and other collection `Add` calls on System.CommandLine collections | Declarative builder composition: `.Option`/`.Argument`/`.Subcommand`, `.Options(...)`/`.Arguments(...)`/`.Subcommands(...)`, or descriptors populated before `Build()`. |
| <a id="rclm010"></a>`RCLM010` | Warning | `Parse`, `Invoke`, `InvokeAsync` | `StaticCommandLineApplication.RunAsync(args)` or `CommandLineApplication.RunAsync(args)`; low-level `ArgumentParser.Parse` and `CommandRouter.Route` remain available for introspection. |
| <a id="rclm011"></a>`RCLM011` | Warning | `ParseResult.GetValue`, `GetRequiredValue`, `GetValueForOption`, `GetValueForArgument` | `CommandContext.Values` (`IParsedValues`): `GetValue<T>("name")`, `TryGetValue`, `GetValueOrDefault<T>`, or `GetValues<T>`; keys are bare declared names without dashes. |
| <a id="rclm012"></a>`RCLM012` | Warning | `ParseResult` type reference (including handler parameters and return types) | Handlers receive `CommandContext`; read bound values from `context.Values` and diagnostics from the run result instead of passing `ParseResult`. |
| <a id="rclm013"></a>`RCLM013` | Warning | `ParserConfiguration`, `CommandLineBuilder`, and `Use*` builder APIs | `ApplicationOptions.Parser` (`ParserOptions`), `ApplicationOptions.ResponseFiles`, built-in standard options/help, and no middleware builder pipeline. |
| <a id="rclm014"></a>`RCLM014` | Info | `CommandLineParser.SplitCommandLine` | `CommandLineTokenizer.Tokenize` or `Split` (or `RunAsync(string)`); the tokenizer is bounded and never evaluates variables, globs, backticks, or shell operators. |
| <a id="rclm015"></a>`RCLM015` | Warning | `AddValidator`, `Validators.Add`, collection `Add` on validator collections | Host `ICommandValidator` registered on the builder or `CommandValidatorRegistry`, or declarative `AllowedValues`/`ConflictsWith`/`DependsOn`/arity checks; descriptors stay data. |
| <a id="rclm016"></a>`RCLM016` | Info | `AddCompletions`, `CompletionSources` / `Completions` collection `Add` | `CompletionHint`, `.CompletesFiles()`, `.CompletesDirectories()`, `.CompletesWith(provider)`, and `AddCompletion` from the optional `Respect.CommandLine.Completion` package. |
| <a id="rclm017"></a>`RCLM017` | Info | `AddAlias`, `Aliases.Add` | `.Short('x')` for a single-character short name and `.Alias(...)` for additional long names. |
| <a id="rclm018"></a>`RCLM018` | Warning | `Directive` types (including `SuggestDirective`, `DiagramDirective`, `EnvironmentVariablesDirective`) and `Directives` collection `Add` | Respect never executes command-line tokens as directives; use `--help --json`, the completion package, or host configuration. String-literal directive tokens such as `[parse]` are left to `respect-migrate scan`. |
| <a id="rclm019"></a>`RCLM019` | Info | `ArgumentArity` and symbol `Arity` properties | `Arity`, `.WithArity(...)`, `.Optional()`/`.Many(...)`, or `.Takes`/`.TakesOptional`/`.TakesMany`; Respect parses POSIX/GNU grammar only. |
| <a id="rclm020"></a>`RCLM020` | Warning | `ResponseFileTokenReplacer` type or property | `ResponseFileExpander` and `ApplicationOptions.ResponseFiles` for bounded `@file` expansion, or host preprocessing before `RunAsync` for arbitrary token rewriting. |
| <a id="rclm021"></a>`RCLM021` | Info | `InvocationConfiguration` / `InvocationContext` | `ApplicationOptions`, `CommandContext`, captured `CancellationToken`, and `CommandExecutionResult` from `ExecuteAsync`; there is no invocation middleware pipeline. |
| <a id="rclm022"></a>`RCLM022` | Info | `AcceptOnlyFromAmong` / `FromAmong` | `.AllowedValues("value", ...)` on the option or argument descriptor; matching is case-insensitive and binds the declared spelling. |
| <a id="rclm023"></a>`RCLM023` | Info | `Recursive` property | `OptionBuilder.Recursive()` or `OptionDescriptor.Recursive`; descendant commands inherit the option. |
| <a id="rclm024"></a>`RCLM024` | Info | `TreatUnmatchedTokensAsErrors` property | `CommandBuilder.AllowUnmatchedTokens()`; unknown options and excess operands join `context.Values.UnparsedTokens` in source order. |

Detection is semantic: a symbol is matched only when its containing namespace is `System.CommandLine`
or a child namespace. Local types named `Option`, `Command`, `RootCommand`, `ParseResult`, and so on
in other namespaces are ignored, as are unrelated `Add` calls on `List<T>`. Aliases
(`using SCL = System.CommandLine;`), type aliases, `global::` names, and fully-qualified names are
resolved through the semantic model. Source-generated files are not analyzed
(`GeneratedCodeAnalysisFlags.None`). Diagnostics are not reported for code that does not bind to a
System.CommandLine symbol, apart from the namespace-text check on using directives.

## Supported code fixes

Only two conversions are implemented. Everything else is diagnostic-only by design: turning
multiple commands, validator delegates, completion providers, directives, or a parser pipeline into
Respect descriptors needs a human decision about command identity, binding, and behavior. The
analyzer does not offer a rewrite that would not compile or would silently change the command tree.

### `RCLM014` — replace `SplitCommandLine`

The code fix title is **Replace SplitCommandLine with Respect CommandLineTokenizer.Split**.

```csharp
// before
using System.CommandLine.Parsing;

class C
{
    IEnumerable<string> Split(string line) => CommandLineParser.SplitCommandLine(line);
}

// after
class C
{
    IEnumerable<string> Split(string line) =>
        global::System.Linq.Enumerable.ToArray<string>(
            global::Respect.CommandLine.CommandLineTokenizer.Split(line));
}
```

The replacement returns a concrete `string[]` assembled through
`System.Linq.Enumerable.ToArray<string>(...)`, so it works whether the consuming code expects
`string[]`, `IEnumerable<string>`, or a collection expression context. When no other reference in
the file binds to a System.CommandLine type, member, or namespace, the fix also removes
`using System.CommandLine...` directives from that file so the project can drop the
System.CommandLine package. If other System.CommandLine usages remain, the usings are kept. The file
must reference `Respect.CommandLine` for the fixed code to compile.

Behavior note: `CommandLineTokenizer.Split` has the Respect tokenizer's bounded grammar (4 MiB
input, 65,536 tokens, no variable expansion, globbing, backticks, or shell operators) and throws
`FormatException` on an unterminated quote. `CommandLineTokenizer.Tokenize` returns diagnostics
instead of throwing and is the API to use for user-facing error reporting.

Trivia note: the fix preserves the argument expression's trivia and comments (including comments
inside the argument list), keeps file-header comments when a removed using carried them, and retains
comments on preserved usings. If the preserved argument still references a System.CommandLine type
or member (for example `CommandLineParser.SplitCommandLine(new Option<string>("--x").Name)`), the
System.CommandLine usings are kept because the argument still needs them; otherwise they are
removed.

### Supported simple root-command program

The code fix title is **Convert supported root command program to Respect.CommandLine**. It is
offered on any RCLM diagnostic in a file that matches this exact shape; the fix rewrites the whole
file and removes the System.CommandLine using directives. This is a deliberately narrow shape, not
a general codemod:

1. The file contains only top-level statements (no namespace or type declarations) and no
   preprocessor directives. Other `using` directives are preserved and `using Respect.CommandLine;`
   is added; System.CommandLine usings are removed.
2. Exactly one root variable is declared as `new RootCommand()` or `new RootCommand("summary")`
   (literal arguments only, no object initializer).
3. Zero or more option variables are declared as `new Option<T>("--name", ...literal aliases...)`,
   and zero or more argument variables as `new Argument<T>("name")`. Only these value types are
   mapped: `string`, `bool`, `char`, `sbyte`, `byte`, `short`, `ushort`, `int`, `uint`, `long`,
   `ulong`, `float`, `double`, `decimal`, `Guid`, `Uri`, `Version`, `TimeSpan`, `DateTimeOffset`,
   `DateOnly`, and `TimeOnly`. Nullable types and custom types are not supported.
   - Option long names must start with `--`; aliases are `-x` (one alphanumeric character) or
     `--alias`. Argument names are literal names.
   - Names and aliases must be valid Respect names: lowercase ASCII letters/digits with hyphens
     (no leading hyphen, first character letter/digit).
   - Option object initializers support `Description = "..."`, `Required`/`IsRequired = true|false`,
     and `Recursive = true|false`. Argument object initializers support `Description = "..."` and
     `Arity = ArgumentArity.ExactlyOne|ZeroOrOne|ZeroOrMore|OneOrMore`. Any other initializer
     (`Arity` on an option, default value factories, validators, custom parsers, completions, etc.)
     makes the file unsupported for the fix.
4. Every declared option and argument is attached exactly once, in some order, with
   `root.AddOption(x)`, `root.AddArgument(x)`, `root.Add(x)`, `root.Options.Add(x)`, or
   `root.Arguments.Add(x)`. Subcommands are not supported.
5. Exactly one `root.SetAction(lambda)` call exists. The lambda is synchronous (not `async`), takes
   one untyped or typed parameter with no modifiers/default, and has either an expression body or a
   block body returning `int` or `void`. Inside the body the only references to the lambda parameter
   are calls to `GetValue`, `GetRequiredValue`, `GetValueForOption`, or `GetValueForArgument` with
   one argument: a declared option/argument variable or a string literal. Result types must map to
   one of the supported value types above and must match the referenced declaration's value type.
   A variable argument maps to that declaration's primary bare name (regardless of the C# variable
   name). A string literal must exactly match a declared option/argument primary name (with or
   without `--` for an option), a declared long alias (`--alias` or bare alias), or a declared short
   alias (`-x` for an option); it maps to that declaration's primary bare name. A string literal
   that matches no declared option/argument, matches more than one, or has the wrong value type
   makes the file unsupported and the fix is refused; dashes are never stripped blindly. No other
   references to the lambda parameter or to the root/option/argument variables are allowed. Other
   statements and local variables in the body are preserved.
6. The last top-level statement is `return root.Parse(args).Invoke();` or
   `root.Parse(args).Invoke();`, with the exact `args` identifier and no arguments on `Invoke`.

The generated program looks like:

```csharp
using Respect.CommandLine;

var app = StaticCommandLineApplication.Create("app").Summary("Acme tool.")
    .Command("app.run", command => command
        .Option("name", option => option.Short('n').Takes(ValueTypeRef.String).Summary("Name to greet."))
        .Option("count", option => option.Takes(ValueTypeRef.Int32).Required())
        .Argument("target", argument => argument.OfType(ValueTypeRef.String).Optional().Summary("Target path.")),
        context =>
        {
            var value = context.Values.GetValueOrDefault<string>("name");
            var number = context.Values.GetValue<int>("count");
            var path = context.Values.GetValueOrDefault<string>("target");
            return 0;
        })
    .Build();

return await app.RunAsync(args);
```

Mapping rules:

- Root summary becomes `.Summary(...)` on the application builder.
- Option/argument `Description` becomes `.Summary(...)`. `Option<T>` maps to `.Option(name, o => ...)`:
  non-boolean `T` uses `.Takes(ValueTypeRef.X)`, while `Option<bool>` becomes a Respect boolean flag
  (no `.Takes`); aliases become `.Short('x')` or `.Alias("long")`; `Required` becomes `.Required()`;
  `Recursive` becomes `.Recursive()`.
- `Argument<T>` maps to `.Argument(name, a => a.OfType(ValueTypeRef.X)...)`. Argument arity maps as
  follows: `ExactlyOne` → default, `ZeroOrOne` → `.Optional()`, `ZeroOrMore` → `.Many(0)`,
  `OneOrMore` → `.Many(1)`.
- `parseResult.GetValue*` becomes `context.Values.GetValueOrDefault<T>("name")`, and
  `GetRequiredValue*` becomes `context.Values.GetValue<T>("name")`. Keys are the referenced
  declaration's primary bare name without leading dashes. Variable lookups use the declared primary
  name; string-literal lookups resolve against primary names, long aliases, and short aliases and
  emit the primary name (for example `GetValue<bool>("-a")` on `Option<bool>("--admin", "-a")`
  becomes `GetValueOrDefault<bool>("admin")`, and `GetValue("--output")` on primary `--out` becomes
  `GetValueOrDefault<string>("out")`). Unknown, ambiguous, or type-mismatched literal keys cause
  the converter to decline the whole-program fix.
- A `void` handler gets `return 0;` (or `return 0;` in place of each bare `return;`) so it fits the
  Respect `Func<CommandContext, int>` handler overload. A lambda parameter named like an existing
  body identifier is renamed to avoid collisions.
- The final `root.Parse(args).Invoke()` becomes `return await app.RunAsync(args);` (or
  `await app.RunAsync(args);` when the invocation was an expression statement), which requires a
  top-level async entry point and `args` as the top-level argument variable.
- The generated application is named `"app"` and exposes one command with id `"app.run"` and name
  `"run"`, because Respect models the executable as a dispatcher rather than a root action. The
  invocation therefore changes from `tool --name x` to `tool run --name x`; this is the deliberate
  single-action-command difference described in the
  [compatibility guide](system-command-line-compatibility.md#deliberate-differences). Rename the
  generated command id/name as needed for your CLI.
- File-header comments, comments on removed and preserved usings, comments on top-level statements
  outside the handler, and comments inside handler statements are preserved when the file is
  reconstructed.

The fixed file compiles against `Respect.CommandLine` and its abstractions; the test suite compiles
fixed output at runtime. If the file does not match the shape exactly, no conversion fix is offered
and the diagnostics remain available for manual migration or `respect-migrate` mapping.

### Diagnostic-only rules

`RCLM001`–`RCLM013` and `RCLM015`–`RCLM024` have no automatic code fix other than the whole-file
conversion above when the file matches the supported program shape. In particular, these require
design decisions and are intentionally left diagnostic-only:

- `RootCommand`/`Command` trees and `AddCommand`/`AddOption`/`AddArgument`/`SetAction` outside the
  simple program shape: command identifiers, subcommands, and handler signatures are design choices.
- `GetValue`/`GetRequiredValue`, validators, completions, aliases, allowed values, arity, recursive,
  and unmatched-token properties on arbitrary command trees: mapping depends on declared descriptors
  and host validation.
- Directives, `ResponseFileTokenReplacer`, `ParserConfiguration`/`CommandLineBuilder`, and
  `InvocationConfiguration`/`InvocationContext`: Respect deliberately has no directive execution,
  arbitrary token replacer hook, middleware builder pipeline, or invocation context type. See the
  compatibility guide for host-level replacements.

## Limitations

- Detection requires a C# compilation and resolved System.CommandLine symbols (except the using
  directive text check). Unresolved or commented code is not reported. Visual Basic and F# are not
  supported.
- The analyzer does not scan string literals for directive tokens (`[parse]`, `[suggest]`,
  `[diagram]`, `[env:...]`), does not inspect `#if` branches outside the active parse, and does not
  analyze generated code. `respect-migrate scan` does report directive literals in text.
- Semantic detection recognizes symbols under `System.CommandLine` and child namespaces from
  whichever System.CommandLine 2.x/3.x assembly the compilation references. Constructs not present
  in the referenced assembly cannot be resolved and are therefore not reported.
- The supported program conversion is intentionally strict and single-file/top-level-only. It does
  not convert namespaces, classes, subcommands, option/argument default values, validators,
  completion sources, custom parsers, directives, async handlers, `SetHandler`, or `CommandLineBuilder`
  pipelines. String-literal `GetValue`/`GetRequiredValue` keys must resolve to a declared primary
  name, alias, or short name; unknown or ambiguous literals make the file unsupported so no lookup
  that could not bind is emitted. The converter refuses rather than emitting placeholders or
  uncompilable code.
- The SplitCommandLine fix returns `string[]` via `Enumerable.ToArray<string>`; projects targeting
  frameworks without `System.Linq` still compile fixed code because `global::System.Linq` is the BCL
  namespace, but callers that relied on streaming a huge input should review the 4 MiB tokenizer
  limit. `Split` throws `FormatException` for malformed input; use `Tokenize` if diagnostics are
  needed.
- The code fixes require `Respect.CommandLine` to be referenced. The analyzer package does not add
  it transitively and has no runtime dependency on Respect core.
- There is no code fix for package/reference changes, project file cleanup, or deleting usings that
  are still needed by unmigrated code.

## Relationship to `respect-migrate scan`

`respect-migrate` (`Respect.CommandLine.Migration`) and this analyzer answer different questions:

| | `respect-migrate scan` | `Respect.CommandLine.Analyzers` |
|---|---|---|
| Where it runs | CLI, globally or local tool | Roslyn IDE/build host |
| Input | Directories or `.cs` files | A C# compilation with references |
| Analysis | Syntactic/name-based scanner, no compilation or restore | Semantic symbols, aliases, qualified names, real overload resolution |
| Rule IDs | `SCL001`–`SCL025` | `RCLM001`–`RCLM024` |
| Output | Text/JSON/Markdown report; optional `--fail-on` CI gate | Diagnostics with locations; IDE code fixes |
| Scope | Whole repository inventory, including directive literals and files with System.CommandLine evidence | Active compilation and generated-code-excluded source; IDE fixes for two supported patterns |
| Mutates files | Never | Only when a user applies a code fix |

The rule sets overlap but are not one-to-one: the scanner covers `SCL001`–`SCL025` with text-based
heuristics and directive literals; the analyzer combines several closely related constructs under
one RCLM rule where the message and Respect direction are the same, and reports only symbols that
resolve to System.CommandLine. Recommended workflow:

1. Run `respect-migrate scan . --format markdown --output migration-report.md` for a repository-wide
   inventory and issue list.
2. Add `Respect.CommandLine.Analyzers` to projects being migrated and address diagnostics in the
   IDE/build.
3. Apply the SplitCommandLine fix and, for matching minimal top-level programs, the supported
   program conversion; review the generated `app.run` naming and option/argument mapping.
4. Migrate the remaining diagnostics by hand using the rule table, compatibility guide, and
   scanner report.

The analyzer does not replace the scanner's `--fail-on` policy and `respect-migrate` does not load
the analyzer. Neither diagnostics family shares IDs with the other: `RCL*` codes are runtime and
CLI diagnostics from Respect.CommandLine itself, `SCL*` codes belong to the scanner, and `RCLM*`
codes belong to this analyzer.
