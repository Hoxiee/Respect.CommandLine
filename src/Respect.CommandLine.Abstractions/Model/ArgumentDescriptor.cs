using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// The declaration of a positional operand.
/// </summary>
/// <remarks>
/// POSIX calls these operands; most tools call them arguments. Only the last argument of a
/// command may be variadic, and a required argument may not follow an optional one —
/// otherwise a given operand count would not map onto a unique assignment. Validation
/// enforces both rules at registration time.
/// </remarks>
public sealed record ArgumentDescriptor
{
    private readonly ImmutableArray<string> _allowedValues = [];
    private readonly ValueTypeRef _valueType = ValueTypeRef.String;
    private readonly Arity _arity = Arity.ExactlyOne;

    /// <summary>
    /// Gets the name used in help output and as the key in <see cref="IParsedValues"/>.
    /// </summary>
    /// <remarks>Must match <c>[a-z0-9][a-z0-9-]*</c>.</remarks>
    public required string Name { get; init; }

    /// <summary>Gets a one-line description for the <c>ARGUMENTS</c> help section.</summary>
    public string? Summary { get; init; }

    /// <summary>Gets a longer description used by reference documentation.</summary>
    public string? Description { get; init; }

    /// <summary>Gets the name of the type each value is converted to. Defaults to <c>string</c>.</summary>
    /// <remarks>
    /// The default is applied by the setter as well as by the field initializer, because a
    /// deserializer assigns members the JSON left out — see <see cref="CommandModelJson"/>.
    /// </remarks>
    public ValueTypeRef ValueType
    {
        get => _valueType;
        init => _valueType = value.IsUnspecified ? ValueTypeRef.String : value;
    }

    /// <summary>
    /// Gets the total number of operands this argument consumes. Defaults to
    /// <see cref="Arity.ExactlyOne"/>.
    /// </summary>
    /// <remarks>
    /// An arity of <see cref="Arity.Zero"/> is read as "not stated" rather than kept, since an
    /// operand that consumes nothing cannot be expressed on a command line. That makes the
    /// default survive deserialization, which assigns members the JSON left out — see
    /// <see cref="CommandModelJson"/>.
    /// </remarks>
    public Arity Arity
    {
        get => _arity;
        init => _arity = value == default ? Arity.ExactlyOne : value;
    }

    /// <summary>
    /// Gets the placeholder shown in the synopsis, such as <c>FILE</c>.
    /// </summary>
    /// <remarks>Defaults to the upper-cased <see cref="Name"/> when not set.</remarks>
    public string? ValueName { get; init; }

    /// <summary>Gets the default value, in its unparsed string form.</summary>
    public string? DefaultValue { get; init; }

    /// <summary>
    /// Gets the closed set of acceptable values, or empty when any value is accepted.
    /// </summary>
    /// <remarks>
    /// Matched without regard to case, binding the declared spelling — see
    /// <see cref="OptionDescriptor.AllowedValues"/>.
    /// </remarks>
    public ImmutableArray<string> AllowedValues
    {
        get => _allowedValues;
        init => _allowedValues = value.OrEmpty();
    }

    /// <summary>Gets the completion hint for this argument.</summary>
    public CompletionHint? Completion { get; init; }

    /// <summary>Gets the version in which this argument was introduced, for documentation.</summary>
    public string? Since { get; init; }

    /// <summary>Gets a value indicating whether this argument's value is secret and must be redacted.</summary>
    public bool Secret { get; init; }

    /// <summary>Gets the side effects associated with supplying this argument.</summary>
    public CommandEffect Effects { get; init; }

    /// <summary>Gets a value indicating whether at least one operand must be supplied.</summary>
    public bool IsRequired => Arity.MinValues >= 1;

    /// <summary>
    /// Gets the placeholder to render for this argument.
    /// </summary>
    /// <returns><see cref="ValueName"/> when set, otherwise the upper-cased name.</returns>
    public string GetValueName()
        => ValueName ?? Name.Replace('-', '_').ToUpperInvariant();

    /// <inheritdoc/>
    /// <remarks>Compares <see cref="AllowedValues"/> element by element; see <see cref="StructuralEquality"/>.</remarks>
    public bool Equals(ArgumentDescriptor? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
            && string.Equals(Name, other.Name, StringComparison.Ordinal)
            && string.Equals(Summary, other.Summary, StringComparison.Ordinal)
            && string.Equals(Description, other.Description, StringComparison.Ordinal)
            && ValueType == other.ValueType
            && Arity == other.Arity
            && string.Equals(ValueName, other.ValueName, StringComparison.Ordinal)
            && string.Equals(DefaultValue, other.DefaultValue, StringComparison.Ordinal)
            && Completion == other.Completion
            && string.Equals(Since, other.Since, StringComparison.Ordinal)
            && Secret == other.Secret
            && Effects == other.Effects
            && StructuralEquality.SequenceEqual(AllowedValues, other.AllowedValues);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Name);
        hash.Add(Summary);
        hash.Add(Description);
        hash.Add(ValueType);
        hash.Add(Arity);
        hash.Add(ValueName);
        hash.Add(DefaultValue);
        hash.Add(Completion);
        hash.Add(Since);
        hash.Add(Secret);
        hash.Add(Effects);
        hash.Add(StructuralEquality.Combine(AllowedValues));
        return hash.ToHashCode();
    }
}
