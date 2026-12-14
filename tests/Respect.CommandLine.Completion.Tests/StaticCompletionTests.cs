using System.Collections.Immutable;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers adding shell completion to a closed static application before it is sealed.
/// </summary>
public sealed class StaticCompletionTests
{
    [Fact]
    public async Task AddCompletionSealsTheStandardCommandsIntoTheStaticTree()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var app = StaticCommandLineApplication.Create("app", "1.0.0")
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Command("host.account", account => account
                .Summary("Manage accounts.")
                .Subcommand("host.account.add", "add", add => add.Summary("Add an account.")))
            .AddCompletion()
            .Build();

        Assert.True(app.Catalog.TryGetRoot("completion", out _));

        var scriptExit = await app.RunAsync(["completion", "bash"], Token);
        Assert.Equal(0, scriptExit);
        Assert.Contains("app", stdout.ToString(), StringComparison.Ordinal);

        stdout.GetStringBuilder().Clear();
        var completeExit = await app.RunAsync(["completion", "complete", "--", "app account "], Token);
        Assert.Equal(0, completeExit);
        var offered = CompletionProtocol.Read(stdout.ToString()).Items;
        Assert.Contains(offered, item => item.Value == "add");
    }

    [Fact]
    public async Task StaticCompletionHonorsMaxItemsAndProviders()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var app = StaticCommandLineApplication.Create("app", "1.0.0")
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Command("host.build", build => build
                .Option("branch", option => option.Takes(ValueTypeRef.String).CompletesWith("branches")))
            .AddCompletion([new BranchesProvider()], maxItems: 2)
            .Build();

        var exit = await app.RunAsync(["completion", "complete", "--", "app build --branch "], Token);

        Assert.Equal(0, exit);
        Assert.Equal(2, CompletionProtocol.Read(stdout.ToString()).Items.Length);
    }

    [Fact]
    public void StaticCompletionRefusesANameNoShellCouldQuote()
    {
        var builder = StaticCommandLineApplication.Create("app; rm -rf /");

        Assert.Throws<InvalidOperationException>(() => builder.AddCompletion());
    }

    [Fact]
    public async Task RebuildingAChangedStaticBuilderKeepsEachCompletionTreeIndependent()
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var builder = StaticCommandLineApplication.Create("app", "1.0.0")
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Command("host.one", context => 0)
            .AddCompletion();

        var first = builder.Build();
        builder.Command("host.two", context => 0);
        var second = builder.Build();

        var firstItems = await CompleteAsync(first, stdout);
        Assert.Equal(["one"], firstItems.Where(item => item is "one" or "two"));

        var secondItems = await CompleteAsync(second, stdout);
        Assert.Equal(["one", "two"], secondItems.Where(item => item is "one" or "two"));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<string[]> CompleteAsync(StaticCommandLineApplication app, StringWriter stdout)
    {
        stdout.GetStringBuilder().Clear();
        var exit = await app.RunAsync(["completion", "complete", "--", "app "], Token);
        Assert.Equal(0, exit);
        return [.. CompletionProtocol.Read(stdout.ToString()).Items.Select(item => item.Value)];
    }

    private sealed class BranchesProvider : ICompletionProvider
    {
        private static readonly ImmutableArray<CompletionItem> Items =
        [
            CompletionItem.For("main"),
            CompletionItem.For("release"),
            CompletionItem.For("nightly"),
        ];

        public string Name => "branches";

        public ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
            CompletionContext context,
            CancellationToken cancellationToken)
            => ValueTask.FromResult(Items);
    }
}
