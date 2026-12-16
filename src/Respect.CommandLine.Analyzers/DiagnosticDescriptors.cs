using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Respect.CommandLine.Analyzers;

internal static class DiagnosticDescriptors
{
    private const string Category = "Respect.CommandLine.Migration";

    internal static readonly DiagnosticDescriptor UsingSystemCommandLine = Create(
        DiagnosticIds.UsingSystemCommandLine,
        "System.CommandLine using directive",
        "This using directive imports System.CommandLine, which Respect.CommandLine does not provide. "
            + "Use Respect.CommandLine descriptors and builder APIs; see the RCLM diagnostics for each construct.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor RootCommand = Create(
        DiagnosticIds.RootCommand,
        "RootCommand maps to StaticCommandLineApplication.Create",
        "RootCommand is a System.CommandLine dispatch root. Respect.CommandLine creates the program with "
            + "StaticCommandLineApplication.Create(name, version) or CommandLineApplication(registry, options) "
            + "and declares named commands; a root action moves to a named command.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor Command = Create(
        DiagnosticIds.Command,
        "Command maps to CommandBuilder",
        "Command is a System.CommandLine command. Declare commands with CommandBuilder.Create(id, name), "
            + ".Subcommand(...), or CommandContribution.ParentPath using a stable CommandId.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor Option = Create(
        DiagnosticIds.Option,
        "Option<T> maps to OptionBuilder or OptionDescriptor",
        "Option<T> is a System.CommandLine option. Declare it with CommandBuilder.Option(name, o => ...) "
            + "or OptionDescriptor, using ValueTypeRef, Short, Alias, Repeatable, Recursive, Negatable, "
            + "Default, Required, and AllowedValues as needed.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor Argument = Create(
        DiagnosticIds.Argument,
        "Argument<T> maps to ArgumentBuilder or ArgumentDescriptor",
        "Argument<T> is a System.CommandLine argument. Declare it with CommandBuilder.Argument(name, a => ...) "
            + "or ArgumentDescriptor, using .OfType(...), .Required()/.Optional()/.Many(...), and bind values by name from CommandContext.Values.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor SetActionOrSetHandler = Create(
        DiagnosticIds.SetActionOrSetHandler,
        "SetAction/SetHandler maps to a Respect handler",
        "System.CommandLine handlers receive ParseResult or InvocationContext. Respect.CommandLine handlers receive "
            + "CommandContext through StaticCommandLineApplicationBuilder.Command/Handler or CommandLineApplication.Handlers.Add. "
            + "Respect's root is a dispatcher with no root action; move a RootCommand handler to a named command.",
        DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor AddOptionOrAddArgument = Create(
        DiagnosticIds.AddOptionOrAddArgument,
        "AddOption/AddArgument maps to CommandBuilder.Option/Argument",
        "Attaching an option or argument with AddOption/AddArgument maps to .Option(name, ...) or .Argument(name, ...) "
            + "while building the command descriptor, or to .Options(...)/.Arguments(...) for shared descriptors.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor AddCommand = Create(
        DiagnosticIds.AddCommand,
        "AddCommand maps to Subcommand or ParentPath",
        "Attaching a child command with AddCommand maps to CommandBuilder.Subcommand(id, name, ...) for an inline tree "
            + "or CommandContribution.ParentPath to mount under another command.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor AddOrCollectionAdd = Create(
        DiagnosticIds.AddOrCollectionAdd,
        "Add/collection Add maps to declarative builder composition",
        "Adding symbols to a command or collection maps to declarative composition: CommandBuilder.Option/Argument/Subcommand, "
            + ".Options(...)/.Arguments(...)/.Subcommands(...), or command descriptors populated before Build().",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor ParseOrInvoke = Create(
        DiagnosticIds.ParseOrInvoke,
        "Parse/Invoke maps to RunAsync",
        "System.CommandLine Parse/Invoke pipelines map to StaticCommandLineApplication.RunAsync(args) or "
            + "CommandLineApplication.RunAsync(args). Low-level ArgumentParser.Parse and CommandRouter.Route remain available for introspection.",
        DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor GetValue = Create(
        DiagnosticIds.GetValue,
        "ParseResult.GetValue maps to IParsedValues",
        "ParseResult.GetValue/GetRequiredValue/GetValueForOption/GetValueForArgument map to CommandContext.Values "
            + "using GetValue<T>(\"name\"), TryGetValue, GetValueOrDefault<T>, or GetValues<T>; keys are bare declared names without dashes.",
        DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor ParseResultType = Create(
        DiagnosticIds.ParseResultType,
        "ParseResult type maps to CommandContext.Values",
        "ParseResult is a System.CommandLine result type. Respect handlers receive CommandContext; read bound values from "
            + "context.Values (IParsedValues) and diagnostics from the run result instead of passing ParseResult around.",
        DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor ParserConfigurationOrBuilder = Create(
        DiagnosticIds.ParserConfigurationOrBuilder,
        "ParserConfiguration/CommandLineBuilder maps to ApplicationOptions and ParserOptions",
        "ParserConfiguration and CommandLineBuilder configure System.CommandLine middleware. Respect.CommandLine reads "
            + "ApplicationOptions.Parser (ParserOptions), ApplicationOptions.ResponseFiles, and built-in standard options/help; "
            + "there is no middleware builder pipeline.",
        DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor SplitCommandLine = Create(
        DiagnosticIds.SplitCommandLine,
        "SplitCommandLine maps to CommandLineTokenizer",
        "CommandLineParser.SplitCommandLine maps to CommandLineTokenizer.Tokenize or Split (or RunAsync(string)). "
            + "The Respect tokenizer is bounded and never evaluates variables, globs, backticks, or shell operators.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor Validator = Create(
        DiagnosticIds.Validator,
        "Validators map to ICommandValidator or declarative checks",
        "System.CommandLine per-symbol validators map to a host ICommandValidator registered on the builder or "
            + "CommandValidatorRegistry, or to declarative AllowedValues/ConflictsWith/DependsOn/arity checks; descriptors stay data.",
        DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor Completion = Create(
        DiagnosticIds.Completion,
        "Completion sources map to CompletionHint and the Completion package",
        "System.CommandLine completion sources map to CompletionHint, .CompletesFiles()/.CompletesDirectories()/.CompletesWith(provider), "
            + "and the optional Respect.CommandLine.Completion package (AddCompletion) or a host completion provider.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor Alias = Create(
        DiagnosticIds.Alias,
        "Aliases map to Alias or Short",
        "Adding option/command aliases maps to .Short('x') for single-character short names and .Alias(...) for additional long names.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor Directive = Create(
        DiagnosticIds.Directive,
        "Directives are not supported by Respect.CommandLine",
        "System.CommandLine directives execute command-line tokens as directives, which Respect.CommandLine never does. "
            + "Use --help --json for introspection, the Respect.CommandLine.Completion package for completion, and host configuration for environment overrides.",
        DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor Arity = Create(
        DiagnosticIds.Arity,
        "ArgumentArity/Arity maps to Respect arity",
        "ArgumentArity and symbol Arity map to Arity, .WithArity(...), .Optional()/.Many(...), or .Takes/.TakesOptional/.TakesMany; "
            + "Respect parses POSIX/GNU grammar only.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor ResponseFileTokenReplacer = Create(
        DiagnosticIds.ResponseFileTokenReplacer,
        "ResponseFileTokenReplacer maps to ResponseFileExpander",
        "Arbitrary response-file token replacers are not part of Respect.CommandLine. Use ResponseFileExpander and "
            + "ApplicationOptions.ResponseFiles for bounded @file expansion, or preprocess tokens in the host before RunAsync.",
        DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor InvocationConfigurationOrContext = Create(
        DiagnosticIds.InvocationConfigurationOrContext,
        "InvocationConfiguration/InvocationContext maps to ApplicationOptions and CommandContext",
        "Invocation configuration and middleware context map to ApplicationOptions, CommandContext, captured CancellationToken, "
            + "and the CommandExecutionResult returned by ExecuteAsync; there is no invocation middleware pipeline.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor AllowedValues = Create(
        DiagnosticIds.AllowedValues,
        "AcceptOnlyFromAmong/FromAmong maps to AllowedValues",
        "Restricting an option or argument to a closed set maps to .AllowedValues(\"value\", ...) on the Respect descriptor; "
            + "matching is case-insensitive and binds the declared spelling.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor Recursive = Create(
        DiagnosticIds.Recursive,
        "Recursive maps to OptionBuilder.Recursive",
        "Option.Recursive maps to OptionBuilder.Recursive() or OptionDescriptor.Recursive; descendant commands inherit the option.",
        DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor TreatUnmatchedTokensAsErrors = Create(
        DiagnosticIds.TreatUnmatchedTokensAsErrors,
        "TreatUnmatchedTokensAsErrors maps to AllowUnmatchedTokens",
        "Setting TreatUnmatchedTokensAsErrors to false maps to CommandBuilder.AllowUnmatchedTokens(); unknown options and excess operands "
            + "join context.Values.UnparsedTokens in source order.",
        DiagnosticSeverity.Info);

    internal static readonly ImmutableArray<DiagnosticDescriptor> All =
    [
        UsingSystemCommandLine,
        RootCommand,
        Command,
        Option,
        Argument,
        SetActionOrSetHandler,
        AddOptionOrAddArgument,
        AddCommand,
        AddOrCollectionAdd,
        ParseOrInvoke,
        GetValue,
        ParseResultType,
        ParserConfigurationOrBuilder,
        SplitCommandLine,
        Validator,
        Completion,
        Alias,
        Directive,
        Arity,
        ResponseFileTokenReplacer,
        InvocationConfigurationOrContext,
        AllowedValues,
        Recursive,
        TreatUnmatchedTokensAsErrors,
    ];

    private static DiagnosticDescriptor Create(
        string id,
        string title,
        string message,
        DiagnosticSeverity severity)
        => new(
            id,
            title,
            message,
            Category,
            severity,
            isEnabledByDefault: true,
            helpLinkUri: $"https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/analyzers.md#{id.ToLowerInvariant()}");
}
