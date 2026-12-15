namespace Respect.CommandLine.Typed;

/// <summary>
/// Marks a partial class or record as a typed command declaration.
/// </summary>
/// <remarks>
/// The source generator emits the static <see cref="ITypedCommand{TArgs}"/> implementation for
/// the marked type. The type must be a non-generic partial class or record and must be
/// declared <c>partial</c> in every part.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class CommandAttribute : Attribute
{
    /// <summary>Initializes the attribute with a command identifier.</summary>
    /// <param name="id">The stable, dot-separated command identifier, such as <c>acme.build</c>.</param>
    public CommandAttribute(string id)
    {
        Id = id;
    }

    /// <summary>Initializes the attribute with a command identifier and a user-facing name.</summary>
    /// <param name="id">The stable, dot-separated command identifier, such as <c>acme.build</c>.</param>
    /// <param name="name">The command name the user types, such as <c>build</c>.</param>
    public CommandAttribute(string id, string name)
    {
        Id = id;
        Name = name;
    }

    /// <summary>Gets the stable command identifier.</summary>
    public string Id { get; }

    /// <summary>Gets or sets the user-facing command name; defaults to the last identifier segment.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets alternative names that invoke the command.</summary>
    public string[]? Aliases { get; set; }

    /// <summary>Gets or sets the one-line description shown in command listings.</summary>
    public string? Summary { get; set; }

    /// <summary>Gets or sets the longer description shown in help.</summary>
    public string? Description { get; set; }

    /// <summary>Gets or sets the version in which the command was introduced.</summary>
    public string? Since { get; set; }

    /// <summary>Gets or sets a value indicating whether the command is omitted from help listings.</summary>
    public bool Hidden { get; set; }

    /// <summary>Gets or sets the deprecation notice shown when the command is invoked.</summary>
    public string? Deprecated { get; set; }

    /// <summary>Gets or sets a value indicating whether unmatched tokens are accepted.</summary>
    public bool AllowUnmatchedTokens { get; set; }

    /// <summary>Gets or sets the optional help group or category.</summary>
    public string? Group { get; set; }

    /// <summary>Gets or sets the relative ordering hint among sibling commands.</summary>
    public int Order { get; set; }

    /// <summary>Gets or sets the machine payload type name returned by the command.</summary>
    public string? PayloadType { get; set; }

    /// <summary>
    /// Gets or sets the CLR type whose public properties describe the command's structured
    /// <c>data</c> payload. The generator emits a JSON Schema for it as the descriptor's
    /// <c>OutputSchema</c>, using camelCase names and honoring <c>[JsonPropertyName]</c> and
    /// <c>[JsonIgnore]</c>.
    /// </summary>
    public Type? OutputType { get; set; }

    /// <summary>Gets or sets a value indicating whether the command only reads state.</summary>
    public bool ReadOnly { get; set; }

    /// <summary>Gets or sets the side effects declared for the command as a whole.</summary>
    public CommandEffect Effects { get; set; }

    /// <summary>Gets or sets simple worked example command lines, without descriptions.</summary>
    public string[]? Examples { get; set; }
}

/// <summary>
/// Declares an option that consumes a value on a typed command.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public class OptionAttribute : Attribute
{
    /// <summary>Initializes an option whose descriptor name is derived from the property name.</summary>
    public OptionAttribute()
    {
    }

    /// <summary>Initializes an option with an explicit descriptor name.</summary>
    /// <param name="name">The canonical long option name, without leading dashes.</param>
    public OptionAttribute(string name)
    {
        Name = name;
    }

    /// <summary>Gets or sets the canonical long option name, without leading dashes.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the single-character short name, or <c>'\0'</c> for none.</summary>
    public char Short { get; set; }

    /// <summary>Gets or sets additional long names that resolve to this option.</summary>
    public string[]? Aliases { get; set; }

    /// <summary>Gets or sets the one-line help text.</summary>
    public string? Summary { get; set; }

    /// <summary>Gets or sets the longer description used by reference documentation.</summary>
    public string? Description { get; set; }

    /// <summary>Gets or sets the placeholder shown for the value in help.</summary>
    public string? ValueName { get; set; }

    /// <summary>Gets or sets the declared default, in its unparsed string form.</summary>
    public string? Default { get; set; }

    /// <summary>Gets or sets a value indicating whether omitting the option is an error.</summary>
    public bool Required { get; set; }

    /// <summary>Gets or sets a value indicating whether the option is omitted from help listings.</summary>
    public bool Hidden { get; set; }

    /// <summary>Gets or sets a value indicating whether the option is inherited by descendant commands.</summary>
    public bool Recursive { get; set; }

    /// <summary>Gets or sets the environment variable consulted when the option is absent.</summary>
    public string? EnvironmentVariable { get; set; }

    /// <summary>Gets or sets the closed set of acceptable values.</summary>
    public string[]? AllowedValues { get; set; }

    /// <summary>Gets or sets the names of options that must not be supplied alongside this one.</summary>
    public string[]? ConflictsWith { get; set; }

    /// <summary>Gets or sets the names of options that must also be supplied alongside this one.</summary>
    public string[]? DependsOn { get; set; }

    /// <summary>Gets or sets a value indicating whether <c>--no-name</c> is accepted as a negation.</summary>
    public bool Negatable { get; set; }

    /// <summary>Gets or sets a value indicating whether the option's value is secret.</summary>
    public bool Secret { get; set; }

    /// <summary>Gets or sets the side effects declared for supplying this option.</summary>
    public CommandEffect Effects { get; set; }

    /// <summary>Gets or sets the declarative completion kind for the option's value.</summary>
    public CompletionKind Completion { get; set; }

    /// <summary>Gets or sets a completion provider type for the option's value.</summary>
    public Type? CompletionProvider { get; set; }

    /// <summary>Gets or sets a value converter type for the option's value.</summary>
    public Type? ValueConverter { get; set; }

    /// <summary>Gets or sets an explicit descriptor value type name, such as <c>path</c>.</summary>
    public string? ValueType { get; set; }

    /// <summary>Gets or sets the version in which the option was introduced.</summary>
    public string? Since { get; set; }
}

/// <summary>
/// Declares a boolean flag on a typed command.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class FlagAttribute : OptionAttribute
{
    /// <summary>Initializes a flag whose descriptor name is derived from the property name.</summary>
    public FlagAttribute()
    {
    }

    /// <summary>Initializes a flag with an explicit descriptor name.</summary>
    /// <param name="name">The canonical long flag name, without leading dashes.</param>
    public FlagAttribute(string name)
        : base(name)
    {
    }
}

/// <summary>
/// Declares a positional operand on a typed command.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class ArgumentAttribute : Attribute
{
    /// <summary>Initializes an argument whose descriptor name is derived from the property name.</summary>
    public ArgumentAttribute()
    {
    }

    /// <summary>Initializes an argument with an explicit descriptor name.</summary>
    /// <param name="name">The argument name used in help and bound values.</param>
    public ArgumentAttribute(string name)
    {
        Name = name;
    }

    /// <summary>Gets or sets the argument name used in help and bound values.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets a value indicating whether at least one operand must be supplied.</summary>
    public bool Required { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether the argument absorbs multiple operands.</summary>
    public bool Variadic { get; set; }

    /// <summary>Gets or sets the maximum number of operands; zero means unbounded.</summary>
    public int MaxValues { get; set; }

    /// <summary>Gets or sets the placeholder shown in the synopsis.</summary>
    public string? ValueName { get; set; }

    /// <summary>Gets or sets the declared default, in its unparsed string form.</summary>
    public string? Default { get; set; }

    /// <summary>Gets or sets the closed set of acceptable values.</summary>
    public string[]? AllowedValues { get; set; }

    /// <summary>Gets or sets the declarative completion kind for the argument's value.</summary>
    public CompletionKind Completion { get; set; }

    /// <summary>Gets or sets a completion provider type for the argument's value.</summary>
    public Type? CompletionProvider { get; set; }

    /// <summary>Gets or sets a value converter type for the argument's value.</summary>
    public Type? ValueConverter { get; set; }

    /// <summary>Gets or sets an explicit descriptor value type name, such as <c>path</c>.</summary>
    public string? ValueType { get; set; }

    /// <summary>Gets or sets the one-line help text.</summary>
    public string? Summary { get; set; }

    /// <summary>Gets or sets the longer description used by reference documentation.</summary>
    public string? Description { get; set; }

    /// <summary>Gets or sets the version in which the argument was introduced.</summary>
    public string? Since { get; set; }

    /// <summary>Gets or sets a value indicating whether the argument's value is secret.</summary>
    public bool Secret { get; set; }

    /// <summary>Gets or sets the side effects declared for supplying this argument.</summary>
    public CommandEffect Effects { get; set; }
}

/// <summary>
/// Binds every unparsed token to a property on a typed command.
/// </summary>
/// <remarks>
/// The target property must be <c>string[]</c>, <c>IReadOnlyList&lt;string&gt;</c>, or
/// <c>ImmutableArray&lt;string&gt;</c>. Combine with
/// <see cref="CommandAttribute.AllowUnmatchedTokens"/> to also collect unknown options and
/// excess operands before the <c>--</c> separator.
/// </remarks>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class PassthroughAttribute : Attribute
{
}

/// <summary>
/// Declares a declarative completion hint on an option, flag, or argument.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class CompletionAttribute : Attribute
{
    /// <summary>Initializes a completion hint of the given kind.</summary>
    /// <param name="kind">The completion kind.</param>
    public CompletionAttribute(CompletionKind kind)
    {
        Kind = kind;
    }

    /// <summary>Initializes a value-list completion hint.</summary>
    /// <param name="kind">The completion kind.</param>
    /// <param name="values">The fixed candidates used when <paramref name="kind"/> is <see cref="CompletionKind.Values"/>.</param>
    public CompletionAttribute(CompletionKind kind, params string[] values)
    {
        Kind = kind;
        Values = values;
    }

    /// <summary>Gets the completion kind.</summary>
    public CompletionKind Kind { get; }

    /// <summary>Gets or sets the fixed candidates for <see cref="CompletionKind.Values"/>.</summary>
    public string[]? Values { get; set; }

    /// <summary>Gets or sets the filename pattern for <see cref="CompletionKind.File"/>.</summary>
    public string? FilePattern { get; set; }

    /// <summary>Gets or sets the provider name for <see cref="CompletionKind.Custom"/>.</summary>
    public string? Provider { get; set; }
}

/// <summary>
/// Names an <see cref="ICompletionProvider"/> type used to complete a value.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class CompletionProviderAttribute : Attribute
{
    /// <summary>Initializes the attribute with the provider type.</summary>
    /// <param name="providerType">A type with an accessible parameterless constructor implementing <see cref="ICompletionProvider"/>.</param>
    public CompletionProviderAttribute(Type providerType)
    {
        ProviderType = providerType;
    }

    /// <summary>Gets the provider type.</summary>
    public Type ProviderType { get; }
}

/// <summary>
/// Names an <see cref="IValueConverter"/> type used to convert a value.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
public sealed class ValueConverterAttribute : Attribute
{
    /// <summary>Initializes the attribute with the converter type.</summary>
    /// <param name="converterType">A type with an accessible parameterless constructor implementing <see cref="IValueConverter"/>.</param>
    public ValueConverterAttribute(Type converterType)
    {
        ConverterType = converterType;
    }

    /// <summary>Gets the converter type.</summary>
    public Type ConverterType { get; }
}

/// <summary>
/// Overrides the command-line token of an enum member.
/// </summary>
[AttributeUsage(AttributeTargets.Field, AllowMultiple = false, Inherited = false)]
public sealed class ValueAttribute : Attribute
{
    /// <summary>Initializes the attribute with the token spelling.</summary>
    /// <param name="value">The token accepted for the enum member.</param>
    public ValueAttribute(string value)
    {
        Value = value;
    }

    /// <summary>Gets the token accepted for the enum member.</summary>
    public string Value { get; }
}

/// <summary>
/// Adds a worked example to a typed command.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class ExampleAttribute : Attribute
{
    /// <summary>Initializes the attribute with an example command line.</summary>
    /// <param name="commandLine">The example command line, without a leading shell prompt.</param>
    public ExampleAttribute(string commandLine)
    {
        CommandLine = commandLine;
    }

    /// <summary>Gets the example command line.</summary>
    public string CommandLine { get; }

    /// <summary>Gets or sets a one-line explanation of what the example does.</summary>
    public string? Description { get; set; }
}
