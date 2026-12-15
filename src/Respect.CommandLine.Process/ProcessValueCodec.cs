using System.Globalization;

namespace Respect.CommandLine;

/// <summary>
/// Translates the host's bound values into the wire form and back.
/// </summary>
/// <remarks>
/// Every value carries its CLR kind explicitly. JSON numbers and strings alone cannot say whether
/// a bound value was an <see cref="int"/> or a <see cref="long"/>, and a handler reads through the
/// typed helper on <see cref="IParsedValues"/>; guessing from the JSON token would turn a readable
/// value into an <see cref="InvalidOperationException"/> on the worker side. Built-in converter
/// types round-trip in their invariant spellings; a custom converter result cannot cross the
/// boundary and is refused with a diagnostic instead of arriving as a string.
/// </remarks>
internal static class ProcessValueCodec
{
    internal static ProcessBoundValues Encode(IParsedValues values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var names = values.Names;
        var entries = new ProcessBoundValue[names.Count];

        for (var index = 0; index < entries.Length; index++)
        {
            var name = names[index];
            var raw = values.GetRawValues(name);
            var scalars = new ProcessScalar[raw.Count];

            for (var valueIndex = 0; valueIndex < scalars.Length; valueIndex++)
            {
                try
                {
                    scalars[valueIndex] = EncodeScalar(raw[valueIndex]);
                }
                catch (NotSupportedException exception)
                {
                    throw new NotSupportedException(
                        $"value '{name}' cannot cross a process boundary: {exception.Message}",
                        exception);
                }
            }

            entries[index] = new ProcessBoundValue
            {
                Name = name,
                Source = values.GetSource(name),
                Occurrences = values.GetOccurrenceCount(name),
                Values = scalars,
            };
        }

        return new ProcessBoundValues
        {
            Entries = entries,
            UnparsedTokens = [.. values.UnparsedTokens],
        };
    }

    internal static IParsedValues Decode(ProcessBoundValues? payload)
        => new ProcessValues(payload ?? new ProcessBoundValues());

    private static ProcessScalar EncodeScalar(object? value) => value switch
    {
        null => new ProcessScalar { Kind = "null" },
        string text => new ProcessScalar { Kind = "string", Text = text },
        bool flag => new ProcessScalar { Kind = "bool", Text = flag ? "true" : "false" },
        char character => new ProcessScalar { Kind = "char", Text = character.ToString() },
        sbyte number => new ProcessScalar { Kind = "sbyte", Text = number.ToString(CultureInfo.InvariantCulture) },
        byte number => new ProcessScalar { Kind = "byte", Text = number.ToString(CultureInfo.InvariantCulture) },
        short number => new ProcessScalar { Kind = "short", Text = number.ToString(CultureInfo.InvariantCulture) },
        ushort number => new ProcessScalar { Kind = "ushort", Text = number.ToString(CultureInfo.InvariantCulture) },
        int number => new ProcessScalar { Kind = "int", Text = number.ToString(CultureInfo.InvariantCulture) },
        uint number => new ProcessScalar { Kind = "uint", Text = number.ToString(CultureInfo.InvariantCulture) },
        long number => new ProcessScalar { Kind = "long", Text = number.ToString(CultureInfo.InvariantCulture) },
        ulong number => new ProcessScalar { Kind = "ulong", Text = number.ToString(CultureInfo.InvariantCulture) },
        float number when float.IsFinite(number) => new ProcessScalar { Kind = "float", Text = number.ToString("R", CultureInfo.InvariantCulture) },
        float number => throw new NotSupportedException(
            $"non-finite float value '{number.ToString(CultureInfo.InvariantCulture)}' cannot cross the process boundary."),
        double number when double.IsFinite(number) => new ProcessScalar { Kind = "double", Text = number.ToString("R", CultureInfo.InvariantCulture) },
        double number => throw new NotSupportedException(
            $"non-finite double value '{number.ToString(CultureInfo.InvariantCulture)}' cannot cross the process boundary."),
        decimal number => new ProcessScalar { Kind = "decimal", Text = number.ToString(CultureInfo.InvariantCulture) },
        Guid guid => new ProcessScalar { Kind = "guid", Text = guid.ToString("D", CultureInfo.InvariantCulture) },
        Uri uri => new ProcessScalar { Kind = "uri", Text = uri.OriginalString },
        Version version => new ProcessScalar { Kind = "version", Text = version.ToString() },
        TimeSpan span => new ProcessScalar { Kind = "timespan", Text = span.ToString("c", CultureInfo.InvariantCulture) },
        DateTimeOffset timestamp => new ProcessScalar { Kind = "datetime", Text = timestamp.ToString("O", CultureInfo.InvariantCulture) },
        DateOnly date => new ProcessScalar { Kind = "dateonly", Text = date.ToString("O", CultureInfo.InvariantCulture) },
        TimeOnly time => new ProcessScalar { Kind = "timeonly", Text = time.ToString("O", CultureInfo.InvariantCulture) },
        _ => throw new NotSupportedException(
            $"values of type '{value.GetType().Name}' are not supported; only the built-in converter types cross the process boundary."),
    };

    private static object? DecodeScalar(ProcessScalar scalar)
    {
        var text = scalar.Text;

        return scalar.Kind switch
        {
            "null" => null,
            "string" => text ?? throw Malformed(scalar),
            "bool" => bool.TryParse(text, out var flag) ? flag : throw Malformed(scalar),
            "char" => text is { Length: 1 } ? text[0] : throw Malformed(scalar),
            "sbyte" => sbyte.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var signedByte)
                ? signedByte
                : throw Malformed(scalar),
            "byte" => byte.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unsignedByte)
                ? unsignedByte
                : throw Malformed(scalar),
            "short" => short.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var int16)
                ? int16
                : throw Malformed(scalar),
            "ushort" => ushort.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uint16)
                ? uint16
                : throw Malformed(scalar),
            "int" => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var int32)
                ? int32
                : throw Malformed(scalar),
            "uint" => uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uint32)
                ? uint32
                : throw Malformed(scalar),
            "long" => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var int64)
                ? int64
                : throw Malformed(scalar),
            "ulong" => ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var uint64)
                ? uint64
                : throw Malformed(scalar),
            "float" => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var single)
                && float.IsFinite(single)
                ? single
                : throw Malformed(scalar),
            "double" => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real)
                && double.IsFinite(real)
                ? real
                : throw Malformed(scalar),
            "decimal" => decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var money)
                ? money
                : throw Malformed(scalar),
            "guid" => Guid.TryParse(text, CultureInfo.InvariantCulture, out var guid) ? guid : throw Malformed(scalar),
            "uri" => Uri.TryCreate(text, UriKind.RelativeOrAbsolute, out var uri) ? uri : throw Malformed(scalar),
            "version" => Version.TryParse(text, out var version)
                && version.Major >= 0
                && version.Minor >= 0
                && version.Build >= -1
                && version.Revision >= -1
                ? version
                : throw Malformed(scalar),
            "timespan" => TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var span)
                ? span
                : throw Malformed(scalar),
            "datetime" => DateTimeOffset.TryParseExact(
                text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)
                ? timestamp
                : throw Malformed(scalar),
            "dateonly" => DateOnly.TryParseExact(
                text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date
                : throw Malformed(scalar),
            "timeonly" => TimeOnly.TryParseExact(
                text, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                ? time
                : throw Malformed(scalar),
            _ => throw new ProcessProtocolException($"Unknown bound value kind '{scalar.Kind}'."),
        };
    }

    private static ProcessProtocolException Malformed(ProcessScalar scalar)
        => new($"Bound value '{scalar.Text}' is not a valid '{scalar.Kind}'.");

    private sealed class ProcessValues : IParsedValues
    {
        private readonly Entry[] _entries;
        private readonly string[] _names;

        internal ProcessValues(ProcessBoundValues payload)
        {
            var entries = payload.Entries ?? [];
            var names = new string[entries.Length];
            var values = new Entry[entries.Length];
            HashSet<string>? seen = null;

            for (var index = 0; index < entries.Length; index++)
            {
                var entry = entries[index]
                    ?? throw new ProcessProtocolException("Bound value entry is null.");

                var name = entry.Name;

                if (string.IsNullOrEmpty(name))
                {
                    throw new ProcessProtocolException("Bound value entry has no name.");
                }

                if (entry.Occurrences < 0)
                {
                    throw new ProcessProtocolException(
                        $"Bound value '{name}' has a negative occurrence count.");
                }

                if (!Enum.IsDefined(entry.Source))
                {
                    throw new ProcessProtocolException(
                        $"Bound value '{name}' has an unknown value source.");
                }

                seen ??= new HashSet<string>(StringComparer.Ordinal);

                if (!seen.Add(name))
                {
                    throw new ProcessProtocolException(
                        $"Bound value '{name}' appears more than once.");
                }

                var scalars = entry.Values ?? [];
                var decoded = new object?[scalars.Length];

                for (var valueIndex = 0; valueIndex < decoded.Length; valueIndex++)
                {
                    var scalar = scalars[valueIndex]
                        ?? throw new ProcessProtocolException(
                            $"Bound value '{name}' contains a null scalar.");

                    decoded[valueIndex] = DecodeScalar(scalar);
                }

                names[index] = name;
                values[index] = new Entry(name, entry.Source, entry.Occurrences, decoded);
            }

            var unparsed = payload.UnparsedTokens ?? [];

            foreach (var token in unparsed)
            {
                if (token is null)
                {
                    throw new ProcessProtocolException("UnparsedTokens contains a null token.");
                }
            }

            _entries = values;
            _names = names;
            UnparsedTokens = unparsed;
        }

        public IReadOnlyList<string> Names => _names;

        public IReadOnlyList<string> UnparsedTokens { get; }

        public bool WasSpecified(string name) => GetSource(name) == ValueSource.CommandLine;

        public ValueSource GetSource(string name)
            => TryGet(name, out var entry) ? entry.Source : ValueSource.None;

        public int GetOccurrenceCount(string name)
            => TryGet(name, out var entry) ? entry.Occurrences : 0;

        public bool TryGetRawValue(string name, out object? value)
        {
            if (TryGet(name, out var entry) && entry.Values.Length > 0)
            {
                value = entry.Values[0];
                return true;
            }

            value = null;
            return false;
        }

        public IReadOnlyList<object?> GetRawValues(string name)
            => TryGet(name, out var entry) ? entry.Values : [];

        private bool TryGet(string name, out Entry entry)
        {
            if (name is not null)
            {
                for (var index = 0; index < _entries.Length; index++)
                {
                    if (string.Equals(_entries[index].Name, name, StringComparison.Ordinal))
                    {
                        entry = _entries[index];
                        return true;
                    }
                }
            }

            entry = default!;
            return false;
        }

        private sealed record Entry(string Name, ValueSource Source, int Occurrences, object?[] Values);
    }
}
