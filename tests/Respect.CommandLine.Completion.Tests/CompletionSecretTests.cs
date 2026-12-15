using System.Collections.Immutable;
using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class CompletionSecretTests
{
    [Fact]
    public async Task SecretValuesAreRedactedBeforeAProviderIsAsked()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("app.login", "login")
            .Option("token", option => option
                .Short('t')
                .Takes(ValueTypeRef.String)
                .Secret())
            .Option("user", option => option
                .Takes(ValueTypeRef.String)
                .Completion(new CompletionHint { Kind = CompletionKind.Custom, Provider = "users" }))
            .ToContribution("app"));

        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
        var request = CompletionRequest.ForLine(catalog, "app login --token top-secret --user ad");

        var result = CompletionEngine.Complete(request);
        var context = Assert.IsType<CompletionContext>(result.PendingProvider);

        Assert.Equal("ad", context.Word);
        var token = Assert.Single(context.Values, value => value.IsOption && value.Name == "token");
        Assert.Equal("[REDACTED]", token.Values[0]);
        Assert.DoesNotContain("top-secret", context.Values.SelectMany(value => value.Values));
    }

    [Fact]
    public async Task SecretArgumentValuesAreRedactedInProviderContext()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("app.login", "login")
            .Argument("token", argument => argument.Secret())
            .Argument("mode", argument => argument.Required()
                .Completion(new CompletionHint { Kind = CompletionKind.Custom, Provider = "mode" }))
            .ToContribution("app"));

        var catalog = await registry.GetCatalogAsync(TestContext.Current.CancellationToken);
        var result = CompletionEngine.Complete(
            CompletionRequest.ForLine(catalog, "app login argument-secret fast"));

        var context = Assert.IsType<CompletionContext>(result.PendingProvider);
        var token = Assert.Single(context.Values, value => !value.IsOption && value.Name == "token");
        Assert.Equal("[REDACTED]", token.Values[0]);
    }
}
