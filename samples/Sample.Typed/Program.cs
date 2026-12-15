// A small host that exercises the generated typed command and the MCP projection end to end.
// Published with native AOT, so the generated descriptor, binder, enum switch, and JSON-RPC server
// are checked as a build result rather than a claim.
using System.Collections.Immutable;
using Respect.CommandLine;
using Respect.CommandLine.Typed;
using Sample.Typed;

var application = StaticCommandLineApplication.Create("typed", "1.0.0", "Proof that typed commands run under native AOT.")
    .Configure(options => options with { Converters = options.Converters.With(GreetArgs.Converters) })
    .Command(GreetArgs.Descriptor, new TypedCommandHandler<GreetArgs>(new GreetHandler()))
    .AddMcp()
    .Build();

return await application.RunAsync(args).ConfigureAwait(false);

namespace Sample.Typed
{
    public enum GreetingStyle
    {
        Plain,

        [Value("jsonl")]
        JsonLines,
    }

    public sealed record GreetResult
    {
        public required string Message { get; init; }

        public int Times { get; init; }

        public string Style { get; init; } = string.Empty;
    }

    [Command(
        "sample.greet",
        "greet",
        Summary = "Greet someone.",
        AllowUnmatchedTokens = true,
        OutputType = typeof(GreetResult))]
    [Example("typed greet Ada --times 2")]
    public sealed partial class GreetArgs
    {
        [Argument(Required = true, Summary = "Who to greet.")]
        public string Name { get; set; } = string.Empty;

        [Option("times", Short = 'n', Default = "1", Summary = "How many times.")]
        public int Times { get; set; }

        [Flag("upper", Short = 'u', Negatable = true, Summary = "Shout the greeting.")]
        public bool Upper { get; set; }

        [Option("style", Default = "plain", Summary = "Output style.")]
        public GreetingStyle Style { get; set; }

        [Passthrough]
        public ImmutableArray<string> Extra { get; set; } = ImmutableArray<string>.Empty;
    }

    internal sealed class GreetHandler : ITypedCommandHandler<GreetArgs>
    {
        public ValueTask<CommandResult> ExecuteAsync(
            GreetArgs arguments,
            CommandContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var message = (arguments.Upper ? "HELLO" : "Hello") + ", " + arguments.Name + "!";

            for (var index = 0; index < arguments.Times; index++)
            {
                if (arguments.Style == GreetingStyle.JsonLines)
                {
                    context.Output.WriteLine("{\"message\":\"" + message + "\"}");
                }
                else
                {
                    context.Output.WriteLine(message);
                }
            }

            context.Output.AddData("message", message);
            context.Output.AddData("times", arguments.Times);
            context.Output.AddData("style", arguments.Style == GreetingStyle.JsonLines ? "jsonl" : "plain");
            return ValueTask.FromResult(CommandResult.Success);
        }
    }
}
