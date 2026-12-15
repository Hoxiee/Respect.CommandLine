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
    public async Task JsonHelpMasksSecretDefaultsInChildAndShadowedCommands()
    {
        var registry = new CommandRegistry();
        registry.Register(
        [
            CommandBuilder.Create("acme.parent", "parent")
                .Subcommand("acme.parent.child", "child", child => child
                    .Option("token", option => option
                        .Takes(ValueTypeRef.String)
                        .Secret()
                        .Default("child-secret")))
                .ToContribution("acme"),
            CommandBuilder.Create("acme.dup", "dup")
                .Option("token", option => option
                    .Takes(ValueTypeRef.String)
                    .Secret()
                    .Default("winner-secret"))
                .ToContribution("one"),
            CommandBuilder.Create("acme.dup.two", "dup")
                .Option("token", option => option
                    .Takes(ValueTypeRef.String)
                    .Secret()
                    .Default("shadow-secret"))
                .ToContribution("two"),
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

        var rootExit = await app.RunAsync(["--help", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, rootExit);
        var rootJson = stdout.ToString();
        Assert.DoesNotContain("child-secret", rootJson, StringComparison.Ordinal);
        Assert.DoesNotContain("winner-secret", rootJson, StringComparison.Ordinal);
        Assert.DoesNotContain("shadow-secret", rootJson, StringComparison.Ordinal);
        var rootData = JsonNode.Parse(rootJson)!.AsObject()["data"]!.AsObject();
        var parent = rootData["command"]!["subcommands"]!.AsArray()
            .Select(node => node!.AsObject())
            .Single(command => (string?)command["name"] == "parent");
        var child = parent["subcommands"]!.AsArray()
            .Select(node => node!.AsObject())
            .Single(command => (string?)command["name"] == "child");
        Assert.Equal("[REDACTED]", (string?)child["options"]![0]!["defaultValue"]);
        Assert.Contains(rootData["shadowed"]!.AsArray(),
            item => (string?)item?["command"]?["options"]?[0]?["defaultValue"] == "[REDACTED]");

        stdout.GetStringBuilder().Clear();
        var childExit = await app.RunAsync(["parent", "--help", "--json"], TestContext.Current.CancellationToken);
        Assert.Equal(0, childExit);
        Assert.DoesNotContain("child-secret", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MountedContributionsPastTheDepthLimitAreDroppedAndHelpStillSerializes()
    {
        var registry = new CommandRegistry();

        for (var index = 0; index <= 34; index++)
        {
            var path = new string[index];
            for (var segment = 0; segment < index; segment++)
            {
                path[segment] = "c" + segment.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            registry.Register(new CommandContribution
            {
                SourceId = "deep",
                Descriptor = CommandBuilder.Create(
                    "deep.c" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "c" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)).Build(),
                ParentPath = System.Collections.Immutable.ImmutableArray.Create(path),
            });
        }

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
        });

        var exit = await app.RunAsync(["--help", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, stderr.ToString());
        var envelope = JsonNode.Parse(
            stdout.ToString().Trim(),
            documentOptions: new System.Text.Json.JsonDocumentOptions { MaxDepth = 256 })!.AsObject();
        Assert.Contains(envelope["diagnostics"]!.AsArray(),
            diagnostic => (string?)diagnostic?["code"] == DiagnosticCodes.InvalidDescriptor
                && ((string?)diagnostic["message"])!.Contains("more than 32 deep", StringComparison.Ordinal));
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
