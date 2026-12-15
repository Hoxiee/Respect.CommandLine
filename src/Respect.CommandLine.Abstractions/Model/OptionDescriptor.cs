using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// The declaration of a single option, following POSIX short-option and GNU long-option
/// conventions.
/// </summary>
/// <remarks>
/// <para>
/// This is pure data: no delegates, no <see cref="System.Type"/>, nothing that ties the
/// declaration to the process that will execute the command.
/// </para>
/// <para>
/// Names are stored <em>without</em> leading dashes. <see cref="Name"/> is
/// <c>output-dir</c>, never <c>--output-dir</c>; renderers add the dashes. This removes the
/// question of whether a stored name is already prefixed, and lets validation reject a
/// name that merely looks like a prefixed one.
/// </para>
/// </remarks>
public sealed record OptionDescriptor
{
    private readonly ImmutableArray<string> _aliases = [];
    private readonly ImmutableArray<string> _allowedValues = [];
    private readonly ImmutableArray<string> _conflictsWith = [];
    private readonly ImmutableArray<string> _dependsOn = [];
    private readonly ValueTypeRef _valueType = ValueTypeRef.Boolean;

    /// <summary>
    /// Gets the canonical long name, without leading dashes.
    /// </summary>
    /// <remarks>
    /// Must match <c>[a-z0-9][a-z0-9-]*</c>. This is also the key used to read the value
    /// from <see cref="IParsedValues"/>, and the name referenced by
    /// <see cref="ConflictsWith"/> and <see cref="DependsOn"/>.
    /// </remarks>
    public required string Name { get; init; }

    /// <summary>
    /// Gets additional long names that resolve to this option, without leading dashes.
    /// </summary>
    /// <remarks>
    /// Aliases are matched exactly and take part in abbreviation resolution, but generated
    /// help lists only <see cref="Name"/> and <see cref="Short"/>.
    /// </remarks>
    public ImmutableArray<string> Aliases
    {
        get => _aliases;
        init => _aliases = value.OrEmpty();
    }

    /// <summary>Gets the single-character short name, without the leading dash.</summary>
    /// <remarks>Must be an ASCII letter or digit so that short-option bundling stays unambiguous.</remarks>
    public char? Short { get; init; }

    /// <summary>Gets a one-line description for the <c>OPTIONS</c> help section.</summary>
    public string? Summary { get; init; }

    /// <summary>Gets a longer description used by reference documentation.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the name of the type each value is converted to. Defaults to <c>bool</c>.</summary>
    /// <remarks>
    /// The default is applied by the setter as well as by the field initializer. A deserializer
    /// assigns every member, including the ones the JSON left out, so an initializer alone would
    /// not survive a round trip — see <see cref="CommandModelJson"/>.
    /// </remarks>
    public ValueTypeRef ValueType
    {
        get => _valueType;
        init => _valueType = value.IsUnspecified ? ValueTypeRef.Boolean : value;
    }

    /// <summary>
    /// Gets how many values a single occurrence of this option consumes. Defaults to
    /// <see cref="Arity.Zero"/>, making an option a flag unless stated otherwise.
    /// </summary>
    /// <remarks>
    /// A flag arity requires <see cref="ValueType"/> to be <c>bool</c>; validation rejects
    /// any other combination rather than silently ignoring the type.
    /// </remarks>
    public Arity Arity { get; init; } = Arity.Zero;

    /// <summary>
    /// Gets a value indicating whether the option may appear more than once.
    /// </summary>
    /// <remarks>
    /// When <see langword="false"/> the last occurrence wins, which is the long-standing GNU
    /// behaviour and what users expect from <c>--output</c>. When <see langword="true"/> every
    /// occurrence is accumulated, which is what <c>--include</c> needs; combined with
    /// <see cref="Arity.Zero"/> it gives a countable flag such as <c>-vvv</c>.
    /// </remarks>
    public bool Repeatable { get; init; }

    /// <summary>
    /// Gets the placeholder shown for the value in help, such as <c>DIR</c>.
    /// </summary>
    /// <remarks>Defaults to the upper-cased <see cref="Name"/> when not set.</remarks>
    public string? ValueName { get; init; }

    /// <summary>
    /// Gets the default value, in its unparsed string form.
    /// </summary>
    /// <remarks>
    /// Stored as a string, and converted only if it is actually needed, so that a descriptor
    /// carrying a default stays serializable and free of typed state.
    /// </remarks>
    public string? DefaultValue { get; init; }

    /// <summary>Gets a value indicating whether omitting this option is an error.</summary>
    public bool Required { get; init; }

    /// <summary>Gets a value indicating whether this option is omitted from help listings.</summary>
    public bool Hidden { get; init; }

    /// <summary>Gets a value indicating whether this option's value is secret and must be redacted.</summary>
    public bool Secret { get; init; }

    /// <summary>Gets the side effects associated with supplying this option.</summary>
    public CommandEffect Effects { get; init; }

    /// <summary>
    /// Gets a value indicating whether descendant commands inherit this option.
    /// </summary>
    /// <remarks>
    /// A recursive option is accepted by this command and every command below it. A descendant's
    /// own declaration of the same spelling wins, and an inherited declaration wins over a host
    /// global one, matching the usual most-specific-declaration rule.
    /// </remarks>
    public bool Recursive { get; init; }

    /// <summary>
    /// Gets the environment variable consulted when the option is absent from the command line.
    /// </summary>
    /// <remarks>
    /// Part of the precedence chain recommended by the Command Line Interface Guidelines:
    /// command line, then environment variable, then configuration, then
    /// <see cref="DefaultValue"/>.
    /// </remarks>
    public string? EnvironmentVariable { get; init; }

    /// <summary>
    /// Gets the closed set of acceptable values, or empty when any value is accepted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is how a choice is expressed. There is no enum type in the model, because a CLR
    /// enum would put a <see cref="System.Type"/> reference into a descriptor that is meant
    /// to survive serialization.
    /// </para>
    /// <para>
    /// A vocabulary, not a spelling test: membership is decided without regard to case, and the
    /// value that binds is the declared spelling — so a handler always sees the form written here,
    /// whatever case the user typed.
    /// </para>
    /// </remarks>
    public ImmutableArray<string> AllowedValues
    {
        get => _allowedValues;
        init => _allowedValues = value.OrEmpty();
    }

    /// <summary>
    /// Gets the names of options that must not be supplied alongside this one.
    /// </summary>
    public ImmutableArray<string> ConflictsWith
    {
        get => _conflictsWith;
        init => _conflictsWith = value.OrEmpty();
    }

    /// <summary>
    /// Gets the names of options that must also be supplied when this one is.
    /// </summary>
    public ImmutableArray<string> DependsOn
    {
        get => _dependsOn;
        init => _dependsOn = value.OrEmpty();
    }

    /// <summary>
    /// Gets a value indicating whether <c>--no-<em>name</em></c> is accepted as an explicit
    /// negation.
    /// </summary>
    /// <remarks>Only meaningful for a flag, and validation enforces that.</remarks>
    public bool SupportsNegation { get; init; }

    /// <summary>Gets the completion hint for this option's value.</summary>
    public CompletionHint? Completion { get; init; }

    /// <summary>Gets the version in which this option was introduced, for documentation.</summary>
    public string? Since { get; init; }

    /// <summary>
    /// Gets the placeholder to render for this option's value.
    /// </summary>
    /// <returns><see cref="ValueName"/> when set, otherwise the upper-cased name.</returns>
    public string GetValueName()
        => ValueName ?? Name.Replace('-', '_').ToUpperInvariant();

    /// <summary>Gets the negated long name, <c>no-<em>name</em></c>, without leading dashes.</summary>
    public string GetNegatedName() => "no-" + Name;

    /// <inheritdoc/>
    /// <remarks>
    /// Compares collections element by element. See <see cref="StructuralEquality"/> for why the
    /// generated comparison is not good enough. Every member must be listed here; the test suite
    /// enforces that by mutating each one in turn and asserting the result is unequal.
    /// </remarks>
    public bool Equals(OptionDescriptor? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
            && string.Equals(Name, other.Name, StringComparison.Ordinal)
            && Short == other.Short
            && string.Equals(Summary, other.Summary, StringComparison.Ordinal)
            && string.Equals(Description, other.Description, StringComparison.Ordinal)
            && ValueType == other.ValueType
            && Arity == other.Arity
            && Repeatable == other.Repeatable
            && string.Equals(ValueName, other.ValueName, StringComparison.Ordinal)
            && string.Equals(DefaultValue, other.DefaultValue, StringComparison.Ordinal)
            && Required == other.Required
            && Hidden == other.Hidden
            && Secret == other.Secret
            && Effects == other.Effects
            && Recursive == other.Recursive
            && string.Equals(EnvironmentVariable, other.EnvironmentVariable, StringComparison.Ordinal)
            && SupportsNegation == other.SupportsNegation
            && Completion == other.Completion
            && string.Equals(Since, other.Since, StringComparison.Ordinal)
            && StructuralEquality.SequenceEqual(Aliases, other.Aliases)
            && StructuralEquality.SequenceEqual(AllowedValues, other.AllowedValues)
            && StructuralEquality.SequenceEqual(ConflictsWith, other.ConflictsWith)
            && StructuralEquality.SequenceEqual(DependsOn, other.DependsOn);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Name);
        hash.Add(Short);
        hash.Add(Summary);
        hash.Add(Description);
        hash.Add(ValueType);
        hash.Add(Arity);
        hash.Add(Repeatable);
        hash.Add(ValueName);
        hash.Add(DefaultValue);
        hash.Add(Required);
        hash.Add(Hidden);
        hash.Add(Secret);
        hash.Add(Effects);
        hash.Add(Recursive);
        hash.Add(EnvironmentVariable);
        hash.Add(SupportsNegation);
        hash.Add(Completion);
        hash.Add(Since);
        hash.Add(StructuralEquality.Combine(Aliases));
        hash.Add(StructuralEquality.Combine(AllowedValues));
        hash.Add(StructuralEquality.Combine(ConflictsWith));
        hash.Add(StructuralEquality.Combine(DependsOn));
        return hash.ToHashCode();
    }
}
