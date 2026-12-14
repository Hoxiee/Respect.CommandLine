using System.CommandLine;
using System.CommandLine.Invocation;

var count = int.TryParse(Environment.GetEnvironmentVariable("BENCH_COUNT"), out var parsed) && parsed > 0
    ? parsed
    : 1000;

var root = new RootCommand("app");

for (var index = 0; index < count; index++)
{
    var command = new Command($"cmd-{index}", $"Run command {index}.");
    var kind = new Option<string>("--kind", "-k")
    {
        Arity = ArgumentArity.ExactlyOne,
        Description = "Execution kind.",
    };
    kind.AcceptOnlyFromAmong("fast", "safe");
    var verbose = new Option<bool>("--verbose", "-v")
    {
        Description = "Verbose output.",
    };
    var target = new Argument<string>("target")
    {
        Arity = ArgumentArity.ZeroOrOne,
        Description = "Target name.",
    };

    command.Add(kind);
    command.Add(verbose);
    command.Add(target);
    command.SetAction(parseResult =>
    {
        _ = parseResult.GetValue(kind);
        _ = parseResult.GetValue(verbose);
        _ = parseResult.GetValue(target);
        return 0;
    });
    root.Add(command);
}

var configuration = new InvocationConfiguration
{
    Output = Console.Out,
    Error = Console.Error,
};

return root.Parse(args).Invoke(configuration);
