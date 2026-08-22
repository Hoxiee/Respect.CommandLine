using System.Text.Json.Serialization;

namespace Respect.CommandLine;

/// <summary>
/// A stable, namespaced identifier for a command, such as <c>respect.build</c>.
/// </summary>
/// <remarks>
/// <para>
/// The identifier is the link between a declaration and its execution. A
/// <see cref="CommandDescriptor"/> carries no handler; the handler is resolved by this
/// identifier, which is what allows a descriptor to be serialized, sent to another
/// process, and executed there.
/// </para>
/// <para>
/// It is deliberately distinct from <see cref="CommandDescriptor.Name"/>: the name is
/// what the user types and may be re-mapped to resolve a collision between two plugins,
/// while the identifier never changes.
/// </para>
/// <para>
/// The format is one or more dot-separated segments. Each segment starts with a
/// lower-case letter or digit and continues with lower-case letters, digits, or hyphens.
/// </para>
/// </remarks>
[JsonConverter(typeof(CommandIdJsonConverter))]
public readonly record struct CommandId
{
    private readonly string? _value;

    /// <summary>
    /// Initializes a new identifier.
    /// </summary>
    /// <param name="value">The dot-separated identifier.</param>
    /// <exception cref="ArgumentException"><paramref name="value"/> is not a valid identifier.</exception>
    public CommandId(string value)
    {
        if (!TryCreate(value, out var id, out var error))
        {
            throw new ArgumentException(error, nameof(value));
        }

        _value = id._value;
    }

    private CommandId(string value, bool _) => _value = value;

    /// <summary>
    /// Gets the underlying string, or the empty string for a default-constructed value.
    /// </summary>
    public string Value => _value ?? string.Empty;

    /// <summary>
    /// Gets a value indicating whether this identifier was default-constructed and carries no value.
    /// </summary>
    public bool IsEmpty => string.IsNullOrEmpty(_value);

    /// <summary>
    /// Gets the leading segment, conventionally the owning plugin or product.
    /// </summary>
    /// <remarks>Returns the empty string when this identifier is empty.</remarks>
    public string Namespace
    {
        get
        {
            var value = Value;
            var lastDot = value.LastIndexOf('.');
            return lastDot < 0 ? string.Empty : value[..lastDot];
        }
    }

    /// <summary>
    /// Gets the final segment, conventionally the command's own part of the identifier.
    /// </summary>
    /// <remarks>
    /// For <c>acme.build.wasm</c> this is <c>wasm</c>. Useful as a default command name, but not
    /// authoritative: the name a user types is <see cref="CommandDescriptor.Name"/>, which may
    /// differ.
    /// </remarks>
    public string LocalName
    {
        get
        {
            var value = Value;
            var lastDot = value.LastIndexOf('.');
            return lastDot < 0 ? value : value[(lastDot + 1)..];
        }
    }

    /// <summary>
    /// Attempts to create an identifier, reporting why validation failed instead of throwing.
    /// </summary>
    /// <param name="value">The candidate identifier.</param>
    /// <param name="id">The created identifier, or the default value on failure.</param>
    /// <param name="error">A description of the failure, or <see langword="null"/> on success.</param>
    /// <returns><see langword="true"/> if <paramref name="value"/> is a valid identifier.</returns>
    public static bool TryCreate(string? value, out CommandId id, out string? error)
    {
        id = default;

        if (string.IsNullOrEmpty(value))
        {
            error = "A command id must not be empty.";
            return false;
        }

        // Hand-rolled rather than a Regex: this runs on every registration, and keeping
        // System.Text.RegularExpressions out of the graph helps trimmed/AOT hosts.
        var segmentStart = true;
        foreach (var c in value)
        {
            if (c == '.')
            {
                if (segmentStart)
                {
                    error = $"Command id '{value}' has an empty segment.";
                    return false;
                }

                segmentStart = true;
                continue;
            }

            var valid = segmentStart
                ? char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c)
                : char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-';

            if (!valid)
            {
                error = segmentStart
                    ? $"Command id '{value}' has a segment starting with '{c}'; segments must start with a lower-case ASCII letter or digit."
                    : $"Command id '{value}' contains '{c}'; only lower-case ASCII letters, digits, hyphens, and dots are allowed.";
                return false;
            }

            segmentStart = false;
        }

        if (segmentStart)
        {
            error = $"Command id '{value}' must not end with '.'.";
            return false;
        }

        id = new CommandId(value, false);
        error = null;
        return true;
    }

    /// <inheritdoc/>
    public override string ToString() => Value;
}
