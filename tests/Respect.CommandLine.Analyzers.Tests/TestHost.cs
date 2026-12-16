using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Respect.CommandLine.Analyzers.Tests;

internal static class TestHost
{
    internal const string LegacyStubSource = """
        namespace System.CommandLine
        {
            public abstract class Symbol
            {
                public string? Description { get; set; }
            }

            public abstract class Option : Symbol
            {
                public ArgumentArity Arity { get; set; }
                public bool Required { get; set; }
                public bool Recursive { get; set; }
                public System.Collections.Generic.List<string> Aliases { get; } = new();
                public System.Collections.Generic.List<object> Validators { get; } = new();
                public System.Collections.Generic.List<object> CompletionSources { get; } = new();
                public void AcceptOnlyFromAmong(params string[] values) { }
                public void FromAmong(params string[] values) { }
            }

            public class Option<T> : Option
            {
                public Option(string name, params string[] aliases) { }
            }

            public abstract class Argument : Symbol
            {
                public ArgumentArity Arity { get; set; }
                public System.Collections.Generic.List<object> Validators { get; } = new();
                public System.Collections.Generic.List<object> CompletionSources { get; } = new();
                public void AcceptOnlyFromAmong(params string[] values) { }
            }

            public class Argument<T> : Argument
            {
                public Argument(string name) { }
            }

            public struct ArgumentArity
            {
                public static ArgumentArity Zero => default;
                public static ArgumentArity ZeroOrOne => default;
                public static ArgumentArity ExactlyOne => default;
                public static ArgumentArity ZeroOrMore => default;
                public static ArgumentArity OneOrMore => default;
            }

            public class Command : Symbol
            {
                public Command(string name, string? description = null) { }
                public System.Collections.Generic.List<Option> Options { get; } = new();
                public System.Collections.Generic.List<Argument> Arguments { get; } = new();
                public System.Collections.Generic.List<Command> Subcommands { get; } = new();
                public System.Collections.Generic.List<string> Aliases { get; } = new();
                public System.Collections.Generic.List<object> Validators { get; } = new();
                public System.Collections.Generic.List<Directive> Directives { get; } = new();
                public bool TreatUnmatchedTokensAsErrors { get; set; }
                public void AddOption(Option option) { }
                public void AddArgument(Argument argument) { }
                public void AddCommand(Command command) { }
                public void Add(Option option) { }
                public void Add(Argument argument) { }
                public void Add(Command command) { }
                public void Add(Directive directive) { }
                public void SetAction(System.Action<ParseResult> action) { }
                public void SetAction(System.Func<ParseResult, int> action) { }
                public void SetHandler(System.Action<ParseResult> action) { }
                public void SetHandler(System.Func<ParseResult, int> action) { }
                public void AddValidator(System.Action<object> validator) { }
                public ParseResult Parse(string[] args) => new();
                public ParseResult Parse(System.Collections.Generic.IReadOnlyList<string> args) => new();
            }

            public class RootCommand : Command
            {
                public RootCommand() : base("root") { }
                public RootCommand(string description) : base("root", description) { }
            }

            public class ParseResult
            {
                public T GetValue<T>(Option<T> option) => default!;
                public T GetValue<T>(Argument<T> argument) => default!;
                public T GetValue<T>(string name) => default!;
                public T GetRequiredValue<T>(Option<T> option) => default!;
                public T GetRequiredValue<T>(Argument<T> argument) => default!;
                public T GetRequiredValue<T>(string name) => default!;
                public T GetValueForOption<T>(Option<T> option) => default!;
                public T GetValueForArgument<T>(Argument<T> argument) => default!;
                public int Invoke() => 0;
                public System.Threading.Tasks.Task<int> InvokeAsync() => System.Threading.Tasks.Task.FromResult(0);
            }

            public class ParserConfiguration
            {
                public bool EnablePosixBundling { get; set; }
                public ResponseFileTokenReplacer? ResponseFileTokenReplacer { get; set; }
            }

            public class ResponseFileTokenReplacer
            {
            }

            public class CommandLineBuilder
            {
                public CommandLineBuilder(Command command) { }
                public CommandLineBuilder UseHelp() => this;
                public CommandLineBuilder UseDefaults() => this;
            }

            public class InvocationConfiguration
            {
            }

            public class InvocationContext
            {
            }

            public class Directive
            {
                public Directive(string name) { }
                public string Name { get; } = string.Empty;
            }

            public class SuggestDirective : Directive
            {
                public SuggestDirective() : base("suggest") { }
            }

            public class DiagramDirective : Directive
            {
                public DiagramDirective() : base("diagram") { }
            }

            public class EnvironmentVariablesDirective : Directive
            {
                public EnvironmentVariablesDirective() : base("env") { }
            }

            public static class OptionExtensions
            {
                public static void AddCompletions(this Option option, params object[] completions) { }
                public static void AddAlias(this Option option, string alias) { }
                public static void AddAlias(this Command command, string alias) { }
                public static void AddValidator(this Command command, System.Action<object> validator) { }
            }

            public static class CompletionSources
            {
                public static object File => new object();
            }
        }

        namespace System.CommandLine.Parsing
        {
            public static class CommandLineParser
            {
                public static string[] SplitCommandLine(string commandLine) => new string[0];
            }
        }

        namespace System.CommandLine.Builder
        {
            public static class CommandLineBuilderExtensions
            {
                public static System.CommandLine.CommandLineBuilder UseHelp(
                    this System.CommandLine.CommandLineBuilder builder) => builder;
            }
        }
        """;

    private static readonly CSharpParseOptions ParseOptions =
        new(LanguageVersion.Latest);

    private static readonly ImmutableArray<MetadataReference> BaseReferences = CreateBaseReferences();

    private static readonly ImmutableArray<MetadataReference> ReferencesWithSystemCommandLine =
        BaseReferences.Add(MetadataReference.CreateFromFile(typeof(System.CommandLine.RootCommand).Assembly.Location));

    internal static CSharpCompilation CreateCompilation(
        string source,
        bool legacyStub = false,
        bool executable = false,
        bool includeSystemCommandLine = true,
        string assemblyName = "AnalyzerTests")
    {
        var trees = new List<SyntaxTree>
        {
            CSharpSyntaxTree.ParseText(source, ParseOptions, path: "Test.cs"),
        };

        if (legacyStub)
        {
            trees.Add(CSharpSyntaxTree.ParseText(LegacyStubSource, ParseOptions, path: "LegacyStub.cs"));
        }

        var references = legacyStub || !includeSystemCommandLine
            ? BaseReferences
            : ReferencesWithSystemCommandLine;

        return CSharpCompilation.Create(
            assemblyName,
            trees,
            references,
            new CSharpCompilationOptions(
                executable ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
    }

    internal static async Task<ImmutableArray<Microsoft.CodeAnalysis.Diagnostic>> GetMigrationDiagnosticsAsync(
        string source,
        bool legacyStub = false,
        bool executable = false,
        bool includeSystemCommandLine = true)
    {
        var compilation = CreateCompilation(source, legacyStub, executable, includeSystemCommandLine);
        var testTree = compilation.SyntaxTrees.First();
        var analyzerDiagnostics = await compilation
            .WithAnalyzers(
                ImmutableArray.Create<DiagnosticAnalyzer>(new SystemCommandLineMigrationAnalyzer()),
                new CompilationWithAnalyzersOptions(
                    options: new AnalyzerOptions(ImmutableArray<AdditionalText>.Empty),
                    onAnalyzerException: null,
                    concurrentAnalysis: false,
                    logAnalyzerExecutionTime: false))
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);

        return analyzerDiagnostics
            .Where(diagnostic => diagnostic.Location.SourceTree == testTree
                && diagnostic.Id.StartsWith("RCLM", StringComparison.Ordinal))
            .OrderBy(diagnostic => diagnostic.Location.SourceSpan.Start)
            .ThenBy(diagnostic => diagnostic.Id, StringComparer.Ordinal)
            .ToImmutableArray();
    }

    internal static ImmutableArray<Microsoft.CodeAnalysis.Diagnostic> GetCompileErrors(
        string source,
        bool executable = false,
        bool includeSystemCommandLine = false)
    {
        var compilation = CreateCompilation(source, legacyStub: false, executable, includeSystemCommandLine);
        return compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .ToImmutableArray();
    }

    internal static async Task<int> RunProgramAsync(string source, string[] arguments)
    {
        var compilation = CreateCompilation(
            source,
            legacyStub: false,
            executable: true,
            includeSystemCommandLine: false,
            assemblyName: "AnalyzerProgram_" + Guid.NewGuid().ToString("N"));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);

        if (!emit.Success)
        {
            var errors = string.Join(
                Environment.NewLine,
                emit.Diagnostics
                    .Where(diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
                    .Select(diagnostic => diagnostic.ToString()));
            throw new InvalidOperationException("Fixed program did not compile: " + errors);
        }

        var assembly = System.Reflection.Assembly.Load(stream.ToArray());
        var entryPoint = assembly.EntryPoint
            ?? throw new InvalidOperationException("Fixed program has no entry point.");
        var invocation = entryPoint.Invoke(
            null,
            entryPoint.GetParameters().Length == 0 ? null : new object?[] { arguments });

        if (invocation is Task<int> taskResult)
        {
            return await taskResult;
        }

        if (invocation is Task task)
        {
            await task;
            return 0;
        }

        return invocation is int exitCode ? exitCode : 0;
    }

    internal static async Task<ImmutableArray<CodeAction>> GetCodeActionsAsync(
        string source,
        string diagnosticId,
        bool legacyStub = false,
        bool executable = false)
    {
        using var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();

        var projectInfo = ProjectInfo.Create(
            projectId,
            VersionStamp.Create(),
            "CodeFixTests",
            "CodeFixTests",
            LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(
                executable ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable),
            parseOptions: ParseOptions,
            metadataReferences: legacyStub ? BaseReferences : ReferencesWithSystemCommandLine);

        var project = workspace.AddProject(projectInfo);

        if (legacyStub)
        {
            workspace.AddDocument(projectId, "LegacyStub.cs", SourceText.From(LegacyStubSource, Encoding.UTF8));
        }

        var document = workspace.AddDocument(projectId, "Test.cs", SourceText.From(source, Encoding.UTF8));
        var compilation = await document.Project.GetCompilationAsync(TestContext.Current.CancellationToken);

        if (compilation is null)
        {
            return [];
        }

        var analyzerDiagnostics = await compilation
            .WithAnalyzers(
                ImmutableArray.Create<DiagnosticAnalyzer>(new SystemCommandLineMigrationAnalyzer()),
                new CompilationWithAnalyzersOptions(
                    options: new AnalyzerOptions(ImmutableArray<AdditionalText>.Empty),
                    onAnalyzerException: null,
                    concurrentAnalysis: false,
                    logAnalyzerExecutionTime: false))
            .GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);

        var diagnostic = analyzerDiagnostics.FirstOrDefault(item => item.Id == diagnosticId);

        if (diagnostic is null)
        {
            return [];
        }

        var actions = new List<CodeAction>();
        var provider = new SystemCommandLineMigrationCodeFixProvider();
        var context = new CodeFixContext(
            document,
            diagnostic,
            (action, _) => actions.Add(action),
            TestContext.Current.CancellationToken);

        await provider.RegisterCodeFixesAsync(context);
        return [.. actions];
    }

    internal static async Task<string> ApplyCodeActionAsync(
        string source,
        string diagnosticId,
        string titleContains,
        bool legacyStub = false,
        bool executable = false)
    {
        var actions = await GetCodeActionsAsync(source, diagnosticId, legacyStub, executable);
        var action = actions.Single(item => item.Title.Contains(titleContains, StringComparison.Ordinal));
        var operations = await action.GetOperationsAsync(TestContext.Current.CancellationToken);
        var applyChanges = operations.OfType<ApplyChangesOperation>().Single();
        var document = applyChanges.ChangedSolution.Projects
            .SelectMany(project => project.Documents)
            .Single(item => item.Name == "Test.cs");
        var text = await document.GetTextAsync(TestContext.Current.CancellationToken);

        return text.ToString();
    }

    private static ImmutableArray<MetadataReference> CreateBaseReferences()
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var trustedPlatformAssemblies =
            (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty;

        foreach (var path in trustedPlatformAssemblies.Split(Path.PathSeparator))
        {
            if (!string.IsNullOrEmpty(path)
                && !string.Equals(Path.GetFileName(path), "System.CommandLine.dll", StringComparison.OrdinalIgnoreCase))
            {
                paths.Add(path);
            }
        }

        paths.Add(typeof(Respect.CommandLine.StaticCommandLineApplication).Assembly.Location);
        paths.Add(typeof(Respect.CommandLine.CommandDescriptor).Assembly.Location);

        return
        [
            .. paths
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)),
        ];
    }
}
