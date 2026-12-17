using System.Collections.Immutable;
using Xunit;

namespace Respect.CommandLine.Completion.Tests;

public sealed class CommandCatalogSnapshotCompletionTests
{
    [Fact]
    public async Task CompletionFromCatalogSnapshotMatchesTheLiveCatalog()
    {
        var registry = new CommandRegistry();
        registry.Register(
        [
            CommandBuilder.Create("app.account", "account")
                .Summary("Manage accounts.")
                .Alias("acct")
                .Subcommand("app.account.add", "add", add => add.Summary("Add an account."))
                .Subcommand("app.account.list", "list", list => list
                    .Summary("List accounts.")
                    .Deprecated("Use account add instead."))
                .ToContribution("host"),
            CommandBuilder.Create("app.build", "build")
                .Summary("Compile a project.")
                .Alias("b")
                .Option("format", option => option
                    .Short('f')
                    .Takes(ValueTypeRef.String)
                    .AllowedValues("json", "text")
                    .Summary("Output format."))
                .Option("output", option => option
                    .Short('o')
                    .Takes(ValueTypeRef.Path)
                    .Summary("Output path."))
                .Option("mode", option => option
                    .Takes(ValueTypeRef.String)
                    .AllowedValues("fast", "slow")
                    .Summary("Build mode."))
                .Option("branch", option => option
                    .Takes(ValueTypeRef.String)
                    .CompletesWith("branches")
                    .Summary("Branch to build."))
                .Option("cache", option => option
                    .Negatable()
                    .Summary("Enable cache."))
                .Argument("target", argument => argument
                    .Optional()
                    .AllowedValues("wasm", "native")
                    .Summary("Build target."))
                .ToContribution("host"),
            CommandBuilder.Create("app.hidden", "hidden")
                .Summary("Hidden command.")
                .Hidden()
                .ToContribution("host"),
        ]);

        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "app",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = TextWriter.Null,
            StandardError = TextWriter.Null,
            HandleConsoleCancellation = false,
            Parser = ParserOptions.Default with
            {
                AllowAbbreviations = false,
                StrictRepeats = true,
                GlobalOptions =
                [
                    new OptionDescriptor
                    {
                        Name = "profile",
                        ValueType = ValueTypeRef.String,
                        Arity = Arity.ExactlyOne,
                    },
                ],
            },
        });

        var catalog = await app.Registry.GetCatalogAsync(TestContext.Current.CancellationToken);
        var captured = CommandCatalogSnapshot.Capture(app, catalog);
        var restored = CommandCatalogSnapshot.Deserialize(captured.Serialize());

        Assert.False(restored.Parser.AllowAbbreviations);
        Assert.True(restored.Parser.StrictRepeats);
        Assert.Contains(restored.Parser.GlobalOptions, option => option.Name == "profile");
        Assert.Contains(restored.Parser.GlobalOptions, option => option.Name == "help");

        foreach (var line in new[]
        {
            "app ",
            "app ac",
            "app acct ",
            "app b ",
            "app build ",
            "app build --",
            "app build --format=",
            "app build --format j",
            "app build -",
            "app build --output ",
            "app build --mode ",
            "app build --no-",
            "app build --branch r",
            "app build wasm ",
            "app --",
            "app hid",
            "app missing ",
        })
        {
            var liveRequest = CompletionRequest.ForLine(catalog, line) with { Parser = app.EffectiveParser };
            var snapshotRequest = CompletionRequest.ForLine(restored.Catalog, line) with { Parser = restored.Parser };
            var live = CompletionEngine.Complete(liveRequest);
            var snapshot = CompletionEngine.Complete(snapshotRequest);

            Assert.Equal(CompletionProtocol.Write(live), CompletionProtocol.Write(snapshot));
            Assert.Equal(live.CommandPath.ToArray(), snapshot.CommandPath.ToArray());
            Assert.Equal(live.InsertionPrefix, snapshot.InsertionPrefix);
            Assert.Equal(live.PendingPrefix, snapshot.PendingPrefix);
            Assert.Equal(live.PendingProvider?.Provider, snapshot.PendingProvider?.Provider);
            Assert.Equal(live.PendingProvider?.Word, snapshot.PendingProvider?.Word);
        }
    }
}
