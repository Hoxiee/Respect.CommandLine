using System.Collections.Immutable;
using Respect.CommandLine;
using Respect.CommandLine.Typed;

namespace Sample.Cookbook;

/// <summary>Enum output styles map to kebab-case tokens by default and can override with <see cref="ValueAttribute"/>.</summary>
public enum GreetingStyle
{
    Plain,

    [Value("jsonl")]
    JsonLines,
}

/// <summary>The schema-declared <c>data</c> payload of <c>cookbook greet</c>.</summary>
public sealed record GreetResult
{
    public required string Message { get; init; }

    public int Times { get; init; }

    public required string Style { get; init; }
}

/// <summary>A typed command whose descriptor and binder are generated at compile time.</summary>
[Command("cookbook.greet", "greet", Summary = "Greet someone.", OutputType = typeof(GreetResult))]
[Example("cookbook greet Ada --times 2 --style jsonl")]
public sealed partial class GreetArgs
{
    [Argument(Required = true, Summary = "Who to greet.")]
    public string Name { get; set; } = string.Empty;

    [Option("times", Short = 'n', Default = "1", Summary = "How many times to greet.")]
    public int Times { get; set; }

    [Flag("loud", Short = 'l', Negatable = true, Summary = "Use upper-case output.")]
    public bool Loud { get; set; }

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

        var message = (arguments.Loud ? "HELLO" : "Hello") + ", " + arguments.Name + "!";
        var line = arguments.Style == GreetingStyle.JsonLines
            ? "{\"message\":\"" + message + "\"}"
            : message;

        for (var index = 0; index < arguments.Times; index++)
        {
            context.Output.WriteLine(line);
        }

        context.Output.AddData("message", message);
        context.Output.AddData("times", arguments.Times);
        context.Output.AddData("style", arguments.Style == GreetingStyle.JsonLines ? "jsonl" : "plain");

        return ValueTask.FromResult(CommandResult.Success);
    }
}
