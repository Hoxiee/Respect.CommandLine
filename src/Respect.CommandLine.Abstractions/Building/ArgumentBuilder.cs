namespace Respect.CommandLine;

/// <summary>
/// Constructs an <see cref="ArgumentDescriptor"/> fluently.
/// </summary>
/// <remarks>
/// Sugar over the record, and nothing more; see <see cref="OptionBuilder"/> for the reasoning.
/// </remarks>
/// <example>
/// <code>
/// var files = ArgumentBuilder.Create("files")
///     .OfType(ValueTypeRef.Path)
///     .Many()
///     .Summary("The files to process")
///     .Build();
/// </code>
/// </example>
public sealed class ArgumentBuilder
{
    private readonly string _name;
    private readonly List<string> _allowedValues = [];
    private string? _summary;
    private string? _description;
    private ValueTypeRef _valueType = ValueTypeRef.String;
    private Arity _arity = Arity.ExactlyOne;
    private string? _valueName;
    private string? _defaultValue;
    private CompletionHint? _completion;
    private string? _since;
    private bool _secret;
    private CommandEffect _effects;

    private ArgumentBuilder(string name) => _name = name;

    /// <summary>
    /// Starts building a positional argument.
    /// </summary>
    /// <param name="name">The name used in help and as the key in <see cref="IParsedValues"/>.</param>
    /// <returns>The builder.</returns>
    public static ArgumentBuilder Create(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return new ArgumentBuilder(name);
    }

    /// <summary>Sets the one-line help text.</summary>
    /// <param name="summary">The text.</param>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder Summary(string summary)
    {
        _summary = summary;
        return this;
    }

    /// <summary>Sets the longer description used by reference documentation.</summary>
    /// <param name="description">The text.</param>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder Description(string description)
    {
        _description = description;
        return this;
    }

    /// <summary>Sets the type each operand converts to.</summary>
    /// <param name="valueType">The type.</param>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder OfType(ValueTypeRef valueType)
    {
        _valueType = valueType;
        return this;
    }

    /// <summary>Requires exactly one operand. The default.</summary>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder Required()
    {
        _arity = Arity.ExactlyOne;
        return this;
    }

    /// <summary>Makes this argument optional.</summary>
    /// <returns>The same builder.</returns>
    /// <remarks>
    /// Every argument after an optional one must also be optional; validation enforces that,
    /// because otherwise a given operand count would not map onto a unique assignment.
    /// </remarks>
    public ArgumentBuilder Optional()
    {
        _arity = Arity.ZeroOrOne;
        return this;
    }

    /// <summary>
    /// Makes this argument absorb several operands.
    /// </summary>
    /// <param name="minimum">The fewest operands accepted. Pass <c>0</c> to make it optional.</param>
    /// <param name="maximum">The most operands accepted.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>Only the last argument of a command may be variadic.</remarks>
    public ArgumentBuilder Many(int minimum = 1, int maximum = Arity.Unbounded)
    {
        _arity = new Arity(minimum, maximum);
        return this;
    }

    /// <summary>Sets the arity directly.</summary>
    /// <param name="arity">The number of operands consumed.</param>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder WithArity(Arity arity)
    {
        _arity = arity;
        return this;
    }

    /// <summary>Sets the placeholder shown in the synopsis, such as <c>FILE</c>.</summary>
    /// <param name="valueName">The placeholder.</param>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder ValueName(string valueName)
    {
        _valueName = valueName;
        return this;
    }

    /// <summary>Sets the default value, in its unparsed string form.</summary>
    /// <param name="defaultValue">The default.</param>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder Default(string defaultValue)
    {
        _defaultValue = defaultValue;
        return this;
    }

    /// <summary>Sets the default value from a typed one, formatted the way this argument parses.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The default. <see langword="null"/> leaves the argument without one.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>
    /// Writes the form the converter for this argument's value type reads back — invariant culture,
    /// round-trippable dates, lower-case <c>true</c> — rather than whatever the calling machine's
    /// locale would produce. See <see cref="OptionBuilder.Default{T}(T)"/>.
    /// </remarks>
    public ArgumentBuilder Default<T>(T value)
    {
        _defaultValue = DefaultValueText.From(value);
        return this;
    }

    /// <summary>Restricts the argument to a closed set of values.</summary>
    /// <param name="values">The acceptable values.</param>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder AllowedValues(params string[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _allowedValues.AddRange(values);
        return this;
    }

    /// <summary>Sets the completion hint.</summary>
    /// <param name="completion">The hint.</param>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder Completion(CompletionHint completion)
    {
        _completion = completion;
        return this;
    }

    /// <summary>Completes this argument as a filename.</summary>
    /// <param name="filePattern">An optional glob, such as <c>*.csproj</c>.</param>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder CompletesFiles(string? filePattern = null)
        => Completion(new CompletionHint { Kind = CompletionKind.File, FilePattern = filePattern });

    /// <summary>Completes this argument as a directory name.</summary>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder CompletesDirectories()
        => Completion(new CompletionHint { Kind = CompletionKind.Directory });

    /// <summary>Completes this argument through a named provider the host registered.</summary>
    /// <param name="providerName">The provider's name, as <c>ICompletionProvider.Name</c> reports it.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="providerName"/> is blank.</exception>
    /// <remarks>See <see cref="OptionBuilder.CompletesWith(string)"/> for why a blank name is refused here.</remarks>
    public ArgumentBuilder CompletesWith(string providerName)
    {
        ArgumentNullException.ThrowIfNull(providerName);

        if (string.IsNullOrWhiteSpace(providerName))
        {
            throw new ArgumentException(
                "A completion provider name cannot be blank.", nameof(providerName));
        }

        return Completion(new CompletionHint { Kind = CompletionKind.Custom, Provider = providerName });
    }

    /// <summary>Records the version in which this argument was introduced.</summary>
    /// <param name="version">The version.</param>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder Since(string version)
    {
        _since = version;
        return this;
    }

    /// <summary>Marks the argument's value as secret so rendered output and completion redact it.</summary>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder Secret()
    {
        _secret = true;
        return this;
    }

    /// <summary>Declares side effects associated with supplying this argument.</summary>
    /// <param name="effects">The effects.</param>
    /// <returns>The same builder.</returns>
    public ArgumentBuilder Effects(CommandEffect effects)
    {
        _effects |= effects;
        return this;
    }

    /// <summary>
    /// Produces the descriptor.
    /// </summary>
    /// <returns>The argument descriptor.</returns>
    public ArgumentDescriptor Build() => new()
    {
        Name = _name,
        Summary = _summary,
        Description = _description,
        ValueType = _valueType,
        Arity = _arity,
        ValueName = _valueName,
        DefaultValue = _defaultValue,
        AllowedValues = [.. _allowedValues],
        Completion = _completion,
        Since = _since,
        Secret = _secret,
        Effects = _effects,
    };

    /// <summary>Builds the descriptor, so that a builder can be used where one is expected.</summary>
    /// <param name="builder">The builder.</param>
    public static implicit operator ArgumentDescriptor(ArgumentBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Build();
    }

    /// <summary>Builds the descriptor.</summary>
    /// <returns>The argument descriptor.</returns>
    /// <remarks>The named alternative to the implicit conversion, for callers that prefer one.</remarks>
    public ArgumentDescriptor ToDescriptor() => Build();
}
