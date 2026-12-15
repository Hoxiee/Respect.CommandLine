using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Constructs a <see cref="CommandDescriptor"/> fluently.
/// </summary>
/// <remarks>
/// <para>
/// Sugar over the record, and nothing more. Every method sets one field and <see cref="Build"/>
/// hands back a plain <see cref="CommandDescriptor"/>, so a descriptor written by hand, one
/// deserialized from JSON, and one written through this builder are indistinguishable
/// afterwards. Nothing is validated here; <see cref="DescriptorValidator"/> owns that.
/// </para>
/// <para>
/// This builder lives in the abstractions package because the people who construct descriptors
/// are plugin authors, and a plugin references only the abstractions.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var build = CommandBuilder.Create("acme.build", "build")
///     .Summary("Compiles the project")
///     .Alias("b")
///     .Option("output", o => o.Short('o').Takes(ValueTypeRef.Path).ValueName("DIR"))
///     .Option("verbose", o => o.Short('v').Repeatable().Summary("Increase verbosity"))
///     .Argument("project", a => a.Optional().OfType(ValueTypeRef.Path))
///     .Example("acme build -o out src/App.csproj")
///     .Build();
/// </code>
/// </example>
public sealed class CommandBuilder
{
    private readonly CommandId _id;
    private readonly string _name;
    private readonly List<string> _aliases = [];
    private readonly List<OptionDescriptor> _options = [];
    private readonly List<ArgumentDescriptor> _arguments = [];
    private readonly List<CommandDescriptor> _subcommands = [];
    private readonly List<ExampleDescriptor> _examples = [];
    private readonly Dictionary<string, string> _metadata = new(StringComparer.Ordinal);
    private string? _summary;
    private string? _description;
    private string? _deprecationMessage;
    private string? _since;
    private string? _group;
    private int _order;
    private string? _payloadType;
    private string? _outputSchema;
    private CommandExecutionMode _execution;
    private CommandEffect _effects;
    private CommandVisibility _visibility = CommandVisibility.Normal;
    private bool _allowUnmatchedTokens;

    private CommandBuilder(CommandId id, string name)
    {
        _id = id;
        _name = name;
    }

    /// <summary>
    /// Starts building a command.
    /// </summary>
    /// <param name="id">The stable identifier used to resolve the handler.</param>
    /// <param name="name">The name the user types.</param>
    /// <returns>The builder.</returns>
    public static CommandBuilder Create(CommandId id, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return new CommandBuilder(id, name);
    }

    /// <summary>
    /// Starts building a command, taking the identifier in its string form.
    /// </summary>
    /// <param name="id">The stable identifier, such as <c>acme.build</c>.</param>
    /// <param name="name">The name the user types.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is not a valid identifier.</exception>
    public static CommandBuilder Create(string id, string name) => Create(new CommandId(id), name);

    /// <summary>
    /// Starts building a command, taking its name from the last segment of the identifier.
    /// </summary>
    /// <param name="id">The stable identifier, such as <c>acme.build</c>, giving the name <c>build</c>.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="id"/> is not a valid identifier.</exception>
    public static CommandBuilder Create(string id)
    {
        var commandId = new CommandId(id);
        return Create(commandId, commandId.LocalName);
    }

    /// <summary>Adds names that also resolve to this command.</summary>
    /// <param name="aliases">The names.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Alias(params string[] aliases)
    {
        ArgumentNullException.ThrowIfNull(aliases);
        _aliases.AddRange(aliases);
        return this;
    }

    /// <summary>Sets the one-line description shown in command listings.</summary>
    /// <param name="summary">The text.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Summary(string summary)
    {
        _summary = summary;
        return this;
    }

    /// <summary>Sets the full description shown in the <c>DESCRIPTION</c> help section.</summary>
    /// <param name="description">The text.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Description(string description)
    {
        _description = description;
        return this;
    }

    /// <summary>
    /// Adds an option.
    /// </summary>
    /// <param name="name">The canonical long name, without leading dashes.</param>
    /// <param name="configure">Configures the option. Omit for a plain boolean flag.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Option(string name, Action<OptionBuilder>? configure = null)
    {
        var builder = OptionBuilder.Create(name);
        configure?.Invoke(builder);
        _options.Add(builder.Build());
        return this;
    }

    /// <summary>
    /// Adds a boolean flag.
    /// </summary>
    /// <param name="name">The canonical long name, without leading dashes.</param>
    /// <param name="shortName">The optional single-character short name.</param>
    /// <param name="summary">The optional one-line help text.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>
    /// Identical to <see cref="Option(string, Action{OptionBuilder})"/> with no configuration —
    /// an option is a flag unless told otherwise — but it says so at the call site.
    /// </remarks>
    public CommandBuilder Flag(string name, char? shortName = null, string? summary = null)
    {
        var builder = OptionBuilder.Create(name);

        if (shortName is { } value)
        {
            builder.Short(value);
        }

        if (summary is not null)
        {
            builder.Summary(summary);
        }

        _options.Add(builder.Build());
        return this;
    }

    /// <summary>
    /// Adds already-built options.
    /// </summary>
    /// <param name="options">The options.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>
    /// For sharing a common set across commands, which is the usual way a host gives every one
    /// of its commands the same <c>--profile</c>.
    /// </remarks>
    public CommandBuilder Options(params OptionDescriptor[] options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options.AddRange(options);
        return this;
    }

    /// <summary>
    /// Adds a positional argument.
    /// </summary>
    /// <param name="name">The argument name.</param>
    /// <param name="configure">Configures the argument. Omit for one required string operand.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>Arguments are consumed in the order they are added.</remarks>
    public CommandBuilder Argument(string name, Action<ArgumentBuilder>? configure = null)
    {
        var builder = ArgumentBuilder.Create(name);
        configure?.Invoke(builder);
        _arguments.Add(builder.Build());
        return this;
    }

    /// <summary>
    /// Adds already-built arguments, in order.
    /// </summary>
    /// <param name="arguments">The arguments.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Arguments(params ArgumentDescriptor[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        _arguments.AddRange(arguments);
        return this;
    }

    /// <summary>
    /// Adds an inline subcommand.
    /// </summary>
    /// <param name="id">The subcommand's identifier.</param>
    /// <param name="name">The name the user types.</param>
    /// <param name="configure">Configures the subcommand, or <see langword="null"/> for a bare leaf.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>
    /// Inline subcommands make the descriptor a self-contained tree, which is what lets the whole
    /// thing be serialized and executed elsewhere. Use
    /// <see cref="CommandContribution.ParentPath"/> instead when mounting a command underneath
    /// one declared by somebody else.
    /// </remarks>
    /// <remarks>
    /// Spelled out as four overloads with no optional parameters rather than two with them: an
    /// optional parameter added to one of a pair of overloads later silently rebinds calls that
    /// already compile, and a builder is exactly the sort of surface that grows parameters.
    /// </remarks>
    public CommandBuilder Subcommand(CommandId id, string name, Action<CommandBuilder>? configure)
    {
        var builder = Create(id, name);
        configure?.Invoke(builder);
        _subcommands.Add(builder.Build());
        return this;
    }

    /// <summary>
    /// Adds a bare inline subcommand.
    /// </summary>
    /// <param name="id">The subcommand's identifier.</param>
    /// <param name="name">The name the user types.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Subcommand(CommandId id, string name) => Subcommand(id, name, configure: null);

    /// <summary>
    /// Adds an inline subcommand, taking the identifier in its string form.
    /// </summary>
    /// <param name="id">The subcommand's identifier, such as <c>acme.build.wasm</c>.</param>
    /// <param name="name">The name the user types.</param>
    /// <param name="configure">Configures the subcommand. Pass <see langword="null"/> for a bare leaf.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Subcommand(string id, string name, Action<CommandBuilder>? configure)
        => Subcommand(new CommandId(id), name, configure);

    /// <summary>
    /// Adds a bare inline subcommand, taking the identifier in its string form.
    /// </summary>
    /// <param name="id">The subcommand's identifier, such as <c>acme.build.wasm</c>.</param>
    /// <param name="name">The name the user types.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Subcommand(string id, string name) => Subcommand(new CommandId(id), name, configure: null);

    /// <summary>
    /// Adds already-built subcommands.
    /// </summary>
    /// <param name="subcommands">The subcommands.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Subcommands(params CommandDescriptor[] subcommands)
    {
        ArgumentNullException.ThrowIfNull(subcommands);
        _subcommands.AddRange(subcommands);
        return this;
    }

    /// <summary>
    /// Adds a worked example to the <c>EXAMPLES</c> help section.
    /// </summary>
    /// <param name="commandLine">The command line to show, without a shell prompt.</param>
    /// <param name="description">A one-line explanation of what it does.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Example(string commandLine, string? description = null)
    {
        _examples.Add(new ExampleDescriptor { CommandLine = commandLine, Description = description });
        return this;
    }

    /// <summary>Omits this command from help listings while leaving it invocable.</summary>
    /// <returns>The same builder.</returns>
    public CommandBuilder Hidden()
    {
        _visibility = CommandVisibility.Hidden;
        return this;
    }

    /// <summary>
    /// Marks this command deprecated. It stays invocable and warns when used.
    /// </summary>
    /// <param name="message">What to use instead.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Deprecated(string message)
    {
        _visibility = CommandVisibility.Deprecated;
        _deprecationMessage = message;
        return this;
    }

    /// <summary>Records the version in which this command was introduced.</summary>
    /// <param name="version">The version.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Since(string version)
    {
        _since = version;
        return this;
    }

    /// <summary>Places this command in a named group for help and palettes.</summary>
    /// <param name="group">The group name.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Group(string group)
    {
        _group = group;
        return this;
    }

    /// <summary>Sets the relative ordering hint among siblings in the same group.</summary>
    /// <param name="order">The order; lower values come first.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Order(int order)
    {
        _order = order;
        return this;
    }

    /// <summary>Names the stable JSON payload schema returned by this command.</summary>
    /// <param name="payloadType">The payload type name.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder PayloadType(string payloadType)
    {
        _payloadType = payloadType;
        return this;
    }

    /// <summary>Marks this command as read-only for hosts and preflight checks.</summary>
    /// <returns>The same builder.</returns>
    public CommandBuilder ReadOnly()
    {
        _execution = CommandExecutionMode.ReadOnly;
        return this;
    }

    /// <summary>Declares side effects for this command as a whole.</summary>
    /// <param name="effects">The effects.</param>
    /// <returns>The same builder.</returns>
    public CommandBuilder Effects(CommandEffect effects)
    {
        _effects |= effects;
        return this;
    }

    /// <summary>
    /// Carries unrecognized option tokens and excess operands in the parsed values' unparsed
    /// tail instead of reporting them as usage errors.
    /// </summary>
    /// <returns>The same builder.</returns>
    /// <remarks>Use for wrapper commands that forward unknown arguments to another program.</remarks>
    public CommandBuilder AllowUnmatchedTokens()
    {
        _allowUnmatchedTokens = true;
        return this;
    }

    /// <summary>
    /// Attaches a metadata entry, replacing any previous value for the same key.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="value">The value.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>
    /// The extension point for anything this model does not cover — a GUI shell's icon name, a
    /// category, a required capability — that stays serializable.
    /// </remarks>
    public CommandBuilder Metadata(string key, string value)
    {
        ArgumentNullException.ThrowIfNull(key);
        _metadata[key] = value;
        return this;
    }

    /// <summary>
    /// Sets the JSON Schema describing the command's structured <c>data</c> payload.
    /// </summary>
    /// <param name="schemaJson">A JSON object containing the schema.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="schemaJson"/> is <see langword="null"/>.</exception>
    public CommandBuilder OutputSchema(string schemaJson)
    {
        ArgumentNullException.ThrowIfNull(schemaJson);
        _outputSchema = schemaJson;
        return this;
    }

    /// <summary>
    /// Sets the JSON Schema describing the command's structured <c>data</c> payload from
    /// source-generated metadata.
    /// </summary>
    /// <typeparam name="T">The payload type.</typeparam>
    /// <param name="typeInfo">Source-generated metadata for the payload type.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="typeInfo"/> is <see langword="null"/>.</exception>
    public CommandBuilder OutputSchema<T>(System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        _outputSchema = JsonSchemaBuilder.FromTypeInfo(typeInfo).ToJsonString();
        return this;
    }

    /// <summary>
    /// Produces the descriptor.
    /// </summary>
    /// <returns>The command descriptor.</returns>
    public CommandDescriptor Build() => new()
    {
        Id = _id,
        Name = _name,
        Aliases = [.. _aliases],
        Summary = _summary,
        Description = _description,
        Options = [.. _options],
        Arguments = [.. _arguments],
        Subcommands = [.. _subcommands],
        Examples = [.. _examples],
        Visibility = _visibility,
        AllowUnmatchedTokens = _allowUnmatchedTokens,
        DeprecationMessage = _deprecationMessage,
        Since = _since,
        Group = _group,
        Order = _order,
        PayloadType = _payloadType,
        OutputSchema = _outputSchema,
        Execution = _execution,
        Effects = _effects,
        Metadata = _metadata.ToImmutableDictionary(StringComparer.Ordinal),
    };

    /// <summary>
    /// Produces a contribution ready to hand to a registry.
    /// </summary>
    /// <param name="sourceId">Who is contributing the command, conventionally the plugin id.</param>
    /// <param name="parentPath">The route to mount under. Empty mounts at the root.</param>
    /// <returns>The contribution.</returns>
    public CommandContribution ToContribution(string sourceId, params string[] parentPath)
    {
        ArgumentNullException.ThrowIfNull(parentPath);

        return new CommandContribution
        {
            Descriptor = Build(),
            SourceId = sourceId,
            ParentPath = [.. parentPath],
        };
    }

    /// <summary>Builds the descriptor, so that a builder can be used where one is expected.</summary>
    /// <param name="builder">The builder.</param>
    public static implicit operator CommandDescriptor(CommandBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Build();
    }

    /// <summary>Builds the descriptor.</summary>
    /// <returns>The command descriptor.</returns>
    /// <remarks>The named alternative to the implicit conversion, for callers that prefer one.</remarks>
    public CommandDescriptor ToDescriptor() => Build();
}
