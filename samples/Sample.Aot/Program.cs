// A host small enough to read in one sitting, published as a native executable so that the
// engine's AOT compatibility is a build result rather than a claim. Everything it exercises is
// on the hot path of a real application: registration, routing, parsing, help, --json, completion.
using Respect.CommandLine;

var registry = new CommandRegistry();

var echo = CommandBuilder.Create("aot.echo", "echo")
    .Summary("Write a message back.")
    .Option("upper", o => o.Short('u').Summary("Write it in upper case."))
    .Argument("message", a => a.Required().Summary("What to write."))
    .Build();

using var registration = registry.Register(new CommandContribution
{
    Descriptor = echo,
    SourceId = "aot",
});

var application = new CommandLineApplication(registry, new ApplicationOptions
{
    Name = "aot",
    Version = "0.1.0-preview.1",
    Summary = "Proof that Respect.CommandLine runs as a native executable.",
});

application.Handlers.Add(echo.Id, new EchoHandler());
application.AddCompletion();

if (args is ["--write-completion-snapshot"])
{
    if (Environment.GetEnvironmentVariable("RESPECT_SAMPLE_COMPLETION_CACHE") is not { } path)
    {
        Console.Error.WriteLine("Set RESPECT_SAMPLE_COMPLETION_CACHE to an absolute snapshot path.");
        return ExitCodes.Failure;
    }

    if (!await CompletionSnapshot.TryWriteAsync(application, path).ConfigureAwait(false))
    {
        Console.Error.WriteLine("The completion snapshot was not written; see docs/completion-cache.md.");
        return ExitCodes.Failure;
    }

    return ExitCodes.Success;
}

return await application.RunAsync(args).ConfigureAwait(false);

internal sealed class EchoHandler : ICommandHandler
{
    public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var message = context.Values.GetValueOrDefault<string>("message") ?? string.Empty;
        var text = context.Values.HasFlag("upper") ? message.ToUpperInvariant() : message;

        context.Output.WriteLine(text);
        context.Output.AddData("message", text);

        return ValueTask.FromResult(CommandResult.Success);
    }
}
