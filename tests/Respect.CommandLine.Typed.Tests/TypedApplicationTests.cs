using Respect.CommandLine;
using Xunit;

namespace Respect.CommandLine.Typed.Tests;

public sealed class TypedApplicationTests
{
    [Fact]
    public async Task GeneratedBuilderIncludesEveryTypedCommand()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var application = TestTypedHost.CreateBuilder()
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Build();

        Assert.Equal("tests", application.Options.Name);
        Assert.Equal("1.0", application.Options.Version);

        var exit = await application.RunAsync(["--help"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        var help = stdout.ToString();
        Assert.Contains("kitchen", help);
        Assert.Contains("enums", help);
        Assert.Contains("completion", help);
        Assert.Contains("nullability", help);
    }

    [Fact]
    public async Task TypedFastPathBindsSimpleArgumentsAndFlags()
    {
        var handler = new TestGeneratedHandlers();
        var accepted = TypedCommandFastPath.TryRun<FastArgs>(
            FastArgs.Descriptor,
            ["fast", "--count=7", "--loud", "abc"],
            handler,
            TestContext.Current.CancellationToken,
            out var result);

        Assert.True(accepted);
        Assert.Equal(713, await result);

        var generatedExit = await TestTypedHost.RunAsync(
            ["fast", "--count", "5", "xy"],
            TestContext.Current.CancellationToken);
        Assert.Equal(502, generatedExit);
    }

    [Fact]
    public void TypedFastPathDeclinesUnsupportedOrUncertainInvocationsBeforeHandler()
    {
        var handler = new RecordingHandler<FastArgs>((_, _) => { });
        var token = TestContext.Current.CancellationToken;

        Assert.False(TypedCommandFastPath.TryRun(
            FastArgs.Descriptor,
            ["fast", "--count=7", "--json", "abc"],
            handler,
            token,
            out _));
        Assert.False(TypedCommandFastPath.TryRun(
            FastArgs.Descriptor,
            ["fast", "--count=7", "--help", "abc"],
            handler,
            token,
            out _));
        Assert.False(TypedCommandFastPath.TryRun(
            FastArgs.Descriptor,
            ["fast", "--count=7", "@response.txt", "abc"],
            handler,
            token,
            out _));
        Assert.False(TypedCommandFastPath.TryRun(
            FastArgs.Descriptor,
            ["fast", "--count=7", "--count=8", "abc"],
            handler,
            token,
            out _));
        Assert.False(TypedCommandFastPath.TryRun(
            FastArgs.Descriptor,
            ["fast", "abc"],
            handler,
            token,
            out _));
        Assert.False(TypedCommandFastPath.TryRun(
            FastArgs.Descriptor,
            ["fast", "--count=not-an-int", "abc"],
            handler,
            token,
            out _));
        Assert.Equal(0, handler.Calls);

        var kitchenHandler = new RecordingHandler<KitchenArgs>((_, _) => { });
        Assert.False(TypedCommandFastPath.TryRun(
            KitchenArgs.Descriptor,
            ["kitchen", "target", "--mode", "fast", "--output", "out"],
            kitchenHandler,
            token,
            out _));
        Assert.Equal(0, kitchenHandler.Calls);
    }

    [Fact]
    public async Task GeneratedApplicationFastPathRoutesNamesAliasesAndQualifiedNames()
    {
        var valid = new[]
        {
            new[] { "kitchen", "target", "--mode", "fast", "--output", "out" },
            new[] { "kitchen-cmd", "target", "--mode", "fast", "--output", "out" },
            new[] { "tests:kitchen", "target", "--mode", "fast", "--output", "out" },
            new[] { "enums", "--wait", "3s" },
            new[] { "tail", "first", "--known", "value", "--unknown", "extra" },
        };

        foreach (var arguments in valid)
        {
            var exit = await TestTypedHost.RunAsync(arguments, TestContext.Current.CancellationToken);
            Assert.Equal(ExitCodes.Success, exit);
        }
    }

    [Fact]
    public async Task GeneratedApplicationFullBuildCarriesEnvelopeMetadata()
    {
        var result = await TestTypedHost.Build().ExecuteAsync(
            ["kitchen", "target", "--mode", "fast", "--output", "out"],
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Equal(ExecutionStatus.Success, result.Envelope.Status);
        Assert.Equal("kitchen", result.Envelope.Command);
        Assert.Equal("tests.kitchen", result.Envelope.CommandId?.Value);
    }

    [Fact]
    public async Task TypedCommandRunnerRegistersDeclaredConverters()
    {
        var handler = new TestGeneratedHandlers();
        var options = new ApplicationOptions
        {
            Name = "tests",
            Version = "1.0",
        };

        var exit = await TypedCommandRunner.RunAsync<EnumArgs>(
            ["enums", "--wait", "3s"],
            options,
            handler,
            TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
    }
}
