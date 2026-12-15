using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// The complete declaration of a command: what it is called, what it accepts, and what it
/// is for.
/// </summary>
/// <remarks>
/// <para>
/// This type is the centre of the framework. It is an immutable record containing only
/// data — no delegates, no <see cref="System.Type"/> references, nothing that binds it to
/// the process it was created in. Three properties follow from that constraint, and they
/// are the reason the constraint is worth keeping:
/// </para>
/// <list type="number">
/// <item><description>
/// A descriptor can be created at any time, so plugins can contribute commands as they
/// load rather than the host having to know every command at startup.
/// </description></item>
/// <item><description>
/// A descriptor can be serialized and sent to another process, so a command can be
/// implemented out of process without the engine changing. The handler is looked up
/// separately, by <see cref="Id"/>.
/// </description></item>
/// <item><description>
/// Introspection is free: <c>--help --json</c> emits this tree directly, which is what
/// lets a GUI shell build a command palette from the same registry the parser reads.
/// </description></item>
/// </list>
/// </remarks>
/// <example>
/// <code>
/// var build = new CommandDescriptor
/// {
///     Id = new CommandId("acme.build"),
///     Name = "build",
///     Summary = "Compile the project.",
///     Options =
///     [
///         new OptionDescriptor
///         {
///             Name = "jobs",
///             Short = 'j',
///             ValueType = ValueTypeRef.Int32,
///             Arity = Arity.ExactlyOne,
///             Summary = "Number of parallel jobs.",
///         },
///     ],
/// };
/// </code>
/// </example>
public sealed record CommandDescriptor
{
    private readonly ImmutableArray<string> _aliases = [];
    private readonly ImmutableArray<OptionDescriptor> _options = [];
    private readonly ImmutableArray<ArgumentDescriptor> _arguments = [];
    private readonly ImmutableArray<CommandDescriptor> _subcommands = [];
    private readonly ImmutableArray<ExampleDescriptor> _examples = [];
    private readonly ImmutableDictionary<string, string> _metadata = ImmutableDictionary<string, string>.Empty;

    /// <summary>
    /// Gets the stable identifier used to resolve this command's handler.
    /// </summary>
    /// <remarks>
    /// Distinct from <see cref="Name"/> on purpose. The name is what the user types and may
    /// be re-mapped when two plugins claim it; the identifier is the contract between the
    /// declaration and its implementation, and never changes.
    /// </remarks>
    public required CommandId Id { get; init; }

    /// <summary>
    /// Gets the verb the user types, without any parent path.
    /// </summary>
    /// <remarks>Must match <c>[a-z0-9][a-z0-9-]*</c>, following POSIX utility naming.</remarks>
    public required string Name { get; init; }

    /// <summary>Gets alternative names that invoke this command.</summary>
    public ImmutableArray<string> Aliases
    {
        get => _aliases;
        init => _aliases = value.OrEmpty();
    }

    /// <summary>
    /// Gets the one-line description shown when this command is listed among others.
    /// </summary>
    /// <remarks>Should fit on one line and read as a sentence, as in <c>Compile the project.</c></remarks>
    public string? Summary { get; init; }

    /// <summary>
    /// Gets the full description for the <c>DESCRIPTION</c> help section.
    /// </summary>
    /// <remarks>May contain blank-line-separated paragraphs; the renderer re-wraps each.</remarks>
    public string? Description { get; init; }

    /// <summary>Gets the options this command accepts.</summary>
    public ImmutableArray<OptionDescriptor> Options
    {
        get => _options;
        init => _options = value.OrEmpty();
    }

    /// <summary>Gets the positional operands this command accepts, in order.</summary>
    public ImmutableArray<ArgumentDescriptor> Arguments
    {
        get => _arguments;
        init => _arguments = value.OrEmpty();
    }

    /// <summary>
    /// Gets subcommands declared inline as part of this descriptor.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is one of two ways a command tree is composed, and the two are not redundant.
    /// Inline subcommands make a descriptor a self-contained tree, which is what a
    /// descriptor sent over a transport needs to be.
    /// </para>
    /// <para>
    /// The other way is <see cref="CommandContribution.ParentPath"/>, which mounts a command
    /// underneath a command declared by someone else. A plugin adding <c>build wasm</c> has no
    /// access to the <c>build</c> descriptor, so it cannot express that here.
    /// </para>
    /// </remarks>
    public ImmutableArray<CommandDescriptor> Subcommands
    {
        get => _subcommands;
        init => _subcommands = value.OrEmpty();
    }

    /// <summary>Gets worked examples for the <c>EXAMPLES</c> help section.</summary>
    public ImmutableArray<ExampleDescriptor> Examples
    {
        get => _examples;
        init => _examples = value.OrEmpty();
    }

    /// <summary>Gets whether this command is listed in help. Defaults to <see cref="CommandVisibility.Normal"/>.</summary>
    public CommandVisibility Visibility { get; init; } = CommandVisibility.Normal;

    /// <summary>
    /// Gets a value indicating whether tokens the command does not recognize are carried in
    /// <see cref="IParsedValues.UnparsedTokens"/> instead of being rejected.
    /// </summary>
    /// <remarks>
    /// Covers unknown option tokens and excess operands before the <c>--</c> separator. It is the
    /// declarative counterpart of a wrapper command forwarding its tail to another program;
    /// known options and declared operands still parse normally. The default is
    /// <see langword="false"/>, matching strict POSIX/GNU parsing.
    /// </remarks>
    public bool AllowUnmatchedTokens { get; init; }

    /// <summary>
    /// Gets the notice shown when <see cref="Visibility"/> is
    /// <see cref="CommandVisibility.Deprecated"/>.
    /// </summary>
    /// <remarks>Should say what to use instead, not merely that the command is deprecated.</remarks>
    public string? DeprecationMessage { get; init; }

    /// <summary>Gets the version in which this command was introduced, for documentation.</summary>
    public string? Since { get; init; }

    /// <summary>Gets the optional group or category this command belongs to.</summary>
    /// <remarks>
    /// Purely declarative grouping metadata for help, completion and host palettes. Commands
    /// without a group stay ungrouped; the default preserves declaration order.
    /// </remarks>
    public string? Group { get; init; }

    /// <summary>Gets a relative ordering hint among siblings in the same group. Lower values come first.</summary>
    public int Order { get; init; }

    /// <summary>Gets the machine payload type this command returns, when it has a stable schema name.</summary>
    public string? PayloadType { get; init; }

    /// <summary>
    /// Gets the JSON Schema of the command's structured <c>data</c> payload as JSON text, when
    /// declared.
    /// </summary>
    /// <remarks>
    /// This describes what the handler puts under <c>data</c> in the output envelope, not the
    /// envelope itself. It is serialized with the descriptor and surfaced by MCP as the
    /// <c>data</c> member of the tool's <c>outputSchema</c>. <see langword="null"/> means the
    /// payload schema is open.
    /// </remarks>
    public string? OutputSchema { get; init; }

    /// <summary>Gets how this command behaves when invoked.</summary>
    public CommandExecutionMode Execution { get; init; }

    /// <summary>Gets the side effects declared for this command as a whole.</summary>
    public CommandEffect Effects { get; init; }

    /// <summary>
    /// Gets arbitrary string-keyed metadata.
    /// </summary>
    /// <remarks>
    /// The extension point for concerns the model does not know about — a GUI category, a
    /// permission scope, a telemetry tag. Restricted to strings so that adding metadata never
    /// costs the descriptor its serializability.
    /// </remarks>
    public ImmutableDictionary<string, string> Metadata
    {
        get => _metadata;
        init => _metadata = value.OrEmpty();
    }

    /// <summary>
    /// Gets a value indicating whether this command has inline subcommands.
    /// </summary>
    /// <remarks>
    /// Reflects only <see cref="Subcommands"/>. A command may still gain children through
    /// registry contributions, so ask the resolved catalog node rather than the descriptor
    /// when the effective tree matters.
    /// </remarks>
    public bool HasSubcommands => !Subcommands.IsEmpty;

    /// <summary>
    /// Finds an option by its canonical name or one of its aliases.
    /// </summary>
    /// <param name="name">The long name, without leading dashes.</param>
    /// <returns>The matching option, or <see langword="null"/>.</returns>
    public OptionDescriptor? FindOption(string name)
    {
        foreach (var option in Options)
        {
            if (option is null)
            {
                continue;
            }

            if (string.Equals(option.Name, name, StringComparison.Ordinal))
            {
                return option;
            }

            foreach (var alias in option.Aliases)
            {
                if (string.Equals(alias, name, StringComparison.Ordinal))
                {
                    return option;
                }
            }
        }

        return null;
    }

    /// <summary>Finds an option by its short name.</summary>
    /// <param name="shortName">The single character, without the leading dash.</param>
    /// <returns>The matching option, or <see langword="null"/>.</returns>
    public OptionDescriptor? FindOption(char shortName)
    {
        foreach (var option in Options)
        {
            if (option is not null && option.Short == shortName)
            {
                return option;
            }
        }

        return null;
    }

    /// <summary>Finds a positional argument by its declared name.</summary>
    /// <param name="name">The argument name.</param>
    /// <returns>The matching argument, or <see langword="null"/>.</returns>
    public ArgumentDescriptor? FindArgument(string name)
    {
        foreach (var argument in Arguments)
        {
            if (argument is not null && string.Equals(argument.Name, name, StringComparison.Ordinal))
            {
                return argument;
            }
        }

        return null;
    }

    /// <summary>
    /// Determines whether the given name matches this command's name or any of its aliases.
    /// </summary>
    /// <param name="name">The candidate name.</param>
    /// <returns><see langword="true"/> if the name identifies this command.</returns>
    public bool MatchesName(string name)
    {
        if (string.Equals(Name, name, StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var alias in Aliases)
        {
            if (alias is not null && string.Equals(alias, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Compares collections element by element, and therefore compares subcommand trees in
    /// full. See <see cref="StructuralEquality"/> for why the generated comparison is not good
    /// enough: without this, a descriptor serialized and read back would not equal the original,
    /// and the framework's central claim would not be testable.
    /// </remarks>
    public bool Equals(CommandDescriptor? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
            && Id == other.Id
            && string.Equals(Name, other.Name, StringComparison.Ordinal)
            && string.Equals(Summary, other.Summary, StringComparison.Ordinal)
            && string.Equals(Description, other.Description, StringComparison.Ordinal)
            && Visibility == other.Visibility
            && AllowUnmatchedTokens == other.AllowUnmatchedTokens
            && string.Equals(DeprecationMessage, other.DeprecationMessage, StringComparison.Ordinal)
            && string.Equals(Since, other.Since, StringComparison.Ordinal)
            && string.Equals(Group, other.Group, StringComparison.Ordinal)
            && Order == other.Order
            && string.Equals(PayloadType, other.PayloadType, StringComparison.Ordinal)
            && string.Equals(OutputSchema, other.OutputSchema, StringComparison.Ordinal)
            && Execution == other.Execution
            && Effects == other.Effects
            && StructuralEquality.SequenceEqual(Aliases, other.Aliases)
            && StructuralEquality.SequenceEqual(Options, other.Options)
            && StructuralEquality.SequenceEqual(Arguments, other.Arguments)
            && StructuralEquality.SequenceEqual(Subcommands, other.Subcommands)
            && StructuralEquality.SequenceEqual(Examples, other.Examples)
            && StructuralEquality.DictionaryEqual(Metadata, other.Metadata);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Id);
        hash.Add(Name);
        hash.Add(Summary);
        hash.Add(Description);
        hash.Add(Visibility);
        hash.Add(AllowUnmatchedTokens);
        hash.Add(DeprecationMessage);
        hash.Add(Since);
        hash.Add(Group);
        hash.Add(Order);
        hash.Add(PayloadType);
        hash.Add(OutputSchema);
        hash.Add(Execution);
        hash.Add(Effects);
        hash.Add(StructuralEquality.Combine(Aliases));
        hash.Add(StructuralEquality.Combine(Options));
        hash.Add(StructuralEquality.Combine(Arguments));
        hash.Add(StructuralEquality.Combine(Subcommands));
        hash.Add(StructuralEquality.Combine(Examples));
        hash.Add(StructuralEquality.Combine(Metadata));
        return hash.ToHashCode();
    }
}
