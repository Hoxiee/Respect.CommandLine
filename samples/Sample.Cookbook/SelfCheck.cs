using System.Diagnostics;
using System.Text.Json.Nodes;
using Respect.CommandLine;
using Respect.CommandLine.Testing;

namespace Sample.Cookbook;

/// <summary>
/// The in-process self-check for the patterns that are easier to demonstrate at runtime than in a
/// static command tree: dynamic registration, plugin contracts, validation, testing, captured
/// execution, and observability.
/// </summary>
internal static class SelfCheck
{
    public static async ValueTask<CommandResult> HandleAsync(
        CommandContext context,
        CancellationToken cancellationToken)
    {
        var checks = new List<string>();
        var registry = new CommandRegistry();
        var application = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "cookbook-dynamic",
            Version = "1.0.0",
            Summary = "Runtime-composed host used by the cookbook self-check.",
        });

        var echo = CommandBuilder.Create("cookbook.dynamic.echo", "echo")
            .Summary("Echo text from a dynamically registered command.")
            .Argument("text", argument => argument.Required().Summary("Text to echo."))
            .Build();

        using var directRegistration = registry.Register(new CommandContribution
        {
            Descriptor = echo,
            SourceId = "cookbook-dynamic",
            Priority = CommandContribution.BuiltInPriority,
        });

        application.Handlers.Add(echo.Id, echoContext =>
        {
            var text = echoContext.Values.GetValueOrDefault<string>("text") ?? string.Empty;
            echoContext.Output.WriteLine(text);
            echoContext.Output.AddData("text", text);
            return 0;
        });

        using var pluginRegistration = registry.RegisterSource(new NoteCommandProvider());
        using var resolverRegistration = application.Handlers.AddResolver(new NoteCommandResolver());

        application.Validators.Add(new CommandId("cookbook.plugin.note"), validation =>
        {
            var text = validation.Values.GetValueOrDefault<string>("text") ?? string.Empty;

            if (text.Length > 80)
            {
                validation.AddError("Note text cannot exceed 80 characters.", "text");
            }
        });

        var host = new CommandTestHost(application);

        var accepted = await host.RunAsync(["note", "hello"], cancellationToken).ConfigureAwait(false);
        accepted.AssertSuccess();
        checks.Add("testing host + plugin provider accepted a note");

        var rejected = await host.RunAsync(["note", new string('x', 81)], cancellationToken).ConfigureAwait(false);
        rejected
            .AssertFailure()
            .AssertExitCode(ExitCodes.UsageError)
            .AssertDiagnostic(DiagnosticCodes.ValidationFailed);
        checks.Add("host validator rejected an oversized note with RCL1017");

        var captured = await application.ExecuteAsync(["echo", "captured"], cancellationToken).ConfigureAwait(false);
        captured.AssertSuccess();
        var capturedText = captured.Envelope.Data?["text"]?.GetValue<string>();

        if (!string.Equals(capturedText, "captured", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("ExecuteAsync did not capture the structured payload.");
        }

        checks.Add("ExecuteAsync returned the envelope and structured data without writing to the console");

        Activity? observed = null;
        using (var listener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, RespectDiagnostics.SourceName, StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (string.Equals(
                    activity.GetTagItem("respect.command.id") as string,
                    "cookbook.plugin.note",
                    StringComparison.Ordinal))
                {
                    observed = activity;
                }
            },
        })
        {
            ActivitySource.AddActivityListener(listener);
            var instrumented = await host.RunAsync(["note", "observed"], cancellationToken).ConfigureAwait(false);
            instrumented.AssertSuccess();
        }

        if (observed is null)
        {
            throw new InvalidOperationException("The command Activity was not recorded.");
        }

        checks.Add("ActivityListener observed respect.command for " + observed.GetTagItem("respect.command.id"));

        var array = new JsonArray();

        foreach (var check in checks)
        {
            array.Add(JsonValue.Create(check));
        }

        context.Output.WriteLine($"self-check passed ({checks.Count} checks)");
        context.Output.AddData("checks", array);
        return CommandResult.Success;
    }
}

/// <summary>A provider declaring one command as data, independent of the host assembly.</summary>
internal sealed class NoteCommandProvider : ICommandProvider
{
    public string SourceId => "cookbook-plugin";

    public ValueTask<IReadOnlyList<CommandContribution>> GetCommandsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<CommandContribution> commands =
        [
            new CommandContribution
            {
                SourceId = SourceId,
                Descriptor = CommandBuilder.Create("cookbook.plugin.note", "note")
                    .Summary("Write a note from a contributed command.")
                    .Argument("text", argument => argument.Required().Summary("Note text."))
                    .Build(),
            },
        ];

        return ValueTask.FromResult(commands);
    }
}

/// <summary>Resolves handlers for the plugin's command ids.</summary>
internal sealed class NoteCommandResolver : ICommandHandlerResolver
{
    public bool TryResolve(CommandId commandId, out ICommandHandler? handler)
    {
        if (string.Equals(commandId.Value, "cookbook.plugin.note", StringComparison.Ordinal))
        {
            handler = new NoteHandler();
            return true;
        }

        handler = null;
        return false;
    }

    private sealed class NoteHandler : ICommandHandler
    {
        public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var text = context.Values.GetValueOrDefault<string>("text") ?? string.Empty;
            context.Output.WriteLine("Note: " + text);
            context.Output.AddData("text", text);
            return ValueTask.FromResult(CommandResult.Success);
        }
    }
}
