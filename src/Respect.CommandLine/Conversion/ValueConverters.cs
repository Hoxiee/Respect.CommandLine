using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Respect.CommandLine;

/// <summary>
/// Resolves an <see cref="IValueConverter"/> by the type name a descriptor declares.
/// </summary>
/// <remarks>
/// <para>
/// Immutable and copy-on-write. A registry is read during binding, and binding can run while a
/// plugin is still loading; an instance that cannot change underneath the reader removes the
/// question entirely, which is the same reasoning that gave the command registry its snapshot.
/// The sets involved are a dozen entries, so copying costs nothing worth measuring.
/// </para>
/// <para>
/// A later registration for a name that is already taken replaces it, deliberately: a host may
/// have a better <c>path</c> than this one — a virtual file system, a workspace-relative
/// resolver — and no framework can know that in advance. The safeguard is ownership rather than
/// policy: the host builds the registry it passes to the binder, so a plugin can only replace a
/// built-in if the host hands it the chance.
/// </para>
/// </remarks>
public sealed class ValueConverterRegistry
{
    private readonly ImmutableDictionary<string, IValueConverter> _converters;

    private ValueConverterRegistry(ImmutableDictionary<string, IValueConverter> converters)
        => _converters = converters;

    /// <summary>
    /// Gets a registry holding no converters.
    /// </summary>
    /// <remarks>
    /// For a host that wants to state its own type vocabulary in full rather than inherit one.
    /// </remarks>
    public static ValueConverterRegistry Empty { get; } =
        new(ImmutableDictionary.Create<string, IValueConverter>(StringComparer.Ordinal));

    /// <summary>
    /// Gets the registry holding every built-in converter and nothing else.
    /// </summary>
    public static ValueConverterRegistry Default { get; } = CreateDefault();

    private static ValueConverterRegistry CreateDefault()
    {
        var builder = ImmutableDictionary.CreateBuilder<string, IValueConverter>(StringComparer.Ordinal);

        foreach (var converter in BuiltInConverters.All)
        {
            builder[converter.TypeName] = converter;
        }

        return new ValueConverterRegistry(builder.ToImmutable());
    }

    /// <summary>Gets the registered type names, in no particular order.</summary>
    public ImmutableArray<string> TypeNames => [.. _converters.Keys];

    /// <summary>
    /// Returns a registry that also contains the given converter.
    /// </summary>
    /// <param name="converter">The converter, registered under its own <see cref="IValueConverter.TypeName"/>.</param>
    /// <returns>The new registry; this one is unchanged.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="converter"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The converter reports an empty type name.</exception>
    public ValueConverterRegistry With(IValueConverter converter)
    {
        ArgumentNullException.ThrowIfNull(converter);

        if (string.IsNullOrWhiteSpace(converter.TypeName))
        {
            throw new ArgumentException("A converter must report a non-empty type name.", nameof(converter));
        }

        return new ValueConverterRegistry(_converters.SetItem(converter.TypeName, converter));
    }

    /// <summary>
    /// Returns a registry that also contains the given converters.
    /// </summary>
    /// <param name="converters">The converters, in order; a later one replaces an earlier name.</param>
    /// <returns>The new registry; this one is unchanged.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="converters"/> is <see langword="null"/>.</exception>
    public ValueConverterRegistry With(IEnumerable<IValueConverter> converters)
    {
        ArgumentNullException.ThrowIfNull(converters);

        var registry = this;
        foreach (var converter in converters)
        {
            registry = registry.With(converter);
        }

        return registry;
    }

    /// <summary>
    /// Attempts to resolve the converter for a declared value type.
    /// </summary>
    /// <param name="valueType">The declared type.</param>
    /// <param name="converter">The converter, when one is registered.</param>
    /// <returns><see langword="true"/> if a converter is registered under that name.</returns>
    public bool TryGet(ValueTypeRef valueType, [NotNullWhen(true)] out IValueConverter? converter)
        => _converters.TryGetValue(valueType.Name, out converter);

    /// <summary>
    /// Determines whether a type name is registered.
    /// </summary>
    /// <param name="typeName">The declared type name.</param>
    /// <returns><see langword="true"/> if a converter is registered under that name.</returns>
    public bool Contains(string typeName) => typeName is not null && _converters.ContainsKey(typeName);
}

/// <summary>
/// Attempts to read a value out of its textual form.
/// </summary>
/// <param name="raw">The token as the user typed it.</param>
/// <param name="value">The value on success.</param>
/// <returns><see langword="true"/> on success.</returns>
internal delegate bool TryParseValue(string raw, out object? value);

/// <summary>
/// A converter built from a parse function and the phrase that describes what it wanted.
/// </summary>
/// <remarks>
/// Every built-in converter differs only in those two things, so they are the only two things
/// a built-in states. The phrase matters more than it looks: it is the whole of what the user
/// is told when they typed the wrong thing, and "not a valid Int32" is a message about the
/// implementation rather than about their mistake.
/// </remarks>
internal sealed class FunctionConverter : IValueConverter
{
    private readonly string _expectation;
    private readonly TryParseValue _parse;

    internal FunctionConverter(string typeName, string expectation, TryParseValue parse)
    {
        TypeName = typeName;
        _expectation = expectation;
        _parse = parse;
    }

    /// <inheritdoc/>
    public string TypeName { get; }

    /// <inheritdoc/>
    public bool TryConvert(string raw, ValueConversionContext context, out object? value, out string? error)
    {
        if (raw is not null && _parse(raw, out value))
        {
            error = null;
            return true;
        }

        value = null;
        error = $"'{raw}' is not {_expectation}.";
        return false;
    }
}

/// <summary>
/// The converters every registry starts with.
/// </summary>
/// <remarks>
/// All of them read <see cref="CultureInfo.InvariantCulture"/>. A command line is not a
/// document: the same script has to mean the same thing on a machine whose locale writes
/// <c>3,14</c>, and a tool that silently reinterprets its own arguments by locale is a tool
/// nobody can automate against.
/// </remarks>
internal static class BuiltInConverters
{
    /// <summary>Gets every built-in converter.</summary>
    internal static ImmutableArray<IValueConverter> All { get; } =
    [
        // A string is whatever was typed. It still needs a converter, because resolution by name
        // is the only path values take and an unregistered name is an error.
        new FunctionConverter(ValueTypeNames.String, "text", static (string raw, out object? value) =>
        {
            value = raw;
            return true;
        }),

        // Likewise a path, which is deliberately not touched: no normalisation, no probing, no
        // I/O. It exists as a separate type so that help can say FILE and completion can offer
        // files, neither of which requires the parser to look at a disk.
        new FunctionConverter(ValueTypeNames.Path, "a path", static (string raw, out object? value) =>
        {
            value = raw;
            return true;
        }),

        // The spellings beyond true/false are here because a flag's other source is an
        // environment variable, where `1`, `yes`, and `on` are what people actually write.
        new FunctionConverter(ValueTypeNames.Boolean, "true or false", static (string raw, out object? value) =>
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "true" or "1" or "yes" or "on":
                    value = true;
                    return true;
                case "false" or "0" or "no" or "off":
                    value = false;
                    return true;
                default:
                    value = null;
                    return false;
            }
        }),

        new FunctionConverter(ValueTypeNames.Int32, "a whole number", static (string raw, out object? value) =>
        {
            var parsed = int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result);
            value = parsed ? result : null;
            return parsed;
        }),

        new FunctionConverter(ValueTypeNames.Int64, "a whole number", static (string raw, out object? value) =>
        {
            var parsed = long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result);
            value = parsed ? result : null;
            return parsed;
        }),

        new FunctionConverter(ValueTypeNames.Char, "a single character", static (string raw, out object? value) =>
        {
            var parsed = raw.Length == 1;
            value = parsed ? raw[0] : null;
            return parsed;
        }),

        new FunctionConverter(ValueTypeNames.SByte, "a signed 8-bit whole number", static (string raw, out object? value) =>
        {
            var parsed = sbyte.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result);
            value = parsed ? result : null;
            return parsed;
        }),

        new FunctionConverter(ValueTypeNames.Byte, "an unsigned 8-bit whole number", static (string raw, out object? value) =>
        {
            var parsed = byte.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result);
            value = parsed ? result : null;
            return parsed;
        }),

        new FunctionConverter(ValueTypeNames.Int16, "a signed 16-bit whole number", static (string raw, out object? value) =>
        {
            var parsed = short.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result);
            value = parsed ? result : null;
            return parsed;
        }),

        new FunctionConverter(ValueTypeNames.UInt16, "an unsigned 16-bit whole number", static (string raw, out object? value) =>
        {
            var parsed = ushort.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result);
            value = parsed ? result : null;
            return parsed;
        }),

        new FunctionConverter(ValueTypeNames.UInt32, "an unsigned 32-bit whole number", static (string raw, out object? value) =>
        {
            var parsed = uint.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result);
            value = parsed ? result : null;
            return parsed;
        }),

        new FunctionConverter(ValueTypeNames.UInt64, "an unsigned 64-bit whole number", static (string raw, out object? value) =>
        {
            var parsed = ulong.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result);
            value = parsed ? result : null;
            return parsed;
        }),

        new FunctionConverter(ValueTypeNames.Double, "a number", static (string raw, out object? value) =>
        {
            // JSON has no representation for NaN or Infinity; accepting them here would make a
            // value that binds successfully but cannot be serialized into --json output later.
            var parsed = double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
                && double.IsFinite(result);
            value = parsed ? result : null;
            return parsed;
        }),

        new FunctionConverter(ValueTypeNames.Single, "a finite number", static (string raw, out object? value) =>
        {
            var parsed = float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
                && float.IsFinite(result);
            value = parsed ? result : null;
            return parsed;
        }),

        // Float rather than Number, which is what a currency-shaped type invites and which would
        // be wrong: Number allows a thousands separator, the invariant separator is a comma, and
        // so `3,14` would bind 314. A comma in a machine-read argument is far likelier to be a
        // locale habit than a deliberate `3,140`, and of the two ways to be wrong, refusing the
        // value is recoverable and silently multiplying it by a hundred is not.
        new FunctionConverter(ValueTypeNames.Decimal, "a number", static (string raw, out object? value) =>
        {
            var parsed = decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var result);
            value = parsed ? result : null;
            return parsed;
        }),

        new FunctionConverter(ValueTypeNames.Guid, "a GUID", static (string raw, out object? value) =>
        {
            var parsed = Guid.TryParse(raw, CultureInfo.InvariantCulture, out var result);
            value = parsed ? result : null;
            return parsed;
        }),

        // Round-trippable forms only, so that a timestamp written by one invocation is readable
        // by the next one on another machine.
        new FunctionConverter(ValueTypeNames.DateTimeOffset, "a date and time such as 2026-08-20T14:30:00Z",
            static (string raw, out object? value) =>
            {
                // AssumeUniversal makes an offset-less timestamp deterministic (UTC) instead of
                // silently adopting the local timezone of whichever machine runs the command.
                var parsed = DateTimeOffset.TryParse(
                    raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var result);
                value = parsed ? result : null;
                return parsed;
            }),

        new FunctionConverter(ValueTypeNames.DateOnly, "a date such as 2026-08-20",
            static (string raw, out object? value) =>
            {
                var parsed = DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var result);
                value = parsed ? result : null;
                return parsed;
            }),

        new FunctionConverter(ValueTypeNames.TimeOnly, "a time such as 13:45:00",
            static (string raw, out object? value) =>
            {
                var parsed = TimeOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var result);
                value = parsed ? result : null;
                return parsed;
            }),

        new FunctionConverter(ValueTypeNames.Version, "a version such as 1.2.3",
            static (string raw, out object? value) =>
            {
                var parsed = Version.TryParse(raw, out var result)
                    && result.Major >= 0
                    && result.Minor >= 0
                    && result.Build >= -1
                    && result.Revision >= -1;
                value = parsed ? result : null;
                return parsed;
            }),

        new FunctionConverter(ValueTypeNames.TimeSpan, "a duration such as 00:05:00 or 1.12:00:00",
            static (string raw, out object? value) =>
            {
                var parsed = TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var result);
                value = parsed ? result : null;
                return parsed;
            }),

        // Relative URIs are accepted: a tool that takes an endpoint often also takes a path
        // relative to a configured base, and rejecting one here would force every such command
        // to declare its option as text and re-check it by hand.
        new FunctionConverter(ValueTypeNames.Uri, "a URI", static (string raw, out object? value) =>
        {
            var parsed = Uri.TryCreate(raw, UriKind.RelativeOrAbsolute, out var result);
            value = parsed ? result : null;
            return parsed;
        }),
    ];
}
