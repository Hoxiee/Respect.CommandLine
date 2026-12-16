using Respect.CommandLine;
using Respect.CommandLine.McpBenchmarks;

var count = int.TryParse(Environment.GetEnvironmentVariable("BENCH_COUNT"), out var parsed) && parsed > 0
    ? parsed
    : 1000;

var registry = new CommandRegistry();

for (var index = 0; index < count; index++)
{
    _ = registry.Register(new CommandContribution
    {
        SourceId = "bench",
        Descriptor = BenchCommands.Create(index),
    });
}

var app = new CommandLineApplication(registry, new ApplicationOptions
{
    Name = "app",
    Version = "1.0.0",
});

app.Handlers.Add(new CommandId($"bench.cmd-{count - 1}"), BenchCommands.Handle);
app.AddMcp();

return app.RunAsync(args).AsTask().GetAwaiter().GetResult();
