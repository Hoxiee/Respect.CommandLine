using System.Reflection;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers the closed static facade: fluent setup, sealed builds, strict validation, and the
/// absence of any command-tree mutation surface.
/// </summary>
public sealed class StaticCommandLineApplicationTests
{
    [Fact]
    public async Task TheFluentBuilderRunsACommandWithItsHandler()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var app = StaticCommandLineApplication.Create("acme", "1.2.3", "Acme developer tools.")
            .Description("Longer description.")
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Command(
                "acme.build",
                build => build
                    .Summary("Compile a project.")
                    .Option("jobs", option => option.Short('j').Takes(ValueTypeRef.Int32).Default(1))
                    .Argument("project", argument => argument.Required().OfType(ValueTypeRef.Path)),
                context =>
                {
                    context.Output.WriteLine(
                        $"Building {context.Values.GetValueOrDefault<string>("project")} with " +
                        $"{context.Values.GetValueOrDefault<int>("jobs")} jobs.");
                    context.Output.AddData("project", context.Values.GetValueOrDefault<string>("project"));
                    context.Output.AddData("jobs", context.Values.GetValueOrDefault<int>("jobs"));
                    return 0;
                })
            .Build();

        var helpExit = await app.RunAsync(["--help"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, helpExit);
        Assert.Contains("Longer description.", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("Compile a project.", stdout.ToString(), StringComparison.Ordinal);
        Assert.Equal("Acme developer tools.", app.Options.Summary);

        stdout.GetStringBuilder().Clear();
        stderr.GetStringBuilder().Clear();

        var versionExit = await app.RunAsync(["--version"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, versionExit);
        Assert.Equal("acme 1.2.3\n", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        stderr.GetStringBuilder().Clear();

        var exit = await app.RunAsync(["build", "src/App.csproj", "-j", "4"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("Building src/App.csproj with 4 jobs.\n", stdout.ToString());
        Assert.Equal(string.Empty, stderr.ToString());

        stdout.GetStringBuilder().Clear();
        stderr.GetStringBuilder().Clear();

        var jsonExit = await app.RunAsync(["build", "src/App.csproj", "-j", "4", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, jsonExit);
        Assert.Equal("Building src/App.csproj with 4 jobs.\n", stderr.ToString());
        var data = JsonNode.Parse(stdout.ToString())!["data"]!;
        Assert.Equal("src/App.csproj", data["project"]!.GetValue<string>());
        Assert.Equal(4, data["jobs"]!.GetValue<int>());
    }

    [Fact]
    public async Task InlineSubcommandsAreDispatchedThroughHandler()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var app = StaticCommandLineApplication.Create("acme")
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Command("acme.repo", repo => repo
                .Summary("Manage repositories.")
                .Subcommand("acme.repo.sync", "sync", sync => sync
                    .Option("push", option => option.Short('p'))))
            .Handler("acme.repo.sync", async (context, cancellationToken) =>
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                context.Output.WriteLine(context.Values.HasFlag("push") ? "push" : "pull");
                return context.Values.HasFlag("push") ? 7 : 0;
            })
            .Build();

        var pull = await app.RunAsync(["repo", "sync"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, pull);
        Assert.Equal("pull\n", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        var push = await app.RunAsync(["repo", "sync", "--push"], TestContext.Current.CancellationToken);
        Assert.Equal(7, push);
        Assert.Equal("push\n", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        var missing = await app.RunAsync(["repo"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.UsageError, missing);
        Assert.Contains(DiagnosticCodes.MissingSubcommand, stderr.ToString());
    }

    [Fact]
    public async Task CommandBuilderValuesUseTheDescriptorOverloads()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var fail = CommandBuilder.Create("acme.fail", "fail").Summary("Fail.").Build();

        var app = StaticCommandLineApplication.Create("acme")
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Command(
                CommandBuilder.Create("acme.greet", "greet")
                    .Argument("name", argument => argument.Required()),
                context =>
                {
                    context.Output.WriteLine($"Hello {context.Values.GetValueOrDefault<string>("name")}.");
                    return 0;
                })
            .Command(fail, new ThrowingHandler())
            .Build();

        var exit = await app.RunAsync(["greet", "Ada"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("Hello Ada.\n", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        stderr.GetStringBuilder().Clear();
        var failed = await app.RunAsync(["fail"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Failure, failed);
        Assert.Contains(DiagnosticCodes.HandlerFailed, stderr.ToString());
    }

    [Fact]
    public async Task ServicesAndConfigureReachTheHandler()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var services = new TestServices("answer");
        var app = StaticCommandLineApplication.Create("acme")
            .Configure(options => options with
            {
                Terminal = new TerminalCapabilities { Width = 100 },
                HandleConsoleCancellation = false,
            })
            .Services(services)
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Command("acme.show", new CommandHandler((context, _) =>
            {
                var value = context.Services?.GetService(typeof(string)) as string;
                context.Output.WriteLine($"{value}:{context.Output.Width}");
                return ValueTask.FromResult(CommandResult.Success);
            }))
            .Build();

        var exit = await app.RunAsync(["show"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("answer:100\n", stdout.ToString());
    }

    [Fact]
    public void BuildRejectsAnInvalidDescriptorAndCarriesDiagnostics()
    {
        var builder = StaticCommandLineApplication.Create("acme")
            .Command(new CommandDescriptor { Id = new CommandId("acme.broken"), Name = "Broken" });

        var exception = Assert.Throws<CommandRegistrationException>(() => builder.Build());

        Assert.Contains(exception.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.InvalidDescriptor);
    }

    [Fact]
    public void BuildRejectsNameConflictsAndDuplicateIdentifiers()
    {
        var conflict = StaticCommandLineApplication.Create("acme")
            .Command(Command("acme.one", "build"))
            .Command(Command("acme.two", "build"));

        var conflictException = Assert.Throws<CommandRegistrationException>(() => conflict.Build());
        Assert.Contains(conflictException.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.CommandNameConflict);

        var duplicate = StaticCommandLineApplication.Create("acme")
            .Command(Command("acme.one", "one"))
            .Command(Command("acme.one", "two"));

        var duplicateException = Assert.Throws<CommandRegistrationException>(() => duplicate.Build());
        Assert.Contains(duplicateException.Diagnostics, diagnostic => diagnostic.Code == DiagnosticCodes.DuplicateCommandId);
    }

    [Fact]
    public void BuildRejectsDuplicateHandlersAndHandlersForUnknownCommands()
    {
        var duplicate = StaticCommandLineApplication.Create("acme")
            .Command("acme.one", context => 0);

        Assert.Throws<ArgumentException>(() => duplicate.Handler(new CommandId("acme.one"), context => 0));

        var unknown = StaticCommandLineApplication.Create("acme")
            .Command("acme.one", context => 0)
            .Handler(new CommandId("acme.missing"), context => 0);

        var exception = Assert.Throws<ArgumentException>(() => unknown.Build());
        Assert.Contains("acme.missing", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangingTheBuilderAfterBuildDoesNotChangeTheBuiltApplication()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var builder = StaticCommandLineApplication.Create("acme")
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Command("acme.one", context => 0);

        var first = builder.Build();
        builder.Command("acme.two", context => 0);
        var second = builder.Build();

        Assert.Equal(1, first.Catalog.Count);
        Assert.Equal(2, second.Catalog.Count);

        var firstExit = await first.RunAsync(["two"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.UsageError, firstExit);
        Assert.Contains(DiagnosticCodes.UnknownCommand, stderr.ToString());

        stderr.GetStringBuilder().Clear();
        var secondExit = await second.RunAsync(["two"], TestContext.Current.CancellationToken);
        Assert.Equal(ExitCodes.Success, secondExit);
    }

    [Fact]
    public void TheClosedApplicationSurfaceExposesNoTreeMutationApi()
    {
        var members = typeof(StaticCommandLineApplication)
            .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Select(member => member.Name)
            .ToArray();

        Assert.DoesNotContain("Registry", members);
        Assert.DoesNotContain("Handlers", members);
        Assert.DoesNotContain("AddInvoker", members);
        Assert.DoesNotContain(members, name => name.StartsWith("Register", StringComparison.Ordinal));
        Assert.DoesNotContain(members, name => name.Contains("Provider", StringComparison.Ordinal));
        Assert.Contains("Catalog", members);
        Assert.Contains("RunAsync", members);
    }

    [Fact]
    public async Task CancellationPropagatesIntoAStaticApplicationRun()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = StaticCommandLineApplication.Create("acme")
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Command("acme.wait", async (context, cancellationToken) =>
            {
                started.SetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                return 0;
            })
            .Build();

        var run = app.RunAsync(["wait"], cancellation.Token).AsTask();
        await started.Task;
        cancellation.Cancel();

        var exit = await run;

        Assert.Equal(ExitCodes.Cancelled, exit);
        Assert.Contains(DiagnosticCodes.Cancelled, stderr.ToString());
    }

    private static CommandDescriptor Command(string id, string name)
        => CommandBuilder.Create(id, name).Build();

    private sealed class ThrowingHandler : ICommandHandler
    {
        public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
            => throw new InvalidOperationException("boom");
    }

    private sealed class CommandHandler : ICommandHandler
    {
        private readonly Func<CommandContext, CancellationToken, ValueTask<CommandResult>> _handler;

        public CommandHandler(Func<CommandContext, CancellationToken, ValueTask<CommandResult>> handler)
            => _handler = handler;

        public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
            => _handler(context, cancellationToken);
    }

    private sealed class TestServices(string value) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(string) ? value : null;
    }
}
