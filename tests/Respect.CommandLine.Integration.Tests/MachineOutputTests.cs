using System.Text.Json;

namespace Respect.CommandLine.Integration.Tests;

/// <summary>
/// The <c>--json</c> contract as a consumer meets it: one document on standard output, everything
/// meant for a person on standard error, and a failing run shaped like a succeeding one.
/// </summary>
/// <remarks>
/// The envelope has unit tests; these assert the promise the documentation makes about the whole
/// program, which is the part a pipeline depends on. A test that built an envelope directly could
/// not catch a handler writing prose to the wrong stream.
/// </remarks>
public sealed class MachineOutputTests
{
    [Fact]
    public async Task StandardOutputCarriesExactlyOneDocumentAndNothingElse()
    {
        using var host = TestHost.Create();

        _ = await host.RunAsync(["build", "-j", "8", "App.csproj", "--json"]);

        // Parsing the whole stream, not a prefix of it: a trailing line would still let
        // JsonDocument.Parse succeed on a reader, but not on the entire text.
        using var document = JsonDocument.Parse(host.Output);

        Assert.Equal(host.Output.TrimEnd('\n'), document.RootElement.GetRawText());
        Assert.Single(host.Output.TrimEnd('\n').Split('\n'));
    }

    [Fact]
    public async Task ProseGoesToStandardErrorSoThePipeStaysClean()
    {
        using var host = TestHost.Create();

        _ = await host.RunAsync(["build", "-j", "8", "App.csproj", "--json"]);

        Assert.Contains("jobs = 8", host.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("jobs = 8", host.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSameRunWithoutJsonPutsTheProseOnStandardOutput()
    {
        using var host = TestHost.Create();

        _ = await host.RunAsync(["build", "-j", "8", "App.csproj"]);

        Assert.Contains("jobs = 8", host.Output, StringComparison.Ordinal);
        Assert.Empty(host.Error);
    }

    [Fact]
    public async Task AHandlersDataArrivesUnderTheDataKey()
    {
        using var host = TestHost.Create();

        using var document = await host.RunJsonAsync(["build", "-j", "8", "App.csproj", "--json"]);
        var data = document.RootElement.GetProperty("data");

        Assert.Equal("build", data.GetProperty("command").GetString());
        Assert.Equal(8, data.GetProperty("values").GetProperty("jobs").GetProperty("value").GetInt32());
        Assert.Equal("CommandLine",
            data.GetProperty("values").GetProperty("jobs").GetProperty("source").GetString());
    }

    [Fact]
    public async Task EveryEnvelopeKeyIsPresentEvenWhenEmpty()
    {
        using var host = TestHost.Create();

        using var document = await host.RunJsonAsync(["repo", "new", "acme", "--json"]);
        var root = document.RootElement;

        // The reason this matters: a `jq' expression is written once against the documented shape,
        // by somebody who cannot see this run. A key that vanishes when empty breaks it.
        foreach (var key in (string[])
            ["contractVersion", "command", "commandId", "status", "exitCode", "data", "nextCommands", "diagnostics"])
        {
            Assert.True(root.TryGetProperty(key, out _), $"The envelope is missing '{key}'.");
        }

        Assert.Equal(JsonValueKind.Array, root.GetProperty("diagnostics").ValueKind);
    }

    [Fact]
    public async Task AUsageErrorIsStillOneValidDocument()
    {
        using var host = TestHost.Create();

        var exitCode = await host.RunAsync(["build", "--jobz=1", "App.csproj", "--json"]);

        Assert.Equal(ExitCodes.UsageError, exitCode);

        using var document = JsonDocument.Parse(host.Output);
        var root = document.RootElement;

        Assert.Equal("UsageError", root.GetProperty("status").GetString());
        Assert.Equal(ExitCodes.UsageError, root.GetProperty("exitCode").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("data").ValueKind);

        var diagnostic = Assert.Single(root.GetProperty("diagnostics").EnumerateArray());

        Assert.Equal("RCL1002", diagnostic.GetProperty("code").GetString());
        Assert.Equal("Error", diagnostic.GetProperty("severity").GetString());
        Assert.Equal("jobz", diagnostic.GetProperty("target").GetString());
        Assert.Equal("--jobs", diagnostic.GetProperty("suggestions")[0].GetString());
    }

    [Fact]
    public async Task AnUnknownCommandIsReportedInTheEnvelopeToo()
    {
        using var host = TestHost.Create();

        var exitCode = await host.RunAsync(["buld", "--json"]);

        Assert.Equal(ExitCodes.UsageError, exitCode);

        using var document = JsonDocument.Parse(host.Output);
        var root = document.RootElement;

        // No command resolved, so there is no identifier to report — and the key is present anyway.
        Assert.Equal(JsonValueKind.Null, root.GetProperty("commandId").ValueKind);
        Assert.Equal("RCL1001",
            root.GetProperty("diagnostics")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task NoBuiltInCommandShadowsAGlobalOption()
    {
        using var host = TestHost.Create();

        // RCL2006 fires on every run of an offending command, so it would otherwise ride along in
        // the envelope of every `--json' consumer. Asserted here because the sample doubles as the
        // worked example in the documentation.
        foreach (var arguments in (string[][])
            [["build", "App.csproj", "--json"], ["repo", "new", "acme", "--json"],
             ["repo", "sync", "--json"], ["completion", "bash", "--json"]])
        {
            host.Reset();
            _ = await host.RunAsync(arguments);

            Assert.DoesNotContain("RCL2006", host.Output, StringComparison.Ordinal);
            Assert.DoesNotContain("RCL2006", host.Error, StringComparison.Ordinal);
        }
    }
}
