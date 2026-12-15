using Xunit;

namespace Respect.CommandLine.Completion.Tests;

public sealed class CompletionRecursiveTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("respect-completion-recursive-");
    private string Cache => Path.Combine(_directory.FullName, "snapshot.json");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RecursiveOptionsCompleteOnDescendantsBothLiveAndFromASnapshot()
    {
        using var stdout = new StringWriter();
        var registry = new CommandRegistry();
        registry.Register(
        [
            CommandBuilder.Create("acme.repo", "repo")
                .Option("trace", option => option.Short('t').Recursive().Summary("Trace work."))
                .Subcommand("acme.repo.sync", "sync", sync => sync
                    .Option("push", option => option.Short('p')))
                .ToContribution("acme"),
        ]);
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            StandardOutput = stdout,
            StandardError = TextWriter.Null,
            HandleConsoleCancellation = false,
        }).AddCompletion();

        const string line = "acme repo sync --";
        Assert.Equal(ExitCodes.Success, await app.RunAsync(["completion", "complete", "--", line], Token));
        var live = stdout.ToString();

        Assert.Contains("--trace", live, StringComparison.Ordinal);

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));
        Assert.True(CompletionSnapshot.TryComplete(Cache, "acme", line, out var cached));
        Assert.Equal(live, cached);
    }

    void IDisposable.Dispose() => _directory.Delete(recursive: true);
}
