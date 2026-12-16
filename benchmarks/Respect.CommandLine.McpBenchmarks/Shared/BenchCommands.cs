using Respect.CommandLine;

namespace Respect.CommandLine.McpBenchmarks;

/// <summary>
/// The command shape shared by the in-process and process MCP benchmarks. It mirrors the
/// non-MCP benchmark applications so process measurements differ only in the MCP integration.
/// </summary>
internal static class BenchCommands
{
    internal static CommandDescriptor Create(int index) => new()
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
    };

    internal static int Handle(CommandContext context)
    {
        _ = context.Values.GetValueOrDefault<string>("kind");
        _ = context.Values.GetValueOrDefault<bool>("verbose");
        _ = context.Values.GetValueOrDefault<string>("target");
        return 0;
    }
}
