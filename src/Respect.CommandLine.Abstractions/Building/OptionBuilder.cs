namespace Respect.CommandLine;

/// <summary>
/// Constructs an <see cref="OptionDescriptor"/> fluently.
/// </summary>
/// <remarks>
/// <para>
/// Sugar over the record, and nothing more: every method sets one field, and
/// <see cref="Build"/> hands back a plain <see cref="OptionDescriptor"/>. Nothing is validated
/// here — <see cref="DescriptorValidator"/> is the one place that decides what is legal, so
/// that a descriptor written by hand and one written through this builder are held to exactly
/// the same rules.
/// </para>
/// <para>
/// The value-shape methods — <see cref="Takes"/>, <see cref="TakesOptional"/>,
/// <see cref="TakesMany"/> — set the arity and the value type together, because those two
/// fields have to agree and setting them apart is the easiest way to get an option wrong. An
/// option that is never told otherwise is a boolean flag.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var output = OptionBuilder.Create("output")
///     .Short('o')
///     .Takes(ValueTypeRef.Path)
///     .ValueName("DIR")
///     .Summary("Write generated files to DIR")
///     .Build();
/// </code>
/// </example>
public sealed class OptionBuilder
{
    private readonly string _name;
    private readonly List<string> _aliases = [];
    private readonly List<string> _allowedValues = [];
    private readonly List<string> _conflictsWith = [];
    private readonly List<string> _dependsOn = [];
    private char? _short;
    private string? _summary;
    private string? _description;
    private ValueTypeRef _valueType = ValueTypeRef.Boolean;
    private Arity _arity = Arity.Zero;
    private bool _repeatable;
    private string? _valueName;
    private string? _defaultValue;
    private bool _required;
    private bool _hidden;
    private bool _secret;
    private CommandEffect _effects;
    private bool _recursive;
    private string? _environmentVariable;
    private bool _supportsNegation;
    private CompletionHint? _completion;
    private string? _since;

    private OptionBuilder(string name) => _name = name;

    /// <summary>
    /// Starts building an option.
    /// </summary>
    /// <param name="name">The canonical long name, without leading dashes.</param>
    /// <returns>The builder.</returns>
    public static OptionBuilder Create(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return new OptionBuilder(name);
    }

    /// <summary>Sets the single-character short name.</summary>
    /// <param name="shortName">The character, without the leading dash.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder Short(char shortName)
    {
        _short = shortName;
        return this;
    }

    /// <summary>Adds additional long names that resolve to this option.</summary>
    /// <param name="aliases">The names, without leading dashes.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder Alias(params string[] aliases)
    {
        ArgumentNullException.ThrowIfNull(aliases);
        _aliases.AddRange(aliases);
        return this;
    }

    /// <summary>Sets the one-line help text.</summary>
    /// <param name="summary">The text.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder Summary(string summary)
    {
        _summary = summary;
        return this;
    }

    /// <summary>Sets the longer description used by reference documentation.</summary>
    /// <param name="description">The text.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder Description(string description)
    {
        _description = description;
        return this;
    }

    /// <summary>
    /// Makes this option take exactly one value, as in <c>--output DIR</c>.
    /// </summary>
    /// <param name="valueType">The type each value converts to.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder Takes(ValueTypeRef valueType)
    {
        _valueType = valueType;
        _arity = Arity.ExactlyOne;
        return this;
    }

    /// <summary>
    /// Makes this option's value optional, as in <c>--pager[=WHEN]</c>.
    /// </summary>
    /// <param name="valueType">The type each value converts to.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>
    /// An optional value is only ever read from the attached form. See
    /// <see cref="Arity.ZeroOrOne"/> for why a separate token is never consumed.
    /// </remarks>
    public OptionBuilder TakesOptional(ValueTypeRef valueType)
    {
        _valueType = valueType;
        _arity = Arity.ZeroOrOne;
        return this;
    }

    /// <summary>
    /// Makes a single occurrence of this option consume several values, as in
    /// <c>--files a b c</c>.
    /// </summary>
    /// <param name="valueType">The type each value converts to.</param>
    /// <param name="minimum">The fewest values one occurrence accepts.</param>
    /// <param name="maximum">The most values one occurrence accepts.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>
    /// This is not the same as <see cref="Repeatable"/>. Use this for one occurrence taking
    /// many values, and <see cref="Repeatable"/> for many occurrences each taking one.
    /// </remarks>
    public OptionBuilder TakesMany(ValueTypeRef valueType, int minimum = 1, int maximum = Arity.Unbounded)
    {
        _valueType = valueType;
        _arity = new Arity(minimum, maximum);
        return this;
    }

    /// <summary>
    /// Sets the value type without touching the arity.
    /// </summary>
    /// <param name="valueType">The type each value converts to.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>
    /// An escape hatch for shapes the <c>Takes…</c> methods do not cover. Prefer those, which
    /// keep the arity and the type consistent.
    /// </remarks>
    public OptionBuilder OfType(ValueTypeRef valueType)
    {
        _valueType = valueType;
        return this;
    }

    /// <summary>
    /// Sets the arity without touching the value type.
    /// </summary>
    /// <param name="arity">The arity of a single occurrence.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>An escape hatch; see <see cref="OfType"/>.</remarks>
    public OptionBuilder WithArity(Arity arity)
    {
        _arity = arity;
        return this;
    }

    /// <summary>
    /// Allows the option to appear more than once, accumulating every occurrence.
    /// </summary>
    /// <returns>The same builder.</returns>
    /// <remarks>
    /// On a flag this gives a countable option such as <c>-vvv</c>. Without it, a repeated
    /// option keeps only its last occurrence.
    /// </remarks>
    public OptionBuilder Repeatable()
    {
        _repeatable = true;
        return this;
    }

    /// <summary>Sets the placeholder shown for the value in help, such as <c>DIR</c>.</summary>
    /// <param name="valueName">The placeholder.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder ValueName(string valueName)
    {
        _valueName = valueName;
        return this;
    }

    /// <summary>Sets the default value, in its unparsed string form.</summary>
    /// <param name="defaultValue">The default.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder Default(string defaultValue)
    {
        _defaultValue = defaultValue;
        return this;
    }

    /// <summary>Sets the default value from a typed one, formatted the way this option parses.</summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The default. <see langword="null"/> leaves the option without one.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>
    /// The string overload asks the caller to format the value, and the format that matters is not
    /// the caller's: it is whatever the converter for this option's value type reads back. This
    /// overload writes that form — invariant culture, round-trippable dates, lower-case
    /// <c>true</c> — so that <c>.Default(3.5)</c> means 3.5 on every machine rather than 35 on the
    /// ones that write a comma.
    /// </remarks>
    public OptionBuilder Default<T>(T value)
    {
        _defaultValue = DefaultValueText.From(value);
        return this;
    }

    /// <summary>Makes omitting this option an error.</summary>
    /// <returns>The same builder.</returns>
    public OptionBuilder Required()
    {
        _required = true;
        return this;
    }

    /// <summary>Omits this option from help listings.</summary>
    /// <returns>The same builder.</returns>
    public OptionBuilder Hidden()
    {
        _hidden = true;
        return this;
    }

    /// <summary>Marks the option's value as secret so rendered output and completion redact it.</summary>
    /// <returns>The same builder.</returns>
    public OptionBuilder Secret()
    {
        _secret = true;
        return this;
    }

    /// <summary>Declares side effects associated with supplying this option.</summary>
    /// <param name="effects">The effects.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder Effects(CommandEffect effects)
    {
        _effects |= effects;
        return this;
    }

    /// <summary>Makes this option available on every descendant command as well.</summary>
    /// <returns>The same builder.</returns>
    public OptionBuilder Recursive()
    {
        _recursive = true;
        return this;
    }

    /// <summary>
    /// Consults an environment variable when the option is absent from the command line.
    /// </summary>
    /// <param name="variableName">The variable name.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder FromEnvironment(string variableName)
    {
        _environmentVariable = variableName;
        return this;
    }

    /// <summary>
    /// Restricts the option to a closed set of values.
    /// </summary>
    /// <param name="values">The acceptable values.</param>
    /// <returns>The same builder.</returns>
    /// <remarks>This is how a choice is expressed; there is no enum type in the model.</remarks>
    public OptionBuilder AllowedValues(params string[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _allowedValues.AddRange(values);
        return this;
    }

    /// <summary>Declares options that must not be supplied alongside this one.</summary>
    /// <param name="optionNames">The option names.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder ConflictsWith(params string[] optionNames)
    {
        ArgumentNullException.ThrowIfNull(optionNames);
        _conflictsWith.AddRange(optionNames);
        return this;
    }

    /// <summary>Declares options that must also be supplied when this one is.</summary>
    /// <param name="optionNames">The option names.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder DependsOn(params string[] optionNames)
    {
        ArgumentNullException.ThrowIfNull(optionNames);
        _dependsOn.AddRange(optionNames);
        return this;
    }

    /// <summary>
    /// Accepts <c>--no-<em>name</em></c> as an explicit negation.
    /// </summary>
    /// <returns>The same builder.</returns>
    public OptionBuilder Negatable()
    {
        _supportsNegation = true;
        return this;
    }

    /// <summary>Sets the completion hint.</summary>
    /// <param name="completion">The hint.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder Completion(CompletionHint completion)
    {
        _completion = completion;
        return this;
    }

    /// <summary>Completes this option's value as a filename.</summary>
    /// <param name="filePattern">An optional glob, such as <c>*.csproj</c>.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder CompletesFiles(string? filePattern = null)
        => Completion(new CompletionHint { Kind = CompletionKind.File, FilePattern = filePattern });

    /// <summary>Completes this option's value as a directory name.</summary>
    /// <returns>The same builder.</returns>
    public OptionBuilder CompletesDirectories()
        => Completion(new CompletionHint { Kind = CompletionKind.Directory });

    /// <summary>Completes this option's value through a named provider the host registered.</summary>
    /// <param name="providerName">The provider's name, as <c>ICompletionProvider.Name</c> reports it.</param>
    /// <returns>The same builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="providerName"/> is blank.</exception>
    /// <remarks>
    /// The shorthand for the one completion kind that needs a second half: a name here and a
    /// provider under that name in the host, which is the only way a descriptor can offer values it
    /// cannot state — branches, container names, anything that has to be looked up. A blank name is
    /// refused rather than stored because it can never match a provider, and the symptom of a hint
    /// that matches nothing is a Tab key that quietly does nothing at all. <c>CompletionService</c>
    /// refuses a nameless provider for the same reason, from the other side.
    /// </remarks>
    public OptionBuilder CompletesWith(string providerName)
    {
        ArgumentNullException.ThrowIfNull(providerName);

        if (string.IsNullOrWhiteSpace(providerName))
        {
            throw new ArgumentException(
                "A completion provider name cannot be blank.", nameof(providerName));
        }

        return Completion(new CompletionHint { Kind = CompletionKind.Custom, Provider = providerName });
    }

    /// <summary>Records the version in which this option was introduced.</summary>
    /// <param name="version">The version.</param>
    /// <returns>The same builder.</returns>
    public OptionBuilder Since(string version)
    {
        _since = version;
        return this;
    }

    /// <summary>
    /// Produces the descriptor.
    /// </summary>
    /// <returns>The option descriptor.</returns>
    public OptionDescriptor Build() => new()
    {
        Name = _name,
        Aliases = [.. _aliases],
        Short = _short,
        Summary = _summary,
        Description = _description,
        ValueType = _valueType,
        Arity = _arity,
        Repeatable = _repeatable,
        ValueName = _valueName,
        DefaultValue = _defaultValue,
        Required = _required,
        Hidden = _hidden,
        Secret = _secret,
        Effects = _effects,
        Recursive = _recursive,
        EnvironmentVariable = _environmentVariable,
        AllowedValues = [.. _allowedValues],
        ConflictsWith = [.. _conflictsWith],
        DependsOn = [.. _dependsOn],
        SupportsNegation = _supportsNegation,
        Completion = _completion,
        Since = _since,
    };

    /// <summary>Builds the descriptor, so that a builder can be used where one is expected.</summary>
    /// <param name="builder">The builder.</param>
    public static implicit operator OptionDescriptor(OptionBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.Build();
    }

    /// <summary>Builds the descriptor.</summary>
    /// <returns>The option descriptor.</returns>
    /// <remarks>The named alternative to the implicit conversion, for callers that prefer one.</remarks>
    public OptionDescriptor ToDescriptor() => Build();
}
