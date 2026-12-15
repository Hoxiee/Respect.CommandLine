using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// A machine-readable suggestion for what to run next.
/// </summary>
/// <remarks>
/// A command may finish by pointing at a follow-up command instead of only describing it in
/// prose. The hint is data so that a terminal, a JSON consumer, and a graphical shell all receive
/// the same continuation and can decide whether to display or run it.
/// </remarks>
public sealed record NextCommand
{
    private readonly ImmutableArray<string> _arguments = [];

    /// <summary>Gets the command invocation path, without the program name, such as <c>install mods</c>.</summary>
    public required string Command { get; init; }

    /// <summary>Gets the stable identifier of the command when it is known in the same catalog.</summary>
    public CommandId? CommandId { get; init; }

    /// <summary>Gets additional arguments for the follow-up invocation.</summary>
    public ImmutableArray<string> Arguments
    {
        get => _arguments;
        init => _arguments = value.OrEmpty();
    }

    /// <summary>Gets a short label for the follow-up action.</summary>
    public string? Title { get; init; }

    /// <summary>Gets why the follow-up is suggested.</summary>
    public string? Reason { get; init; }

    /// <summary>Gets a value indicating whether the follow-up carries explicit arguments.</summary>
    public bool HasArguments => !_arguments.IsEmpty;

    /// <inheritdoc/>
    /// <remarks>Compares <see cref="Arguments"/> element by element; see <see cref="StructuralEquality"/>.</remarks>
    public bool Equals(NextCommand? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
            && string.Equals(Command, other.Command, StringComparison.Ordinal)
            && CommandId == other.CommandId
            && string.Equals(Title, other.Title, StringComparison.Ordinal)
            && string.Equals(Reason, other.Reason, StringComparison.Ordinal)
            && StructuralEquality.SequenceEqual(Arguments, other.Arguments);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Command);
        hash.Add(CommandId);
        hash.Add(Title);
        hash.Add(Reason);
        hash.Add(StructuralEquality.Combine(Arguments));
        return hash.ToHashCode();
    }
}

/// <summary>
/// The outcome of executing a command.
/// </summary>
public sealed record CommandResult
{
    private readonly ImmutableArray<Diagnostic> _diagnostics = [];
    private readonly ImmutableArray<NextCommand> _nextCommands = [];
    private JsonNode? _data;

    /// <summary>Gets the process exit code. See <see cref="ExitCodes"/> for the conventional values.</summary>
    public int ExitCode { get; init; }

    /// <summary>
    /// Gets the structured result payload returned by the command, or <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// When set, the application writes it to the output's structured lane after the handler
    /// returns, so a handler can return data as part of its result instead of calling
    /// <see cref="IOutput.SetData"/> itself. The node is cloned on assignment.
    /// </remarks>
    public JsonNode? Data
    {
        get => _data;
        init => _data = value?.DeepClone();
    }

    /// <summary>Gets follow-up commands suggested by the command.</summary>
    public ImmutableArray<NextCommand> NextCommands
    {
        get => _nextCommands;
        init => _nextCommands = value.OrEmpty();
    }

    /// <summary>Gets problems to report alongside the outcome.</summary>
    public ImmutableArray<Diagnostic> Diagnostics
    {
        get => _diagnostics;
        init => _diagnostics = value.OrEmpty();
    }

    /// <summary>Gets a value indicating whether <see cref="ExitCode"/> denotes success.</summary>
    public bool IsSuccess => ExitCode == ExitCodes.Success;

    /// <summary>Gets a successful result with no diagnostics.</summary>
    public static CommandResult Success { get; } = new();

    /// <summary>
    /// Creates a result from an exit code.
    /// </summary>
    /// <param name="exitCode">The exit code.</param>
    /// <returns>The result.</returns>
    public static CommandResult FromExitCode(int exitCode)
        => exitCode == ExitCodes.Success ? Success : new CommandResult { ExitCode = exitCode };

    /// <summary>
    /// Creates a failed result carrying one diagnostic.
    /// </summary>
    /// <param name="diagnostic">The reason for the failure.</param>
    /// <param name="exitCode">The exit code. Defaults to <see cref="ExitCodes.Failure"/>.</param>
    /// <returns>The result.</returns>
    public static CommandResult Failure(Diagnostic diagnostic, int exitCode = ExitCodes.Failure)
        => new() { ExitCode = exitCode, Diagnostics = [diagnostic] };

    /// <summary>Returns a copy of this result carrying structured data.</summary>
    /// <param name="data">The payload.</param>
    /// <returns>The updated result.</returns>
    public CommandResult WithData(JsonNode? data) => this with { Data = data };

    /// <summary>Returns a copy of this result carrying follow-up commands.</summary>
    /// <param name="nextCommands">The follow-up commands.</param>
    /// <returns>The updated result.</returns>
    public CommandResult WithNext(params NextCommand[] nextCommands)
    {
        ArgumentNullException.ThrowIfNull(nextCommands);
        return this with { NextCommands = [.. nextCommands] };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Compares <see cref="Data"/> structurally, and <see cref="Diagnostics"/> and
    /// <see cref="NextCommands"/> element by element; see <see cref="StructuralEquality"/>.
    /// </remarks>
    public bool Equals(CommandResult? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
            && ExitCode == other.ExitCode
            && ((_data is null && other._data is null)
                || (_data is not null && other._data is not null && JsonNode.DeepEquals(_data, other._data)))
            && StructuralEquality.SequenceEqual(Diagnostics, other.Diagnostics)
            && StructuralEquality.SequenceEqual(NextCommands, other.NextCommands);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ExitCode);
        hash.Add(_data is null ? 0 : _data.ToJsonString().GetHashCode(StringComparison.Ordinal));
        hash.Add(StructuralEquality.Combine(Diagnostics));
        hash.Add(StructuralEquality.Combine(NextCommands));
        return hash.ToHashCode();
    }
}

/// <summary>
/// Everything a handler is given for a single invocation.
/// </summary>
/// <remarks>
/// There is no dependency-injection container in this type's signature.
/// <see cref="Services"/> is an optional <see cref="IServiceProvider"/>, so a host that uses a
/// container can supply one and a host that does not is not forced to take the dependency.
/// </remarks>
public sealed class CommandContext
{
    private readonly ImmutableArray<string> _commandPath = [];
    private readonly ImmutableArray<string> _rawArguments = [];

    /// <summary>Gets the descriptor of the command being executed.</summary>
    public required CommandDescriptor Descriptor { get; init; }

    /// <summary>
    /// Gets the resolved route, as the user typed it.
    /// </summary>
    /// <remarks>
    /// For <c>app build wasm</c> this is <c>["build", "wasm"]</c>. Used to render usage strings
    /// that echo the user's own invocation rather than a canonical one.
    /// </remarks>
    public required ImmutableArray<string> CommandPath
    {
        get => _commandPath;
        init => _commandPath = value.OrEmpty();
    }

    /// <summary>Gets the bound option and argument values.</summary>
    public required IParsedValues Values { get; init; }

    /// <summary>Gets the output channel. A handler should not write to the console directly.</summary>
    public required IOutput Output { get; init; }

    /// <summary>
    /// Gets the redactor for this invocation. Register runtime-discovered secrets here before
    /// writing them to output; values declared with <see cref="OptionDescriptor.Secret"/> or
    /// <see cref="ArgumentDescriptor.Secret"/> are registered automatically by the application.
    /// </summary>
    public SecretRedactor Redaction { get; init; } = new();

    /// <summary>
    /// Gets the host's service provider, when it has one.
    /// </summary>
    public IServiceProvider? Services { get; init; }

    /// <summary>
    /// Gets the optional progress reporter supplied by the host for this invocation.
    /// </summary>
    /// <remarks>
    /// Null for ordinary CLI runs that do not carry progress. Hosts such as the MCP server set
    /// this when the caller supplied a progress token.
    /// </remarks>
    public IProgressReporter? Progress { get; init; }

    /// <summary>Gets the original arguments, before routing or parsing.</summary>
    public ImmutableArray<string> RawArguments
    {
        get => _rawArguments;
        init => _rawArguments = value.OrEmpty();
    }

    /// <summary>
    /// Describes every bound value as JSON: what it is, and where it came from.
    /// </summary>
    /// <returns>
    /// An object keyed by declared name. Each entry carries <c>value</c>, <c>source</c> — the
    /// <see cref="ValueSource"/> by name — and <c>occurrences</c> when the option was given more
    /// than once.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The shape a handler writing <c>--json</c> output keeps reinventing, and reinventing badly:
    /// numbers stringified, booleans capitalised, the source dropped, or the whole thing handed to a
    /// reflection-based serializer that then fails only in the native-AOT build. It is written here
    /// once, by hand, type by type.
    /// </para>
    /// <para>
    /// Not added to the envelope's <c>data</c> automatically. A handler's data is its own answer,
    /// and a framework that pads it with the inputs would make every consumer's schema depend on
    /// what the user happened to type. This is offered instead, for the handlers that want it —
    /// <c>context.Output.AddData("values", context.DescribeValues())</c>.
    /// </para>
    /// <para>
    /// A flag with no values of its own is <see langword="true"/>: its presence is the whole of
    /// what it says. An option that takes a value but was given only its bare optional form has
    /// <see langword="null"/> — it is not a boolean. Several values become an array, so a repeatable
    /// option reports what it collected rather than only its last word.
    /// </para>
    /// </remarks>
    public JsonNode DescribeValues()
    {
        var described = new JsonObject();

        foreach (var name in Values.Names)
        {
            var values = Values.GetRawValues(name);
            var option = Descriptor.FindOption(name);
            var argument = option is null ? Descriptor.FindArgument(name) : null;

            JsonNode? value = (option?.Secret == true || argument?.Secret == true) && values.Count > 0
                ? JsonValue.Create(Respect.CommandLine.Redaction.Marker)
                : values.Count switch
                {
                    0 => option is { Arity.IsFlag: false } ? null : JsonValue.Create(true),
                    1 => ToNode(values[0]),
                    _ => new JsonArray([.. values.Select(ToNode)]),
                };

            var entry = new JsonObject
            {
                ["value"] = value,

                // The name rather than the number: an enum's numeric value is an implementation
                // detail, and `"source": 2` in someone's log is unreadable a year later.
                ["source"] = JsonValue.Create(Values.GetSource(name).ToString()),
            };

            // `-vvv` is one option with three occurrences, and the value alone cannot say so. Absent
            // for the ordinary case, so that a consumer reading it can treat its presence as news.
            if (Values.GetOccurrenceCount(name) is var occurrences && occurrences > 1)
            {
                entry["occurrences"] = JsonValue.Create(occurrences);
            }

            described[name] = entry;
        }

        return Redaction.Redact(described) ?? described;
    }

    /// <summary>Converts one bound value to a node by matching its type rather than reflecting on it.</summary>
    /// <param name="value">The bound value.</param>
    /// <returns>The node, typed as JSON where JSON has a type for it.</returns>
    /// <remarks>
    /// Spelled out because <c>JsonValue.Create&lt;object&gt;</c> defers to the reflection-based
    /// resolver when the node is written, which throws under native AOT — and it would throw in the
    /// host's serialization rather than here, which is a bug report nobody can act on. Numbers and
    /// booleans stay numbers and booleans: a consumer piping this into <c>jq</c> should be able to
    /// compare them without parsing strings back.
    /// </remarks>
    private static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        bool flag => JsonValue.Create(flag),
        sbyte number => JsonValue.Create(number),
        byte number => JsonValue.Create(number),
        short number => JsonValue.Create(number),
        ushort number => JsonValue.Create(number),
        int number => JsonValue.Create(number),
        uint number => JsonValue.Create(number),
        long number => JsonValue.Create(number),
        ulong number => JsonValue.Create(number),
        float number => JsonValue.Create(number),
        double number => JsonValue.Create(number),
        decimal number => JsonValue.Create(number),
        char character => JsonValue.Create(character.ToString()),
        string text => JsonValue.Create(text),

        // Everything else — a Guid, a Uri, a DateTimeOffset — has no JSON type of its own, so it
        // arrives as text, spelled by the same table that writes defaults into descriptors. One
        // table rather than two: a value reported here and the same value written as a default are
        // read back by the same converters, so they must not disagree about how it is written.
        _ => JsonValue.Create(DefaultValueText.From(value)),
    };
}

/// <summary>
/// The implementation of a command.
/// </summary>
/// <remarks>
/// Handlers are registered separately from descriptors and resolved by
/// <see cref="CommandDescriptor.Id"/>. That separation is what keeps a descriptor free of
/// executable state, and therefore serializable — which in turn is what makes an
/// out-of-process command possible without the engine knowing about transports.
/// </remarks>
public interface ICommandHandler
{
    /// <summary>
    /// Executes the command.
    /// </summary>
    /// <param name="context">The invocation context.</param>
    /// <param name="cancellationToken">
    /// Signalled on interrupt. A handler that honours it should let the resulting
    /// <see cref="OperationCanceledException"/> propagate; the engine maps it to
    /// <see cref="ExitCodes.Cancelled"/>.
    /// </param>
    /// <returns>The outcome.</returns>
    ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken);
}

/// <summary>
/// Resolves the handler for a command.
/// </summary>
public interface ICommandHandlerResolver
{
    /// <summary>
    /// Attempts to resolve a handler.
    /// </summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="handler">The handler, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if a handler is registered for <paramref name="commandId"/>.</returns>
    bool TryResolve(CommandId commandId, out ICommandHandler? handler);
}

/// <summary>
/// Executes a resolved command, wherever it happens to live.
/// </summary>
/// <remarks>
/// <para>
/// This is the seam that keeps out-of-process execution from being a rewrite. The engine
/// ships an in-process invoker that resolves an <see cref="ICommandHandler"/> and calls it.
/// A transport that runs a command in a child process, or over a socket, implements this same
/// interface and is selected by <see cref="CommandContribution.InvocationTarget"/> — the
/// parser, the registry, and the help renderer are untouched.
/// </para>
/// <para>
/// Version 0.1 ships only the in-process invoker. The interface exists now so that adding one
/// later is additive.
/// </para>
/// </remarks>
public interface ICommandInvoker
{
    /// <summary>
    /// Determines whether this invoker handles the given command.
    /// </summary>
    /// <param name="commandId">The command identifier.</param>
    /// <param name="invocationTarget">
    /// The target declared by the contribution, such as <see cref="InvocationTargets.InProcess"/>.
    /// </param>
    /// <returns><see langword="true"/> if this invoker can execute the command.</returns>
    bool CanInvoke(CommandId commandId, string invocationTarget);

    /// <summary>
    /// Executes the command.
    /// </summary>
    /// <param name="context">The invocation context.</param>
    /// <param name="cancellationToken">Signalled on interrupt.</param>
    /// <returns>The outcome.</returns>
    ValueTask<CommandResult> InvokeAsync(CommandContext context, CancellationToken cancellationToken);
}

/// <summary>
/// The well-known invocation targets.
/// </summary>
public static class InvocationTargets
{
    /// <summary>
    /// Executed by an <see cref="ICommandHandler"/> in the current process. The default.
    /// </summary>
    public const string InProcess = "inproc";
}
