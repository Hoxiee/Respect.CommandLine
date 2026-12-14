using Respect.CommandLine;

var count = int.TryParse(Environment.GetEnvironmentVariable("BENCH_COUNT"), out var parsed) && parsed > 0
    ? parsed
    : 1000;

var registry = new CommandRegistry();

for (var index = 0; index < count; index++)
{
    _ = registry.Register(new CommandContribution
    {
        SourceId = "bench",
        Descriptor = new CommandDescriptor
        {
            Id = new CommandId($"bench.cmd-{index}"),
            Name = $"cmd-{index}",
            Summary = $"Run command {index}.",
            Options =
            [
                new OptionDescriptor
                {
                    Name = "kind",
                    Short = 'k',
                    Arity = Arity.ExactlyOne,
                    ValueType = new ValueTypeRef(ValueTypeNames.String),
                    AllowedValues = ["fast", "safe"],
                    Summary = "Execution kind.",
                },
                new OptionDescriptor
                {
                    Name = "verbose",
                    Short = 'v',
                    Summary = "Verbose output.",
                },
            ],
            Arguments =
            [
                new ArgumentDescriptor
                {
                    Name = "target",
                    Arity = Arity.ZeroOrOne,
                    Summary = "Target name.",
                },
            ],
        },
    });
}

var app = new CommandLineApplication(registry, new ApplicationOptions
{
    Name = "app",
    Version = "1.0.0",
});

app.Handlers.Add(new CommandId($"bench.cmd-{count - 1}"), context =>
{
    _ = context.Values.GetValueOrDefault<string>("kind");
    _ = context.Values.GetValueOrDefault<bool>("verbose");
    _ = context.Values.GetValueOrDefault<string>("target");
    return 0;
});

return app.RunAsync(args).AsTask().GetAwaiter().GetResult();
