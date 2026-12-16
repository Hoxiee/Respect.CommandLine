using Microsoft.CodeAnalysis;
using Xunit;
using RoslynDiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

namespace Respect.CommandLine.Analyzers.Tests;

public sealed class AnalyzerTests
{
    public static IEnumerable<object[]> RuleCases => new object[][]
    {
        new object[]
        {
            "RCLM001",
            """
            using System.CommandLine;
            class C { }
            """
        },
        new object[]
        {
            "RCLM002",
            """
            using System.CommandLine;
            class C { void M() { var root = new RootCommand("demo"); } }
            """
        },
        new object[]
        {
            "RCLM003",
            """
            using System.CommandLine;
            class C { void M() { var command = new Command("run", "Run."); } }
            """
        },
        new object[]
        {
            "RCLM004",
            """
            using System.CommandLine;
            class C { void M() { var option = new Option<string>("--name"); } }
            """
        },
        new object[]
        {
            "RCLM005",
            """
            using System.CommandLine;
            class C { void M() { var argument = new Argument<string>("path"); } }
            """
        },
        new object[]
        {
            "RCLM006",
            """
            using System.CommandLine;
            class C
            {
                void M()
                {
                    var command = new Command("run");
                    command.SetAction(_ => 0);
                    command.SetHandler(_ => { });
                }
            }
            """
        },
        new object[]
        {
            "RCLM007",
            """
            using System.CommandLine;
            class C
            {
                void M()
                {
                    var command = new Command("run");
                    var option = new Option<string>("--name");
                    var argument = new Argument<string>("path");
                    command.AddOption(option);
                    command.AddArgument(argument);
                }
            }
            """
        },
        new object[]
        {
            "RCLM008",
            """
            using System.CommandLine;
            class C { void M() { var command = new Command("run"); command.AddCommand(new Command("sub")); } }
            """
        },
        new object[]
        {
            "RCLM009",
            """
            using System.CommandLine;
            class C
            {
                void M()
                {
                    var command = new Command("run");
                    command.Add(new Option<string>("--name"));
                    command.Options.Add(new Option<string>("--other"));
                }
            }
            """
        },
        new object[]
        {
            "RCLM010",
            """
            using System.CommandLine;
            class C
            {
                int M(string[] args)
                {
                    var root = new RootCommand("demo");
                    var result = root.Parse(args);
                    _ = result.InvokeAsync();
                    return result.Invoke();
                }
            }
            """
        },
        new object[]
        {
            "RCLM011",
            """
            using System.CommandLine;
            class C
            {
                string M(ParseResult result, Option<string> option, Argument<string> argument)
                {
                    var first = result.GetValue(option);
                    var second = result.GetRequiredValue("name");
                    var third = result.GetValueForOption(option);
                    var fourth = result.GetValueForArgument(argument);
                    return first + second + third + fourth;
                }
            }
            """
        },
        new object[]
        {
            "RCLM012",
            """
            using System.CommandLine;
            class C { ParseResult M() => null!; }
            """
        },
        new object[]
        {
            "RCLM013",
            """
            using System.CommandLine;
            class C
            {
                void M()
                {
                    var root = new RootCommand("demo");
                    var configuration = new ParserConfiguration();
                    var builder = new CommandLineBuilder(root);
                    builder.UseHelp();
                }
            }
            """
        },
        new object[]
        {
            "RCLM014",
            """
            using System.CommandLine.Parsing;
            class C { string[] M(string line) => CommandLineParser.SplitCommandLine(line); }
            """
        },
        new object[]
        {
            "RCLM015",
            """
            using System.CommandLine;
            class C
            {
                void M()
                {
                    var command = new Command("run");
                    command.AddValidator(_ => { });
                    command.Validators.Add(new object());
                }
            }
            """
        },
        new object[]
        {
            "RCLM016",
            """
            using System.CommandLine;
            class C
            {
                void M()
                {
                    var option = new Option<string>("--name");
                    option.AddCompletions(CompletionSources.File);
                    option.CompletionSources.Add(new object());
                }
            }
            """
        },
        new object[]
        {
            "RCLM017",
            """
            using System.CommandLine;
            class C
            {
                void M()
                {
                    var option = new Option<string>("--name");
                    option.AddAlias("n");
                    option.Aliases.Add("name");
                }
            }
            """
        },
        new object[]
        {
            "RCLM018",
            """
            using System.CommandLine;
            class C
            {
                void M()
                {
                    var command = new Command("run");
                    var directive = new SuggestDirective();
                    command.Directives.Add(directive);
                }
            }
            """
        },
        new object[]
        {
            "RCLM019",
            """
            using System.CommandLine;
            class C { void M() { var option = new Option<string>("--name") { Arity = ArgumentArity.ExactlyOne }; } }
            """
        },
        new object[]
        {
            "RCLM020",
            """
            using System.CommandLine;
            class C
            {
                void M()
                {
                    var replacer = new ResponseFileTokenReplacer();
                    var configuration = new ParserConfiguration { ResponseFileTokenReplacer = replacer };
                }
            }
            """
        },
        new object[]
        {
            "RCLM021",
            """
            using System.CommandLine;
            class C { void M() { var configuration = new InvocationConfiguration(); InvocationContext? context = null; } }
            """
        },
        new object[]
        {
            "RCLM022",
            """
            using System.CommandLine;
            class C
            {
                void M()
                {
                    var option = new Option<string>("--name");
                    option.AcceptOnlyFromAmong("fast", "safe");
                    option.FromAmong("other");
                }
            }
            """
        },
        new object[]
        {
            "RCLM023",
            """
            using System.CommandLine;
            class C { void M() { var option = new Option<string>("--name") { Recursive = true }; } }
            """
        },
        new object[]
        {
            "RCLM024",
            """
            using System.CommandLine;
            class C { void M() { var command = new Command("run") { TreatUnmatchedTokensAsErrors = false }; } }
            """
        },
    };

    [Theory]
    [MemberData(nameof(RuleCases))]
    public async Task EachRuleReportsItsConstruct(string expectedId, string source)
    {
        var diagnostics = await TestHost.GetMigrationDiagnosticsAsync(source, legacyStub: true);

        var matching = diagnostics.Where(diagnostic => diagnostic.Id == expectedId).ToArray();

        Assert.NotEmpty(matching);
        Assert.All(matching, diagnostic =>
        {
            Assert.False(string.IsNullOrWhiteSpace(diagnostic.GetMessage()));
            Assert.True(diagnostic.Location.SourceSpan.Length > 0);
            Assert.True(diagnostic.Location.GetLineSpan().StartLinePosition.Line >= 0);
        });
    }

    [Fact]
    public void EverySupportedDiagnosticHasARuleCase()
    {
        var analyzer = new SystemCommandLineMigrationAnalyzer();
        var supportedIds = analyzer.SupportedDiagnostics.Select(descriptor => descriptor.Id).Order().ToArray();
        var testedIds = RuleCases.Select(row => (string)row[0]!).Order().ToArray();

        Assert.Equal(supportedIds, testedIds);
    }

    [Fact]
    public void HelpLinksPointToDocumentationOnMasterBranch()
    {
        var analyzer = new SystemCommandLineMigrationAnalyzer();

        Assert.All(analyzer.SupportedDiagnostics, descriptor =>
        {
            Assert.Equal(
                $"https://github.com/Hoxiee/Respect.CommandLine/blob/master/docs/analyzers.md#{descriptor.Id.ToLowerInvariant()}",
                descriptor.HelpLinkUri);
        });
    }

    [Fact]
    public async Task AliasesAndFullyQualifiedNamesAreDetected()
    {
        const string aliasedSource = """
            using SCL = System.CommandLine;
            using Opt = System.CommandLine.Option<string>;

            class C
            {
                void M()
                {
                    var root = new SCL.RootCommand("demo");
                    var option = new Opt("--name");
                    var command = new SCL.Command("run");
                    command.SetAction(_ => 0);
                }
            }
            """;

        var aliasedDiagnostics = await TestHost.GetMigrationDiagnosticsAsync(aliasedSource, legacyStub: true);

        Assert.Contains(aliasedDiagnostics, diagnostic => diagnostic.Id == "RCLM001");
        Assert.Contains(aliasedDiagnostics, diagnostic => diagnostic.Id == "RCLM002");
        Assert.Contains(aliasedDiagnostics, diagnostic => diagnostic.Id == "RCLM004");
        Assert.Contains(aliasedDiagnostics, diagnostic => diagnostic.Id == "RCLM006");

        const string qualifiedSource = """
            class C
            {
                void M()
                {
                    var option = new System.CommandLine.Option<string>("--name");
                    var argument = new System.CommandLine.Argument<string>("path");
                    var command = new System.CommandLine.Command("run");
                    command.SetAction(_ => 0);
                }
            }
            """;

        var qualifiedDiagnostics = await TestHost.GetMigrationDiagnosticsAsync(qualifiedSource, legacyStub: true);

        Assert.Contains(qualifiedDiagnostics, diagnostic => diagnostic.Id == "RCLM004");
        Assert.Contains(qualifiedDiagnostics, diagnostic => diagnostic.Id == "RCLM005");
        Assert.Contains(qualifiedDiagnostics, diagnostic => diagnostic.Id == "RCLM006");
        Assert.DoesNotContain(qualifiedDiagnostics, diagnostic => diagnostic.Id == "RCLM001");
    }

    [Fact]
    public async Task UnrelatedTypesAndNamespacesProduceNoDiagnostics()
    {
        const string source = """
            using MyApp.CommandLine;
            using System.Collections.Generic;

            namespace MyApp.CommandLine
            {
                public class RootCommand
                {
                    public RootCommand(string description) { }
                }

                public class Command
                {
                    public Command(string name) { }
                    public void AddOption(object option) { }
                    public void SetAction(System.Action<object> action) { }
                    public ParseResult Parse(string[] args) => new ParseResult();
                }

                public class Option<T>
                {
                    public Option(string name) { }
                    public bool Recursive { get; set; }
                }

                public class Argument<T>
                {
                    public Argument(string name) { }
                }

                public class ParseResult
                {
                    public T GetValue<T>(string name) => default!;
                    public int Invoke() => 0;
                }

                public class ParserConfiguration { }
                public class CommandLineBuilder { }
                public class ArgumentArity { public static ArgumentArity ExactlyOne => default; }
                public class ResponseFileTokenReplacer { }
                public class InvocationConfiguration { }
                public class Directive { }
            }

            namespace MyApp
            {
                class C
                {
                    void M(string[] args)
                    {
                        var root = new RootCommand("demo");
                        var option = new Option<string>("--name") { Recursive = true };
                        var argument = new Argument<string>("path");
                        var command = new Command("run");
                        command.AddOption(option);
                        command.SetAction(_ => { });
                        var result = command.Parse(args);
                        var value = result.GetValue<string>("name");
                        var code = result.Invoke();
                        var configuration = new ParserConfiguration();
                        var builder = new CommandLineBuilder();
                        var arity = ArgumentArity.ExactlyOne;
                        var replacer = new ResponseFileTokenReplacer();
                        var invocation = new InvocationConfiguration();
                        var directive = new Directive();
                        var list = new List<string>();
                        list.Add("item");
                    }
                }
            }
            """;

        var diagnostics = await TestHost.GetMigrationDiagnosticsAsync(source, includeSystemCommandLine: true);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task NamespacePrefixBoundaryAndUnrelatedCollectionAddAreNotReported()
    {
        const string source = """
            using System.CommandLineish;
            using System.Collections.Generic;

            namespace System.CommandLineish
            {
                class Marker { }
            }

            class C
            {
                void M()
                {
                    var list = new List<string>();
                    list.Add("x");
                }
            }
            """;

        Assert.Empty(TestHost.GetCompileErrors(source, includeSystemCommandLine: true));

        var diagnostics = await TestHost.GetMigrationDiagnosticsAsync(source, includeSystemCommandLine: true);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task RealSystemCommandLineAssemblyIsDetected()
    {
        const string source = """
            using System;
            using System.CommandLine;

            class C
            {
                int M(string[] args)
                {
                    var root = new RootCommand("demo");
                    var option = new Option<string>("--name", "-n") { Description = "Name" };
                    var argument = new Argument<string>("target") { Arity = ArgumentArity.ZeroOrOne };
                    var command = new Command("run");
                    command.Add(option);
                    command.Add(argument);
                    command.SetAction(parseResult =>
                    {
                        Console.WriteLine(parseResult.GetValue(option));
                        return 0;
                    });
                    root.Add(command);
                    root.Add(new System.CommandLine.Completions.SuggestDirective());
                    var parseResult = root.Parse(args);
                    return parseResult.Invoke();
                }
            }
            """;

        var compilation = TestHost.CreateCompilation(source, includeSystemCommandLine: true);
        var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == RoslynDiagnosticSeverity.Error)
            .ToArray();

        Assert.Empty(errors);

        var diagnostics = await TestHost.GetMigrationDiagnosticsAsync(source, includeSystemCommandLine: true);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "RCLM002");
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "RCLM003");
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "RCLM004");
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "RCLM005");
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "RCLM006");
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "RCLM010");
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "RCLM011");
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "RCLM018");
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "RCLM019");
        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "RCLM001");
    }
}
