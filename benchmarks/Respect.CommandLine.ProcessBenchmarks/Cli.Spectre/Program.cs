using Spectre.Console.Cli;
using SpectreConsole.ProcessBenchmarks;

var count = int.TryParse(Environment.GetEnvironmentVariable("BENCH_COUNT"), out var parsed) && parsed > 0
    ? parsed
    : 1000;

var app = new CommandApp();
app.Configure(configurator =>
{
    for (var index = 0; index < count; index++)
    {
        configurator.AddCommand<BenchCommand>($"cmd-{index}");
    }
});

return app.Run(args);

namespace SpectreConsole.ProcessBenchmarks
{
    public sealed class BenchCommand : Command<BenchSettings>
    {
        public override int Execute(
            CommandContext context,
            BenchSettings settings,
            CancellationToken cancellationToken)
        {
            _ = settings.Kind;
            _ = settings.Verbose;
            _ = settings.Target;
            return 0;
        }
    }

    public sealed class BenchSettings : CommandSettings
    {
        [CommandOption("-k|--kind <KIND>")]
        public string? Kind { get; init; }

        [CommandOption("-v|--verbose")]
        public bool Verbose { get; init; }

        [CommandArgument(0, "[TARGET]")]
        public string? Target { get; init; }
    }
}
