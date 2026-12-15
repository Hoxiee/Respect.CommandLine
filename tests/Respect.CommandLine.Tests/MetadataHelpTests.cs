using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class MetadataHelpTests
{
    [Fact]
    public async Task HelpShowsReadOnlyEffectsPayloadGroupAndRedactsSecretDefaults()
    {
        var registry = new CommandRegistry();
        registry.Register(
        [
            CommandBuilder.Create("acme.build", "build")
                .Group("build")
                .Order(1)
                .PayloadType("acme.build-result")
                .ReadOnly()
                .Effects(CommandEffect.FileRead | CommandEffect.FileWrite)
                .Option("token", option => option.Takes(ValueTypeRef.String).Secret().Default("initial-secret")
                    .Effects(CommandEffect.Network))
                .ToContribution("acme"),
            CommandBuilder.Create("acme.clean", "clean")
                .Group("maintenance")
                .Order(2)
                .Effects(CommandEffect.FileDelete)
                .ToContribution("acme"),
        ]);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
        });

        var rootExit = await app.RunAsync([], TestContext.Current.CancellationToken);
        Assert.Equal(0, rootExit);
        var rootHelp = stdout.ToString();
        Assert.Contains("build", rootHelp, StringComparison.Ordinal);
        Assert.Contains("group: build", rootHelp, StringComparison.Ordinal);
        Assert.Contains("read-only", rootHelp, StringComparison.Ordinal);
        Assert.Contains("effects: file-read, file-write", rootHelp, StringComparison.Ordinal);
        Assert.Contains("payload:", rootHelp, StringComparison.Ordinal);
        Assert.Contains("acme.build-result", rootHelp, StringComparison.Ordinal);
        Assert.True(rootHelp.IndexOf("build", StringComparison.Ordinal) < rootHelp.IndexOf("clean", StringComparison.Ordinal));

        stdout.GetStringBuilder().Clear();
        var buildExit = await app.RunAsync(["build", "--help"], TestContext.Current.CancellationToken);
        Assert.Equal(0, buildExit);
        var buildHelp = stdout.ToString();
        Assert.Contains("[secret]", buildHelp, StringComparison.Ordinal);
        Assert.Contains("[default: [REDACTED]]", buildHelp, StringComparison.Ordinal);
        Assert.Contains("[effects: network]", buildHelp, StringComparison.Ordinal);
        Assert.DoesNotContain("initial-secret", buildHelp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JsonHelpCarriesNewMetadataFields()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.build", "build")
            .Group("build")
            .Order(7)
            .PayloadType("acme.build-result")
            .ReadOnly()
            .Effects(CommandEffect.Process)
            .Option("token", option => option.Takes(ValueTypeRef.String).Secret().Effects(CommandEffect.Network))
            .Argument("input", argument => argument.Secret().Effects(CommandEffect.FileRead))
            .ToContribution("acme"));

        var stdout = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = new StringWriter(),
        });

        var exit = await app.RunAsync(["build", "--help", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        var data = JsonNode.Parse(stdout.ToString().Trim())!.AsObject()["data"]!.AsObject();
        var command = data["command"]!.AsObject();
        Assert.Equal("build", (string?)command["group"]);
        Assert.Equal(7, (int?)command["order"]);
        Assert.Equal("acme.build-result", (string?)command["payloadType"]);
        Assert.Equal("ReadOnly", (string?)command["execution"]);
        Assert.Equal("Process", (string?)command["effects"]);
        Assert.True((bool?)command["options"]![0]!["secret"]);
        Assert.Equal("Network", (string?)command["options"]![0]!["effects"]);
        Assert.True((bool?)command["arguments"]![0]!["secret"]);
        Assert.Equal("FileRead", (string?)command["arguments"]![0]!["effects"]);
    }
}
