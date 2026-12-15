using System.Globalization;

namespace Respect.CommandLine;

/// <summary>
/// Writes a typed default value in the form the built-in converters read back.
/// </summary>
/// <remarks>
/// <para>
/// A descriptor carries defaults as text, because it has to survive being serialized and handed to
/// a process that never compiled against the type. That leaves the author of a command holding a
/// formatting problem they did not ask for: <c>3.5.ToString()</c> is <c>3,5</c> on a French
/// machine, <c>true.ToString()</c> is <c>True</c>, and a <see cref="System.DateTimeOffset"/>
/// formatted for a human is not a timestamp any parser wants. Each of those is a default that
/// works on the machine it was written on and fails elsewhere.
/// </para>
/// <para>
/// So the spellings here are chosen to match <c>BuiltInConverters</c> rather than to look tidy:
/// invariant culture throughout, round-trippable date and time formats, and lower-case
/// <c>true</c>/<c>false</c> — which the boolean converter would accept in any case, but which is
/// also what appears in help text, and help text should show what a user would type.
/// </para>
/// </remarks>
internal static class DefaultValueText
{
    /// <summary>
    /// Formats a value for <c>DefaultValue</c>.
    /// </summary>
    /// <typeparam name="T">The value's type.</typeparam>
    /// <param name="value">The value.</param>
    /// <returns>The text, or <see langword="null"/> when there is no value to write.</returns>
    /// <remarks>
    /// Type-tested rather than reflected over, so this stays usable when trimmed: the switch names
    /// every type it treats specially and everything else goes through
    /// <see cref="IFormattable"/>, whose invariant "G" form is already what the numeric converters
    /// read.
    /// </remarks>
    internal static string? From<T>(T value) => value switch
    {
        null => null,
        string text => text,

        // Not IFormattable, and its own ToString gives `True`.
        bool flag => flag ? "true" : "false",

        // "O" is the round-trip format. The default form of each of these is meant for a reader,
        // loses precision or offset, and in the case of a date is locale-shaped.
        DateTimeOffset offset => offset.ToString("O", CultureInfo.InvariantCulture),
        DateTime moment => moment.ToString("O", CultureInfo.InvariantCulture),
        DateOnly date => date.ToString("O", CultureInfo.InvariantCulture),
        TimeOnly time => time.ToString("O", CultureInfo.InvariantCulture),

        // "c" is the invariant constant form — `00:05:00`, `1.12:00:00` — which is what
        // TimeSpan.TryParse reads back and what the converter's own message advertises.
        TimeSpan duration => duration.ToString("c", CultureInfo.InvariantCulture),

        // "D" for the plain dashed form; Guid.TryParse takes any of them, but this is the one
        // people recognise.
        Guid id => id.ToString("D", CultureInfo.InvariantCulture),

        // Uri.ToString unescapes, which would make a default that no longer names what was passed;
        // the original string is what Uri.TryCreate was given and what it takes back.
        Uri uri => uri.OriginalString,

        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}
