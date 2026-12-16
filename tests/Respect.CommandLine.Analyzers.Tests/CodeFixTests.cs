using Microsoft.CodeAnalysis;
using Xunit;
using RoslynDiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

namespace Respect.CommandLine.Analyzers.Tests;

public sealed class CodeFixTests
{
    [Fact]
    public async Task SplitCommandLineFixProducesCompilingCode()
    {
        const string source = """
            // Copyright (c) Respect contributors.
            using System.Collections.Generic; // keep this using comment
            using System.CommandLine.Parsing;

            class C
            {
                IEnumerable<string> M(string line) =>
                    CommandLineParser.SplitCommandLine(/* keep this argument comment */ line);
            }
            """;

        Assert.Empty(TestHost.GetCompileErrors(source, includeSystemCommandLine: true));

        var fixedSource = await TestHost.ApplyCodeActionAsync(
            source,
            "RCLM014",
            "Replace SplitCommandLine");

        Assert.Contains("// Copyright (c) Respect contributors.", fixedSource, StringComparison.Ordinal);
        Assert.Contains("using System.Collections.Generic; // keep this using comment", fixedSource, StringComparison.Ordinal);
        Assert.Contains("/* keep this argument comment */", fixedSource, StringComparison.Ordinal);
        Assert.Contains("global::System.Linq.Enumerable.ToArray<string>(global::Respect.CommandLine.CommandLineTokenizer.Split(", fixedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("System.CommandLine", fixedSource, StringComparison.Ordinal);

        var errors = TestHost.GetCompileErrors(fixedSource, includeSystemCommandLine: false);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task SplitCommandLineFixKeepsUsingWhenArgumentStillReferencesSystemCommandLineType()
    {
        const string source = """
            // Copyright (c) Respect contributors.
            using System.Collections.Generic;
            using System.CommandLine;
            using System.CommandLine.Parsing;

            class C
            {
                IEnumerable<string> M() =>
                    CommandLineParser.SplitCommandLine(
                        /* keep this argument comment */ new Option<string>("--x").Name);
            }
            """;

        Assert.Empty(TestHost.GetCompileErrors(source, includeSystemCommandLine: true));

        var fixedSource = await TestHost.ApplyCodeActionAsync(
            source,
            "RCLM014",
            "Replace SplitCommandLine");

        Assert.Contains("// Copyright (c) Respect contributors.", fixedSource, StringComparison.Ordinal);
        Assert.Contains("using System.CommandLine;", fixedSource, StringComparison.Ordinal);
        Assert.Contains("/* keep this argument comment */", fixedSource, StringComparison.Ordinal);
        Assert.Contains("new Option<string>(\"--x\").Name", fixedSource, StringComparison.Ordinal);

        var errors = TestHost.GetCompileErrors(fixedSource, includeSystemCommandLine: true);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task SupportedLegacyProgramShapeConvertsAndFixedCodeCompiles()
    {
        const string source = """
            // Copyright (c) Respect contributors.
            using System.CommandLine; // old parser import
            using System; // keep System using comment

            // Build the root command.
            var root = new RootCommand("Acme tool.");
            var name = new Option<string>("--name", "-n") { Description = "Name to greet." };
            var count = new Option<int>("--count") { Required = true };
            var target = new Argument<string>("target") { Description = "Target path.", Arity = ArgumentArity.ZeroOrOne };
            var mode = new Argument<string>("mode") { Arity = ArgumentArity.ZeroOrMore };
            root.AddOption(name);
            root.AddOption(count);
            root.AddArgument(target);
            root.AddArgument(mode);
            root.SetAction(parseResult =>
            {
                // Read the bound values.
                var value = parseResult.GetValue(name);
                var number = parseResult.GetRequiredValue(count);
                var path = parseResult.GetValue(target);
                var modes = parseResult.GetValue(mode);
                Console.WriteLine($"{number}:{value}:{path}:{modes}");
                // Return the success code.
                return 0;
            });
            return root.Parse(args).Invoke();
            """;

        var legacyErrors = await GetLegacyCompileErrorsAsync(source);
        Assert.Empty(legacyErrors);

        var fixedSource = await TestHost.ApplyCodeActionAsync(
            source,
            "RCLM006",
            "Convert supported root command program",
            legacyStub: true,
            executable: true);

        Assert.Contains("using Respect.CommandLine;", fixedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("System.CommandLine", fixedSource, StringComparison.Ordinal);
        Assert.Contains("// Copyright (c) Respect contributors.", fixedSource, StringComparison.Ordinal);
        Assert.Contains("// old parser import", fixedSource, StringComparison.Ordinal);
        Assert.Contains("using System; // keep System using comment", fixedSource, StringComparison.Ordinal);
        Assert.Contains("// Build the root command.", fixedSource, StringComparison.Ordinal);
        Assert.Contains("// Read the bound values.", fixedSource, StringComparison.Ordinal);
        Assert.Contains("// Return the success code.", fixedSource, StringComparison.Ordinal);
        Assert.Contains("StaticCommandLineApplication.Create(\"app\")", fixedSource, StringComparison.Ordinal);
        Assert.Contains(".Summary(\"Acme tool.\")", fixedSource, StringComparison.Ordinal);
        Assert.Contains(".Command(\"app.run\"", fixedSource, StringComparison.Ordinal);
        Assert.Contains(".Option(\"name\", option => option.Short('n').Takes(ValueTypeRef.String).Summary(\"Name to greet.\"))", fixedSource, StringComparison.Ordinal);
        Assert.Contains(".Option(\"count\", option => option.Takes(ValueTypeRef.Int32).Required())", fixedSource, StringComparison.Ordinal);
        Assert.Contains(".Argument(\"target\", argument => argument.OfType(ValueTypeRef.String).Optional().Summary(\"Target path.\"))", fixedSource, StringComparison.Ordinal);
        Assert.Contains(".Argument(\"mode\", argument => argument.OfType(ValueTypeRef.String).Many(0))", fixedSource, StringComparison.Ordinal);
        Assert.Contains("context.Values.GetValueOrDefault<string>(\"name\")", fixedSource, StringComparison.Ordinal);
        Assert.Contains("context.Values.GetValue<int>(\"count\")", fixedSource, StringComparison.Ordinal);
        Assert.Contains("context.Values.GetValueOrDefault<string>(\"target\")", fixedSource, StringComparison.Ordinal);
        Assert.Contains("context.Values.GetValueOrDefault<string>(\"mode\")", fixedSource, StringComparison.Ordinal);
        Assert.Contains("return await app.RunAsync(args);", fixedSource, StringComparison.Ordinal);

        var errors = TestHost.GetCompileErrors(fixedSource, executable: true, includeSystemCommandLine: false);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task SupportedRealSystemCommandLineProgramConvertsAndFixedCodeCompiles()
    {
        const string source = """
            using System;
            using System.CommandLine;

            var root = new RootCommand("Demo.");
            var verbose = new Option<bool>("--verbose", "-v");
            var target = new Argument<string>("target");
            root.Add(verbose);
            root.Add(target);
            root.SetAction(parseResult =>
            {
                if (parseResult.GetValue(verbose))
                {
                    Console.WriteLine(parseResult.GetValue(target));
                }

                return 0;
            });
            return root.Parse(args).Invoke();
            """;

        var originalErrors = TestHost.GetCompileErrors(source, executable: true, includeSystemCommandLine: true);
        Assert.Empty(originalErrors);

        var fixedSource = await TestHost.ApplyCodeActionAsync(
            source,
            "RCLM002",
            "Convert supported root command program",
            legacyStub: false,
            executable: true);

        Assert.Contains(".Option(\"verbose\", option => option.Short('v'))", fixedSource, StringComparison.Ordinal);
        Assert.Contains(".Argument(\"target\", argument => argument.OfType(ValueTypeRef.String))", fixedSource, StringComparison.Ordinal);
        Assert.Contains("context.Values.GetValueOrDefault<bool>(\"verbose\")", fixedSource, StringComparison.Ordinal);
        Assert.Contains("context.Values.GetValueOrDefault<string>(\"target\")", fixedSource, StringComparison.Ordinal);

        var errors = TestHost.GetCompileErrors(fixedSource, executable: true, includeSystemCommandLine: false);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task StringAndVariableLookupKeysMapToPrimaryNamesAndRunExpected()
    {
        const string source = """
            using System;
            using System.CommandLine;

            var root = new RootCommand("Alias demo.");
            var admin = new Option<bool>("--admin", "-a");
            var output = new Option<string>("--out", "--output");
            root.Add(admin);
            root.Add(output);
            root.SetAction(parseResult =>
            {
                var fromShort = parseResult.GetValue<bool>("-a");
                var fromPrimary = parseResult.GetValue<bool>("--admin");
                var fromLongAlias = parseResult.GetValue<string>("--output");
                var fromVariable = parseResult.GetValue(output);
                return fromShort
                    && fromPrimary
                    && string.Equals(fromLongAlias, "value", StringComparison.Ordinal)
                    && string.Equals(fromVariable, "value", StringComparison.Ordinal)
                    ? 0
                    : 7;
            });
            return root.Parse(args).Invoke();
            """;

        Assert.Empty(TestHost.GetCompileErrors(source, executable: true, includeSystemCommandLine: true));

        var fixedSource = await TestHost.ApplyCodeActionAsync(
            source,
            "RCLM006",
            "Convert supported root command program",
            legacyStub: false,
            executable: true);

        Assert.Contains("context.Values.GetValueOrDefault<bool>(\"admin\")", fixedSource, StringComparison.Ordinal);
        Assert.Contains("context.Values.GetValueOrDefault<string>(\"out\")", fixedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("GetValueOrDefault<bool>(\"a\")", fixedSource, StringComparison.Ordinal);
        Assert.DoesNotContain("GetValueOrDefault<string>(\"output\")", fixedSource, StringComparison.Ordinal);

        var exitCode = await TestHost.RunProgramAsync(fixedSource, ["run", "-a", "--output", "value"]);
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task UnknownStringLookupKeyRefusesProgramConversion()
    {
        const string source = """
            using System;
            using System.CommandLine;

            var root = new RootCommand("Unknown key.");
            var admin = new Option<bool>("--admin", "-a");
            root.Add(admin);
            root.SetAction(parseResult =>
            {
                Console.WriteLine(parseResult.GetValue<bool>("--missing"));
                return 0;
            });
            return root.Parse(args).Invoke();
            """;

        Assert.Empty(TestHost.GetCompileErrors(source, executable: true, includeSystemCommandLine: true));

        var actions = await TestHost.GetCodeActionsAsync(
            source,
            "RCLM006",
            legacyStub: false,
            executable: true);

        Assert.DoesNotContain(actions, action => action.Title.Contains("Convert supported root command program", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnsupportedProgramShapeIsDiagnosticOnly()
    {
        const string source = """
            using System;
            using System.CommandLine;

            var root = new RootCommand("Demo.");
            root.SetAction(parseResult =>
            {
                Console.WriteLine(parseResult.ToString());
                return 0;
            });
            return root.Parse(args).Invoke();
            """;

        var actions = await TestHost.GetCodeActionsAsync(
            source,
            "RCLM006",
            legacyStub: true,
            executable: true);

        Assert.DoesNotContain(actions, action => action.Title.Contains("Convert supported root command program", StringComparison.Ordinal));
    }

    private static Task<Microsoft.CodeAnalysis.Diagnostic[]> GetLegacyCompileErrorsAsync(string source)
    {
        var compilation = TestHost.CreateCompilation(source, legacyStub: true, executable: true, includeSystemCommandLine: false);
        return Task.FromResult(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == RoslynDiagnosticSeverity.Error)
            .ToArray());
    }
}
