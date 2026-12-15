using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Respect.CommandLine.Typed.Generators;
using Xunit;
using RoslynDiagnostic = Microsoft.CodeAnalysis.Diagnostic;
using RoslynDiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

namespace Respect.CommandLine.Typed.Tests;

public sealed class GeneratorTests
{
    public static TheoryData<string, string, string> InvalidBindings => new()
    {
        {
            """
            [Option("value", Negatable = true)]
            public string Value { get; set; } = string.Empty;
            """,
            "RCLT002",
            "cannot declare Negatable"
        },
        {
            """
            [Option("value", Required = true, Default = "y")]
            public string Value { get; set; } = string.Empty;
            """,
            "RCLT002",
            "cannot be both required and declare a default"
        },
        {
            """
            [Flag("flag", AllowedValues = new[] { "a" })]
            public bool Flag { get; set; }
            """,
            "RCLT002",
            "cannot declare AllowedValues"
        },
        {
            """
            [Flag("flag", Required = true)]
            public bool Flag { get; set; }
            """,
            "RCLT002",
            "cannot be required"
        },
        {
            """
            [Option("help")]
            public string Help { get; set; } = string.Empty;
            """,
            "RCLT002",
            "reserved option name '--help'"
        },
        {
            """
            [Option("version")]
            public string Version { get; set; } = string.Empty;
            """,
            "RCLT002",
            "reserved option name '--version'"
        },
        {
            """
            [Option("value", ConflictsWith = new[] { "missing" })]
            public string Value { get; set; } = string.Empty;
            """,
            "RCLT002",
            "conflicts with 'missing'"
        },
        {
            """
            [Option("value", DependsOn = new[] { "missing" })]
            public string Value { get; set; } = string.Empty;
            """,
            "RCLT002",
            "depends on 'missing'"
        },
        {
            """
            [Option("value", ConflictsWith = new[] { "value" })]
            public string Value { get; set; } = string.Empty;
            """,
            "RCLT002",
            "lists itself in ConflictsWith"
        },
        {
            """
            [Option("mode", AllowedValues = new[] { "fast", "safe" }, Default = "slow")]
            public string Mode { get; set; } = string.Empty;
            """,
            "RCLT002",
            "not among its allowed values"
        },
        {
            """
            [Option("mode", AllowedValues = new[] { "fast", "FAST" })]
            public string Mode { get; set; } = string.Empty;
            """,
            "RCLT002",
            "more than once in AllowedValues"
        },
        {
            """
            [Argument("arg", AllowedValues = new[] { "x", "y" }, Default = "z")]
            public string Arg { get; set; } = string.Empty;
            """,
            "RCLT002",
            "not among its allowed values"
        },
        {
            """
            [Argument("arg", AllowedValues = new[] { "x", "X" })]
            public string Arg { get; set; } = string.Empty;
            """,
            "RCLT002",
            "more than once in AllowedValues"
        },
        {
            """
            [Argument("arg", MaxValues = -1)]
            public string Arg { get; set; } = string.Empty;
            """,
            "RCLT002",
            "negative MaxValues"
        },
    };

    [Theory]
    [MemberData(nameof(InvalidBindings))]
    public void InvalidBindingDeclarationsAreRejectedAtGenerationTime(
        string bindingBody,
        string expectedId,
        string expectedMessageFragment)
    {
        var source = $$"""
            using Respect.CommandLine.Typed;

            namespace GeneratorCases
            {
                [Command("test.invalid", "invalid")]
                public sealed partial class InvalidArgs
                {
            {{bindingBody}}
                }
            }
            """;

        var run = RunGenerator(source);
        var diagnostic = Assert.Single(
            run.GeneratorDiagnostics,
            item => item.Id == expectedId && item.GetMessage().Contains(expectedMessageFragment, StringComparison.Ordinal));

        Assert.Equal(RoslynDiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Empty(run.GeneratedSources);
    }

    [Fact]
    public void InvalidCompletionFilePatternIsRejectedAtGenerationTime()
    {
        const string source = """
            using Respect.CommandLine;
            using Respect.CommandLine.Typed;

            namespace GeneratorCases
            {
                [Command("test.completion", "completion")]
                public sealed partial class InvalidCompletionArgs
                {
                    [Option("file")]
                    [Completion(CompletionKind.File, FilePattern = "*.json(1)")]
                    public string File { get; set; } = string.Empty;
                }
            }
            """;

        var run = RunGenerator(source);
        var diagnostic = Assert.Single(
            run.GeneratorDiagnostics,
            item => item.Id == "RCLT005" && item.GetMessage().Contains("file pattern", StringComparison.Ordinal));

        Assert.Equal(RoslynDiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Empty(run.GeneratedSources);
    }

    [Fact]
    public void EmptyCommandExampleIsRejectedAtGenerationTime()
    {
        const string source = """
            using Respect.CommandLine.Typed;

            namespace GeneratorCases
            {
                [Command("test.examples", "examples", Examples = new[] { " " })]
                public sealed partial class InvalidExamples
                {
                }
            }
            """;

        var run = RunGenerator(source);
        var diagnostic = Assert.Single(
            run.GeneratorDiagnostics,
            item => item.Id == "RCLT001" && item.GetMessage().Contains("Examples entries cannot be empty", StringComparison.Ordinal));

        Assert.Equal(RoslynDiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Empty(run.GeneratedSources);
    }

    [Fact]
    public void ValidDescriptorReferencesThroughAliasesAreAccepted()
    {
        const string source = """
            using Respect.CommandLine.Typed;

            namespace GeneratorCases
            {
                [Command("test.valid", "valid")]
                public sealed partial class ValidArgs
                {
                    [Option("mode", Aliases = new[] { "m" }, AllowedValues = new[] { "fast", "safe" }, Default = "FAST")]
                    public string Mode { get; set; } = string.Empty;

                    [Option("value", ConflictsWith = new[] { "m" }, DependsOn = new[] { "mode" })]
                    public string Value { get; set; } = string.Empty;

                    [Flag("dry-run", Negatable = true)]
                    public bool DryRun { get; set; }

                    [Argument("target", AllowedValues = new[] { "x", "y" }, Default = "x")]
                    public string Target { get; set; } = string.Empty;
                }
            }
            """;

        var run = RunGenerator(source);
        Assert.DoesNotContain(run.GeneratorDiagnostics, item => item.Severity == RoslynDiagnosticSeverity.Error);
        var generated = Assert.Single(run.GeneratedSources);
        Assert.EndsWith(".TypedCommand.g.cs", generated.HintName, StringComparison.Ordinal);
        Assert.DoesNotContain(
            run.OutputCompilation.GetDiagnostics(TestContext.Current.CancellationToken),
            item => item.Severity == RoslynDiagnosticSeverity.Error);
    }

    [Fact]
    public void NamespaceAndNestedTypeShapesGetDistinctStableHintNames()
    {
        const string namespaceShape = """
            using Respect.CommandLine.Typed;

            namespace A.B
            {
                [Command("shape.namespace", "namespace-shape")]
                public sealed partial class C
                {
                    [Option("value")]
                    public string Value { get; set; } = string.Empty;
                }
            }
            """;

        const string nestedShape = """
            using Respect.CommandLine.Typed;

            namespace A
            {
                public partial class B
                {
                    [Command("shape.nested", "nested-shape")]
                    public sealed partial class C
                    {
                        [Option("value")]
                        public string Value { get; set; } = string.Empty;
                    }
                }
            }
            """;

        var namespaceHint = Assert.Single(RunGenerator(namespaceShape).GeneratedSources).HintName;
        var nestedHint = Assert.Single(RunGenerator(nestedShape).GeneratedSources).HintName;

        Assert.NotEqual(namespaceHint, nestedHint);
        Assert.Equal(namespaceHint, Assert.Single(RunGenerator(namespaceShape).GeneratedSources).HintName);
        Assert.Equal(nestedHint, Assert.Single(RunGenerator(nestedShape).GeneratedSources).HintName);
    }

    [Fact]
    public void UnicodeIdentifierVariantsGetDistinctHintNamesInOneCompilation()
    {
        const string source = """
            using Respect.CommandLine.Typed;

            namespace U
            {
                [Command("u.combining", "combining")]
                public sealed partial class Cafe\u0301
                {
                    [Option("value")]
                    public string Value { get; set; } = string.Empty;
                }

                [Command("u.underscore", "underscore")]
                public sealed partial class Cafe_
                {
                    [Option("value")]
                    public string Value { get; set; } = string.Empty;
                }
            }
            """;

        var run = RunGenerator(source);
        Assert.DoesNotContain(run.GeneratorDiagnostics, item => item.Severity == RoslynDiagnosticSeverity.Error);
        Assert.Equal(2, run.GeneratedSources.Length);
        Assert.Equal(2, run.GeneratedSources.Select(item => item.HintName).Distinct(StringComparer.Ordinal).Count());
        Assert.DoesNotContain(
            run.OutputCompilation.GetDiagnostics(TestContext.Current.CancellationToken),
            item => item.Severity == RoslynDiagnosticSeverity.Error);
    }

    private static GeneratorRun RunGenerator(string source)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var syntaxTree = CSharpSyntaxTree.ParseText(source, parseOptions);
        var compilation = CSharpCompilation.Create(
            "TypedGeneratorTests",
            [syntaxTree],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var driver = CSharpGeneratorDriver.Create(
            [new TypedCommandGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);

        var runDriver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var outputCompilation,
            out var generatorDiagnostics,
            TestContext.Current.CancellationToken);

        var generatedSources = runDriver.GetRunResult().Results
            .SelectMany(result => result.GeneratedSources)
            .ToImmutableArray();

        return new GeneratorRun(generatedSources, outputCompilation, generatorDiagnostics);
    }

    private static readonly Lazy<ImmutableArray<MetadataReference>> References = new(() =>
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);

        foreach (var path in ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator))
        {
            if (!string.IsNullOrEmpty(path))
            {
                paths.Add(path);
            }
        }

        paths.Add(typeof(CommandAttribute).Assembly.Location);
        paths.Add(typeof(CommandDescriptor).Assembly.Location);

        return paths
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToImmutableArray();
    });

    private sealed record GeneratorRun(
        ImmutableArray<GeneratedSourceResult> GeneratedSources,
        Compilation OutputCompilation,
        ImmutableArray<RoslynDiagnostic> GeneratorDiagnostics);
}
