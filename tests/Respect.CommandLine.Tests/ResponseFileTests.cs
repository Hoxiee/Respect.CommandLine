using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class ResponseFileTests
{
    [Fact]
    public void FileTokensAreInsertedInPlaceAndKeepTheAtArgumentIndex()
    {
        using var dir = new TempDirectory();
        var file = dir.Write("args.rsp", "--opt \"a b\"\nvalue\n");

        var expansion = ResponseFileExpander.Expand(["--flag", "@" + file, "tail"]);

        Assert.Empty(expansion.Diagnostics);
        Assert.Equal(
            ["--flag", "--opt", "a b", "value", "tail"],
            expansion.Tokens.Select(token => token.Text));
        Assert.Equal([0, 1, 1, 1, 2], expansion.Tokens.Select(token => token.Index));
    }

    [Fact]
    public void RelativePathsResolveAgainstTheConfiguredBaseDirectory()
    {
        using var dir = new TempDirectory();
        dir.Write("nested.rsp", "--flag\n");
        dir.Write("main.rsp", "@nested.rsp\n--other\n");
        var options = ResponseFileOptions.Default with { BaseDirectory = dir.Path };

        var expansion = ResponseFileExpander.Expand(["@" + dir.Path + "/main.rsp"], options);

        Assert.Empty(expansion.Diagnostics);
        Assert.Equal(["--flag", "--other"], expansion.Tokens.Select(token => token.Text));
    }

    [Fact]
    public void NestedFilesCommentsQuotesAndTheUtf8BomAreSupported()
    {
        using var dir = new TempDirectory();
        dir.Write(
            "main.rsp",
            "\uFEFF--opt C:\\temp\\file # trailing comment\n# whole-line comment\n@nested.rsp\n");
        dir.Write("nested.rsp", "--flag 'literal value'\n");
        var options = ResponseFileOptions.Default with { BaseDirectory = dir.Path };

        var expansion = ResponseFileExpander.Expand(["@" + dir.Path + "/main.rsp"], options);

        Assert.Empty(expansion.Diagnostics);
        Assert.Equal(
            ["--opt", @"C:\temp\file", "--flag", "literal value"],
            expansion.Tokens.Select(token => token.Text));
    }

    [Fact]
    public void CommentsInsideATokenAreLiteral()
    {
        using var dir = new TempDirectory();
        var file = dir.Write("args.rsp", "--opt value#not-a-comment\n");

        var expansion = ResponseFileExpander.Expand(["@" + file]);

        Assert.Empty(expansion.Diagnostics);
        Assert.Equal(["--opt", "value#not-a-comment"], expansion.Tokens.Select(token => token.Text));
    }

    [Fact]
    public void CommentsCanBeDisabled()
    {
        using var dir = new TempDirectory();
        var file = dir.Write("args.rsp", "# one\n--flag\n");
        var options = ResponseFileOptions.Default with { AllowComments = false };

        var expansion = ResponseFileExpander.Expand(["@" + file], options);

        Assert.Empty(expansion.Diagnostics);
        Assert.Equal(["#", "one", "--flag"], expansion.Tokens.Select(token => token.Text));
    }

    [Fact]
    public void TheFirstSeparatorStopsExpansionForBothArgumentsAndFileContent()
    {
        using var dir = new TempDirectory();
        var file = dir.Write("args.rsp", "--flag\n--\n@nested.rsp\n@after.rsp\n");
        dir.Write("nested.rsp", "--ignored\n");
        dir.Write("after.rsp", "--ignored\n");

        var fromFile = ResponseFileExpander.Expand(["@" + file]);
        Assert.Empty(fromFile.Diagnostics);
        Assert.Equal(
            ["--flag", "--", "@nested.rsp", "@after.rsp"],
            fromFile.Tokens.Select(token => token.Text));

        var afterSeparator = ResponseFileExpander.Expand(["--", "@" + file]);
        Assert.Empty(afterSeparator.Diagnostics);
        Assert.Equal(["--", "@" + file], afterSeparator.Tokens.Select(token => token.Text));
    }

    [Fact]
    public void ABareAtAndDisabledExpansionAreOrdinaryArguments()
    {
        var bare = ResponseFileExpander.Expand(["@", "x"]);
        Assert.Empty(bare.Diagnostics);
        Assert.Equal(["@", "x"], bare.Tokens.Select(token => token.Text));

        var disabled = ResponseFileExpander.Expand(
            ["@missing.rsp"],
            ResponseFileOptions.Default with { Enabled = false });
        Assert.Empty(disabled.Diagnostics);
        Assert.Equal(["@missing.rsp"], disabled.Tokens.Select(token => token.Text));
    }

    [Fact]
    public void MissingDirectoryInvalidUtf8AndNulFilesAreDiagnosed()
    {
        using var dir = new TempDirectory();
        var invalid = dir.Path + "/invalid.rsp";
        File.WriteAllBytes(invalid, [0x2D, 0x2D, 0xFF, 0xFE, 0x0A]);
        var nul = dir.Path + "/nul.rsp";
        File.WriteAllBytes(nul, [0x2D, 0x2D, 0x00, 0x0A]);

        var missing = Assert.Single(ResponseFileExpander.Expand(["@missing.rsp"]).Diagnostics);
        Assert.Equal(DiagnosticCodes.ResponseFileNotFound, missing.Code);
        Assert.Equal(0, missing.TokenIndex);

        var directory = Assert.Single(ResponseFileExpander.Expand(["@" + dir.Path]).Diagnostics);
        Assert.Equal(DiagnosticCodes.ResponseFileFailed, directory.Code);
        Assert.Contains("directory", directory.Message, StringComparison.Ordinal);

        var utf8 = Assert.Single(ResponseFileExpander.Expand(["@" + invalid]).Diagnostics);
        Assert.Equal(DiagnosticCodes.ResponseFileFailed, utf8.Code);
        Assert.Contains("UTF-8", utf8.Message, StringComparison.Ordinal);

        var withNul = Assert.Single(ResponseFileExpander.Expand(["@" + nul]).Diagnostics);
        Assert.Equal(DiagnosticCodes.ResponseFileFailed, withNul.Code);
        Assert.Contains("NUL", withNul.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedQuotesInAResponseFileReportTheLine()
    {
        using var dir = new TempDirectory();
        var file = dir.Write("args.rsp", "--flag\n\"unterminated\n");

        var diagnostic = Assert.Single(ResponseFileExpander.Expand(["@" + file]).Diagnostics);

        Assert.Equal(DiagnosticCodes.ResponseFileFailed, diagnostic.Code);
        Assert.Contains("line 2", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AResponseFileCycleIsStopped()
    {
        using var dir = new TempDirectory();
        var file = dir.Write("cycle.rsp", "@cycle.rsp\n--flag\n");

        var diagnostic = Assert.Single(ResponseFileExpander.Expand(
            ["@cycle.rsp"],
            ResponseFileOptions.Default with { BaseDirectory = dir.Path }).Diagnostics);

        Assert.Equal(DiagnosticCodes.ResponseFileFailed, diagnostic.Code);
        Assert.Contains("includes itself", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DepthFileSizeTotalSizeTokenAndDiagnosticLimitsAreEnforced()
    {
        using var dir = new TempDirectory();
        var nested = dir.Write("nested.rsp", "--flag\n");
        var outer = dir.Write("outer.rsp", "@" + nested + "\n");
        var deep = ResponseFileExpander.Expand(
            ["@" + outer],
            ResponseFileOptions.Default with { MaxDepth = 1 });
        Assert.Contains(deep.Diagnostics, d => d.Message.Contains("maximum nesting depth", StringComparison.Ordinal));

        var big = dir.Write("big.rsp", "--flag\n");
        var tooBig = ResponseFileExpander.Expand(
            ["@" + big],
            ResponseFileOptions.Default with { MaxFileBytes = 4 });
        Assert.Contains(tooBig.Diagnostics, d => d.Message.Contains("bytes", StringComparison.Ordinal));

        var first = dir.Write("first.rsp", "12345\n");
        var second = dir.Write("second.rsp", "67890\n");
        var tooMuch = ResponseFileExpander.Expand(
            ["@" + first, "@" + second],
            ResponseFileOptions.Default with { MaxTotalBytes = 6 });
        Assert.Contains(tooMuch.Diagnostics, d => d.Message.Contains("total limit", StringComparison.Ordinal));

        var many = dir.Write("many.rsp", "one two\n");
        var tooMany = ResponseFileExpander.Expand(
            ["@" + many, "tail"],
            ResponseFileOptions.Default with { MaxTokens = 2 });
        Assert.Equal(["one", "two"], tooMany.Tokens.Select(token => token.Text));
        Assert.Contains(tooMany.Diagnostics, d => d.Message.Contains("arguments", StringComparison.Ordinal));

        var limited = ResponseFileExpander.Expand(
            ["@missing-one.rsp", "@missing-two.rsp", "@missing-three.rsp"],
            ResponseFileOptions.Default with { MaxDiagnostics = 2 });
        Assert.Equal(2, limited.Diagnostics.Length);
    }

    [Fact]
    public void ExpansionKeepsDiagnosticsBoundedAndTextEscaped()
    {
        var expansion = ResponseFileExpander.Expand(["@\u001b[31m" + new string('x', 100) + ".rsp"]);

        var diagnostic = Assert.Single(expansion.Diagnostics);
        Assert.Contains(
            diagnostic.Code,
            new[] { DiagnosticCodes.ResponseFileNotFound, DiagnosticCodes.ResponseFileFailed });
        Assert.DoesNotContain("\u001b", diagnostic.Message, StringComparison.Ordinal);
        Assert.True(diagnostic.Message.Length < 1100);
    }

    [Fact]
    public async Task AFifoResponseFileDoesNotBlock()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "FIFOs need POSIX named pipes.");

        using var dir = new TempDirectory();
        var fifo = System.IO.Path.Combine(dir.Path, "args.rsp");

        using (var process = System.Diagnostics.Process.Start("mkfifo", fifo))
        {
            process!.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }

        var expansion = await Task.Run(() => ResponseFileExpander.Expand(["@" + fifo]))
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Empty(expansion.Diagnostics);
        Assert.Empty(expansion.Tokens);
    }

    [Fact]
    public void NullArgumentsAreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => ResponseFileExpander.Expand(null!));
    }

    [Fact]
    public async Task ApplicationExpandsResponseFilesBeforePrescanAndParsing()
    {
        using var dir = new TempDirectory();
        var file = dir.Write("args.rsp", "--json\n--message \"hello world\"\n");
        var (app, stdout, stderr, calls) = BuildApp();

        var exit = await app.RunAsync(["write", "@" + file], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(["write"], calls);
        Assert.Equal("", stderr.ToString());
        var json = JsonNode.Parse(stdout.ToString())!.AsObject();
        Assert.Equal("Success", (string?)json["status"]);
        Assert.Equal("hello world", (string?)json["data"]?["message"]);
    }

    [Fact]
    public async Task ResponseFileErrorsStopTheHandlerAndReachBothModes()
    {
        var (app, stdout, stderr, calls) = BuildApp();

        var textExit = await app.RunAsync(["write", "@missing.rsp"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.UsageError, textExit);
        Assert.Empty(calls);
        Assert.Equal("", stdout.ToString());
        Assert.Contains(DiagnosticCodes.ResponseFileNotFound, stderr.ToString());
        Assert.Contains("\nUSAGE\n", stderr.ToString());

        var (jsonApp, jsonStdout, jsonStderr, jsonCalls) = BuildApp();
        var jsonExit = await jsonApp.RunAsync(
            ["write", "--json", "@missing.rsp"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.UsageError, jsonExit);
        Assert.Empty(jsonCalls);
        Assert.Equal("", jsonStderr.ToString());
        var diagnostic = Assert.Single(JsonNode.Parse(jsonStdout.ToString())!["diagnostics"]!.AsArray());
        Assert.Equal(DiagnosticCodes.ResponseFileNotFound, (string?)diagnostic?["code"]);
        Assert.Equal(2, (int?)diagnostic?["tokenIndex"]);
    }

    [Fact]
    public async Task ResponseFileErrorsAreNotHiddenByAHelpRequest()
    {
        var (app, stdout, stderr, calls) = BuildApp();

        var exit = await app.RunAsync(["write", "--help", "@missing.rsp"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Empty(calls);
        Assert.Equal("", stdout.ToString());
        Assert.Contains(DiagnosticCodes.ResponseFileNotFound, stderr.ToString());
        Assert.Contains("\nUSAGE\n", stderr.ToString());
    }

    [Fact]
    public async Task ResponseFileCanSupplyVersionAndNoColor()
    {
        using var dir = new TempDirectory();
        var file = dir.Write("args.rsp", "--version\n");
        var (app, stdout, stderr, _) = BuildApp();

        var exit = await app.RunAsync(["@" + file], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("acme 1.0.0\n", stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task ResponseFileExpansionStopsAfterTheSeparator()
    {
        using var dir = new TempDirectory();
        var file = dir.Write("args.rsp", "--json\n");
        var (app, stdout, stderr, _) = BuildApp();

        var exit = await app.RunAsync(["echo", "--", "@" + file], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("@" + file + "\n", stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task ResponseFilesCanBeDisabled()
    {
        using var dir = new TempDirectory();
        var file = dir.Write("args.rsp", "--json\n");
        var (app, stdout, stderr, _) = BuildApp(
            ResponseFileOptions.Default with { Enabled = false });

        var exit = await app.RunAsync(["echo", "@" + file], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("@" + file + "\n", stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task StringOverloadSplitsQuotedArgumentsAndRunsTheCommand()
    {
        var (app, stdout, stderr, calls) = BuildApp();

        var exit = await app.RunAsync("echo \"hello world\" plain", TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(["echo"], calls);
        Assert.Equal("hello world|plain\n", stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task StringOverloadReportsAnUnterminatedQuoteAsRcl1018()
    {
        var (app, stdout, stderr, calls) = BuildApp();

        var exit = await app.RunAsync("echo \"unterminated", TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.Empty(calls);
        Assert.Equal("", stdout.ToString());
        Assert.Contains(DiagnosticCodes.MalformedCommandLine, stderr.ToString());
        Assert.Contains("\nUSAGE\n", stderr.ToString());
    }

    [Fact]
    public async Task StringOverloadExpandsResponseFilesToo()
    {
        using var dir = new TempDirectory();
        var file = dir.Write("args.rsp", "one \"two words\"\n");
        var (app, stdout, _, _) = BuildApp();

        var exit = await app.RunAsync("echo @" + file, TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("one|two words\n", stdout.ToString());
    }

    private static (
        CommandLineApplication App,
        StringWriter Stdout,
        StringWriter Stderr,
        List<string> Calls) BuildApp(ResponseFileOptions? responseFiles = null)
    {
        var registry = new CommandRegistry();
        registry.Register(
        [
            CommandBuilder.Create("acme.echo", "echo")
                .Argument("text", argument => argument.OfType(ValueTypeRef.String).Many(minimum: 0))
                .ToContribution("acme"),
            CommandBuilder.Create("acme.write", "write")
                .Option("message", option => option.Takes(ValueTypeRef.String).Default("unset"))
                .ToContribution("acme"),
        ]);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var calls = new List<string>();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
            ResponseFiles = responseFiles ?? ResponseFileOptions.Default,
        });

        app.Handlers.Add(new CommandId("acme.echo"), context =>
        {
            calls.Add("echo");
            context.Output.WriteLine(string.Join('|', context.Values.GetValues<string>("text")));
            return 0;
        });
        app.Handlers.Add(new CommandId("acme.write"), context =>
        {
            calls.Add("write");
            context.Output.AddData("message", context.Values.GetValueOrDefault<string>("message"));
            return 0;
        });

        return (app, stdout, stderr, calls);
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = Directory.CreateTempSubdirectory("respect-response-").FullName;
        }

        public string Path { get; }

        public string Write(string name, string content)
        {
            var full = System.IO.Path.Combine(Path, name);
            File.WriteAllText(full, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return full;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
