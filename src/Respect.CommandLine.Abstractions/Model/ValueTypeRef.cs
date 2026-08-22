using System.Text.Json.Serialization;

namespace Respect.CommandLine;

/// <summary>
/// A reference to a value type by name, such as <c>int</c> or <c>acme.duration</c>.
/// </summary>
/// <remarks>
/// <para>
/// Types are named rather than represented as <see cref="System.Type"/> so that a
/// descriptor stays serializable and can be declared by a plugin — or by a process that
/// is not running .NET at all — without the parsing host having to load the declaring
/// assembly.
/// </para>
/// <para>
/// Names are resolved at parse time against a converter registry. Unknown names are a
/// registration error, not a parse-time surprise.
/// </para>
/// <para>
/// There is deliberately no <c>enum</c> type. A closed set of choices is expressed as
/// <see cref="ValueTypeRef.String"/> together with
/// <see cref="OptionDescriptor.AllowedValues"/>, which keeps the descriptor purely
/// declarative. Custom converters are for genuine domain types such as durations or
/// byte sizes.
/// </para>
/// </remarks>
[JsonConverter(typeof(ValueTypeRefJsonConverter))]
public readonly record struct ValueTypeRef
{
    private readonly string? _name;

    /// <summary>
    /// Initializes a new reference to the named type.
    /// </summary>
    /// <param name="name">The converter name.</param>
    /// <exception cref="ArgumentException"><paramref name="name"/> is <see langword="null"/> or whitespace.</exception>
    public ValueTypeRef(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("A value type name must not be empty.", nameof(name));
        }

        _name = name;
    }

    /// <summary>
    /// Gets the converter name, or <see cref="ValueTypeNames.String"/> for a
    /// default-constructed value.
    /// </summary>
    public string Name => _name ?? ValueTypeNames.String;

    /// <summary>
    /// Gets a value indicating whether this reference names no type at all.
    /// </summary>
    /// <remarks>
    /// A default-constructed reference means "not stated", which each descriptor resolves to its
    /// own default — <c>bool</c> for an option, so that a bare option is a flag, and
    /// <c>string</c> for an argument. Descriptors normalize on the way in, so a reference read
    /// back off a descriptor is never unspecified.
    /// </remarks>
    public bool IsUnspecified => _name is null;

    /// <summary>Gets the built-in <c>string</c> type.</summary>
    public static ValueTypeRef String => new(ValueTypeNames.String);

    /// <summary>Gets the built-in <c>bool</c> type, used by flags.</summary>
    public static ValueTypeRef Boolean => new(ValueTypeNames.Boolean);

    /// <summary>Gets the built-in <c>int</c> type.</summary>
    public static ValueTypeRef Int32 => new(ValueTypeNames.Int32);

    /// <summary>Gets the built-in <c>long</c> type.</summary>
    public static ValueTypeRef Int64 => new(ValueTypeNames.Int64);

    /// <summary>Gets the built-in <c>double</c> type.</summary>
    public static ValueTypeRef Double => new(ValueTypeNames.Double);

    /// <summary>Gets the built-in <c>decimal</c> type.</summary>
    public static ValueTypeRef Decimal => new(ValueTypeNames.Decimal);

    /// <summary>Gets the built-in <c>guid</c> type.</summary>
    public static ValueTypeRef Guid => new(ValueTypeNames.Guid);

    /// <summary>Gets the built-in <c>path</c> type, a filesystem path.</summary>
    public static ValueTypeRef Path => new(ValueTypeNames.Path);

    /// <summary>Gets the built-in <c>uri</c> type.</summary>
    public static ValueTypeRef Uri => new(ValueTypeNames.Uri);

    /// <summary>Gets the built-in <c>timespan</c> type.</summary>
    public static ValueTypeRef TimeSpan => new(ValueTypeNames.TimeSpan);

    /// <summary>Gets the built-in <c>datetime</c> type.</summary>
    public static ValueTypeRef DateTimeOffset => new(ValueTypeNames.DateTimeOffset);

    /// <summary>Gets the built-in <c>dateonly</c> type.</summary>
    public static ValueTypeRef DateOnly => new(ValueTypeNames.DateOnly);

    /// <inheritdoc/>
    public override string ToString() => Name;

    /// <summary>Converts a name to a type reference.</summary>
    /// <param name="name">The converter name.</param>
    public static implicit operator ValueTypeRef(string name) => new(name);
}

/// <summary>
/// The names of the value types the engine converts out of the box.
/// </summary>
public static class ValueTypeNames
{
    /// <summary>A string, passed through unchanged.</summary>
    public const string String = "string";

    /// <summary>A boolean. Used by flags, and accepts <c>true</c>/<c>false</c>/<c>1</c>/<c>0</c>/<c>yes</c>/<c>no</c>/<c>on</c>/<c>off</c>.</summary>
    public const string Boolean = "bool";

    /// <summary>A 32-bit signed integer.</summary>
    public const string Int32 = "int";

    /// <summary>A 64-bit signed integer.</summary>
    public const string Int64 = "long";

    /// <summary>A double-precision number.</summary>
    public const string Double = "double";

    /// <summary>A decimal number.</summary>
    public const string Decimal = "decimal";

    /// <summary>A GUID.</summary>
    public const string Guid = "guid";

    /// <summary>A filesystem path.</summary>
    public const string Path = "path";

    /// <summary>An absolute or relative URI.</summary>
    public const string Uri = "uri";

    /// <summary>A time span.</summary>
    public const string TimeSpan = "timespan";

    /// <summary>A date and time with offset.</summary>
    public const string DateTimeOffset = "datetime";

    /// <summary>A date without a time component.</summary>
    public const string DateOnly = "dateonly";
}
