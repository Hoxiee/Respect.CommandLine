using Respect.CommandLine;

// The one thing a plugin must say about itself, and it says it in metadata: a host reads this
// without loading a single type from here, which is what lets it decline an incompatible plugin
// instead of crashing on one.
[assembly: PluginContract(ContractVersion.Current)]

namespace Sample.Plugin;

/// <summary>
/// A plugin: commands as data, handlers beside them, discovered and loaded at run time.
/// </summary>
/// <remarks>
/// <para>
/// One type implements both halves. <see cref="ICommandProvider"/> says what commands exist —
/// serializable descriptors, no delegates — and <see cref="ICommandHandlerResolver"/> says what
/// runs them. Keeping them separate interfaces is what allows a command to be declared here and
/// executed somewhere else entirely; implementing both in one class is merely convenient.
/// </para>
/// <para>
/// Nothing in this file references the engine. It compiles against the contract package alone.
/// </para>
/// </remarks>
public sealed class SamplePlugin : ICommandProvider, ICommandHandlerResolver
{
    private static readonly CommandId GreetId = new("sample.greet");
    private static readonly CommandId WasmId = new("sample.build.wasm");
    private static readonly CommandId BrokenId = new("sample.broken");

    /// <inheritdoc/>
    public string SourceId => "sample-plugin";

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<CommandContribution>> GetCommandsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<CommandContribution> commands =
        [
            // A command of the plugin's own, at the root.
            new CommandContribution
            {
                SourceId = SourceId,
                Descriptor = CommandBuilder.Create(GreetId.Value, "greet")
                    .Summary("Greet someone.")
                    .Option("loud", o => o.Summary("Shout it."))
                    .Argument("name", a => a.Optional().Summary("Who to greet."))
                    .Example("acme greet --loud world")
                    .Build(),
            },

            // The load-bearing one: mounted *inside* a command this plugin has never seen.
            // `acme build wasm` works, and the plugin could not have declared the relationship
            // inline because it does not have the `build` descriptor to declare it in.
            new CommandContribution
            {
                SourceId = SourceId,
                ParentPath = ["build"],
                Descriptor = CommandBuilder.Create(WasmId.Value, "wasm")
                    .Summary("Build for WebAssembly.")
                    .Option("optimize", o => o.Short('O').Takes(ValueTypeRef.Int32).ValueName("LEVEL")
                        .Summary("Optimization level."))
                    .Build(),
            },

            // Declared without a handler, on purpose. A plugin whose handler fails to load
            // should leave a command that says so when invoked, not a host that will not start.
            new CommandContribution
            {
                SourceId = SourceId,
                Descriptor = CommandBuilder.Create(BrokenId.Value, "broken")
                    .Summary("Declared with no handler, to show what that does.")
                    .Build(),
            },
        ];

        return ValueTask.FromResult(commands);
    }

    /// <inheritdoc/>
    public bool TryResolve(CommandId commandId, out ICommandHandler? handler)
    {
        handler = commandId == GreetId ? new GreetHandler()
            : commandId == WasmId ? new WasmHandler()
            : null;

        return handler is not null;
    }

    private sealed class GreetHandler : ICommandHandler
    {
        public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
        {
            var name = context.Values.GetValueOrDefault<string>("name") ?? "world";
            var greeting = context.Values.HasFlag("loud")
                ? $"HELLO, {name.ToUpperInvariant()}!"
                : $"Hello, {name}.";

            context.Output.WriteLine(greeting);
            context.Output.AddData("greeting", greeting);

            return ValueTask.FromResult(CommandResult.Success);
        }
    }

    private sealed class WasmHandler : ICommandHandler
    {
        public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
        {
            var level = context.Values.GetValueOrDefault<int>("optimize");

            context.Output.WriteLine($"Building for WebAssembly at -O{level}.");
            context.Output.AddData("target", "wasm");
            context.Output.AddData("optimize", level);
            context.Output.AddData("path", string.Join(' ', context.CommandPath));

            return ValueTask.FromResult(CommandResult.Success);
        }
    }
}
