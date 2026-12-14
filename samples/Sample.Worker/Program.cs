using System.Text.Json.Nodes;
using Respect.CommandLine;

// The worker half of the out-of-process sample. It owns its descriptors and handlers and speaks
// the stdio protocol; it never sees the host's command line parser or output envelope.

var greet = CommandBuilder.Create("worker.greet", "greet")
    .Summary("Greet someone from a worker process.")
    .Option("loud", option => option
        .Short('l')
        .Summary("Write the greeting in upper case."))
    .Option("count", option => option
        .Short('n')
        .Takes(ValueTypeRef.Int32)
        .Default(1)
        .ValueName("N")
        .Summary("How many times to greet."))
    .Argument("name", argument => argument
        .Required()
        .Summary("Who to greet."))
    .Build();

var fail = CommandBuilder.Create("worker.fail", "fail")
    .Summary("Fail inside the worker to show exception translation.")
    .Build();

var wait = CommandBuilder.Create("worker.wait", "wait")
    .Summary("Wait for a while, honoring host cancellation.")
    .Option("ms", option => option
        .Takes(ValueTypeRef.Int32)
        .Required()
        .ValueName("MILLISECONDS")
        .Summary("How long to wait."))
    .Build();

var ask = CommandBuilder.Create("worker.ask", "ask")
    .Summary("Ask the host a question through the host channel.")
    .Argument("question", argument => argument
        .Required()
        .Summary("The question to send to the host."))
    .Build();

var handlers = new CommandHandlerRegistry();

handlers.Add(greet.Id, context =>
{
    var name = context.Values.GetValueOrDefault<string>("name") ?? string.Empty;
    var count = context.Values.GetValueOrDefault<int>("count");
    var text = context.Values.HasFlag("loud") ? $"HELLO {name.ToUpperInvariant()}!" : $"Hello {name}.";

    for (var index = 0; index < count; index++)
    {
        context.Output.WriteLine(text);
    }

    context.Output.AddData("message", text);
    context.Output.AddData("count", count);
    context.Output.AddData("workerPid", Environment.ProcessId);
    return 0;
});

handlers.Add(fail.Id, new ThrowingHandler());

handlers.Add(wait.Id, async (context, cancellationToken) =>
{
    var milliseconds = context.Values.GetValueOrDefault<int>("ms");
    await Task.Delay(milliseconds, cancellationToken).ConfigureAwait(false);
    return CommandResult.Success;
});

handlers.Add(ask.Id, async (context, cancellationToken) =>
{
    var question = context.Values.GetValueOrDefault<string>("question") ?? string.Empty;
    var answer = await ProcessHost.CallAsync(
        "sample.answer",
        new JsonObject { ["question"] = question },
        cancellationToken).ConfigureAwait(false);
    var text = answer is JsonValue value && value.TryGetValue<string>(out var reply)
        ? reply
        : "(no answer)";
    context.Output.WriteLine(text);
    context.Output.AddData("answer", text);
    return CommandResult.Success;
});

var worker = new CommandWorker([greet, fail, wait, ask], handlers);
return await worker.RunAsync().ConfigureAwait(false);

internal sealed class ThrowingHandler : ICommandHandler
{
    public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
        => throw new InvalidOperationException("The sample worker failed on purpose.");
}
