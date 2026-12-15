using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class CommandValidationTests
{
    [Fact]
    public async Task ValidatorSeesBoundValuesRouteRawArgumentsAndServices()
    {
        var registry = new CommandRegistry();
        registry.Register(
            CommandBuilder.Create("acme.job", "job")
                .Option("name", option => option.Takes(ValueTypeRef.String).Required())
                .ToContribution("acme"));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var services = new DictionaryServices(new Dictionary<Type, object> { [typeof(string)] = "answer" });
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Terminal = TerminalCapabilities.Plain,
            StandardOutput = stdout,
            StandardError = stderr,
            HandleConsoleCancellation = false,
            Services = services,
        });
        var handlerRan = false;
        app.Handlers.Add(new CommandId("acme.job"), _ =>
        {
            handlerRan = true;
            return 0;
        });

        CommandValidationContext? seen = null;
        var id = new CommandId("acme.job");
        app.Validators.Add(id, context => seen = context);

        var exit = await app.RunAsync(["job", "--name", "ada"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.True(handlerRan);
        Assert.NotNull(seen);
        Assert.Equal("job", seen.Descriptor.Name);
        Assert.Equal(["job"], seen.CommandPath);
        Assert.Equal(["job", "--name", "ada"], seen.RawArguments);
        Assert.Equal("ada", seen.Values.GetValue<string>("name"));
        Assert.Same(services, seen.Services);
        Assert.Equal("answer", seen.Services?.GetService(typeof(string)));
        Assert.Empty(seen.Diagnostics);
        Assert.Equal("", stderr.ToString());
    }

    [Fact]
    public async Task ValidatorErrorPreventsTheHandlerAndBecomesRcl1017()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var handlerRan = false;
        var app = StaticCommandLineApplication.Create("acme", "1.0.0")
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Command("acme.write", _ =>
            {
                handlerRan = true;
                return 0;
            })
            .Validator("acme.write", context => context.AddError("name is not allowed", "name"))
            .Build();

        var exit = await app.RunAsync(["write"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.UsageError, exit);
        Assert.False(handlerRan);
        Assert.Equal("", stdout.ToString());
        Assert.Contains(DiagnosticCodes.ValidationFailed, stderr.ToString());
        Assert.Contains("name is not allowed", stderr.ToString());
        Assert.Contains("\nUSAGE\n", stderr.ToString());
    }

    [Fact]
    public async Task ValidatorWarningAllowsTheHandlerAndReachesTheJsonEnvelope()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var handlerRan = false;
        var app = StaticCommandLineApplication.Create("acme", "1.0.0")
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Command("acme.write", context =>
            {
                handlerRan = true;
                context.Output.AddData("ran", true);
                return 0;
            })
            .Validator("acme.write", context => context.AddWarning("heads up", "target"))
            .Build();

        var exit = await app.RunAsync(["write", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.True(handlerRan);
        Assert.Equal("", stderr.ToString());
        var json = JsonNode.Parse(stdout.ToString())!.AsObject();
        Assert.Equal("Success", (string?)json["status"]);
        Assert.True((bool?)json["data"]?["ran"]);
        var diagnostic = Assert.Single(json["diagnostics"]!.AsArray());
        Assert.Equal(DiagnosticCodes.ValidationFailed, (string?)diagnostic?["code"]);
        Assert.Equal("Warning", (string?)diagnostic?["severity"]);
        Assert.Equal("heads up", (string?)diagnostic?["message"]);
        Assert.Equal("target", (string?)diagnostic?["target"]);
    }

    [Fact]
    public async Task MultipleValidatorsRunInRegistrationOrder()
    {
        var calls = new List<string>();
        var app = StaticCommandLineApplication.Create("acme")
            .StandardOutput(new StringWriter())
            .StandardError(new StringWriter())
            .Command("acme.write", _ => 0)
            .Validator("acme.write", _ => calls.Add("first"))
            .Validator("acme.write", async (context, cancellationToken) =>
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                calls.Add("second");
            })
            .Validator(new CommandId("acme.write"), new RecordingValidator(calls, "third"))
            .Build();

        var exit = await app.RunAsync(["write"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(["first", "second", "third"], calls);
    }

    [Fact]
    public async Task AThrowingValidatorBecomesRcl3002AndSkipsTheHandler()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var handlerRan = false;
        var app = StaticCommandLineApplication.Create("acme")
            .StandardOutput(stdout)
            .StandardError(stderr)
            .Command("acme.write", _ =>
            {
                handlerRan = true;
                return 0;
            })
            .Validator("acme.write", _ => throw new InvalidOperationException("validator boom"))
            .Build();

        var exit = await app.RunAsync(["write"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Failure, exit);
        Assert.False(handlerRan);
        Assert.Equal("", stdout.ToString());
        Assert.Contains(DiagnosticCodes.HandlerFailed, stderr.ToString());
        Assert.Contains("validator boom", stderr.ToString());
        Assert.Contains("Validating 'write'", stderr.ToString());
    }

    [Fact]
    public async Task AValidatorExceptionIsRethrownWhenTheHostAsks()
    {
        var app = StaticCommandLineApplication.Create("acme")
            .Configure(options => options with
            {
                Terminal = TerminalCapabilities.Plain,
                StandardOutput = new StringWriter(),
                StandardError = new StringWriter(),
                HandleConsoleCancellation = false,
                RethrowHandlerExceptions = true,
            })
            .Command("acme.write", _ => 0)
            .Validator("acme.write", _ => throw new InvalidOperationException("validator boom"))
            .Build();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await app.RunAsync(["write"], TestContext.Current.CancellationToken));

        Assert.Equal("validator boom", exception.Message);
    }

    [Fact]
    public void ValidatorsForUnknownCommandsAreRejectedAtBuild()
    {
        var builder = StaticCommandLineApplication.Create("acme")
            .Command("acme.write", _ => 0)
            .Validator("acme.missing", _ => { });

        var exception = Assert.Throws<ArgumentException>(() => builder.Build());

        Assert.Contains("acme.missing", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RegistryListsRemovesAndRejectsNullValidators()
    {
        var registry = new CommandValidatorRegistry();
        var id = new CommandId("acme.write");

        Assert.Empty(registry.Ids);
        Assert.Throws<ArgumentNullException>(() => registry.Add(id, (ICommandValidator)null!));
        Assert.Throws<ArgumentNullException>(() => registry.Add(id, (Action<CommandValidationContext>)null!));

        registry.Add(id, _ => { });
        registry.Add(id, _ => { });

        Assert.Equal([id], registry.Ids);
        Assert.True(registry.Remove(id));
        Assert.False(registry.Remove(id));
        Assert.Empty(registry.Ids);
    }

    [Fact]
    public void ValidationContextRejectsBlankMessagesAndNullDiagnostics()
    {
        var context = new CommandValidationContext
        {
            Descriptor = CommandBuilder.Create("acme.write", "write").Build(),
            Values = new EmptyValues(),
        };

        Assert.Throws<ArgumentNullException>(() => context.AddError(null!));
        Assert.Throws<ArgumentException>(() => context.AddError("  "));
        Assert.Throws<ArgumentNullException>(() => context.AddWarning(null!));
        Assert.Throws<ArgumentException>(() => context.AddWarning(""));
        Assert.Throws<ArgumentNullException>(() => context.AddDiagnostic(null!));
        Assert.False(context.HasErrors);
    }

    private sealed class RecordingValidator(List<string> calls, string name) : ICommandValidator
    {
        public ValueTask ValidateAsync(CommandValidationContext context, CancellationToken cancellationToken)
        {
            calls.Add(name);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DictionaryServices(Dictionary<Type, object> services) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => services.TryGetValue(serviceType, out var service) ? service : null;
    }

    private sealed class EmptyValues : IParsedValues
    {
        public IReadOnlyList<string> Names => [];

        public IReadOnlyList<string> UnparsedTokens => [];

        public bool WasSpecified(string name) => false;

        public ValueSource GetSource(string name) => ValueSource.None;

        public int GetOccurrenceCount(string name) => 0;

        public bool TryGetRawValue(string name, out object? value)
        {
            value = null;
            return false;
        }

        public IReadOnlyList<object?> GetRawValues(string name) => [];
    }
}
