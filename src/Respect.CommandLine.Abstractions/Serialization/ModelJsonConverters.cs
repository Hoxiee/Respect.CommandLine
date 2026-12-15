using System.Text.Json;
using System.Text.Json.Serialization;

namespace Respect.CommandLine;

/// <summary>
/// Reads and writes a <see cref="CommandId"/> as a JSON string.
/// </summary>
/// <remarks>
/// Without this the identifier would serialize as <c>{"value":"acme.build"}</c>, exposing the
/// wrapper in a wire format that a non-.NET plugin has to read. It is a string on the wire
/// because that is what it is.
/// </remarks>
public sealed class CommandIdJsonConverter : JsonConverter<CommandId>
{
    /// <inheritdoc/>
    public override CommandId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Expected a string command id but found {reader.TokenType}.");
        }

        var value = reader.GetString();

        if (!CommandId.TryCreate(value, out var id, out var error))
        {
            throw new JsonException(error);
        }

        return id;
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, CommandId value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.Value);
    }

    /// <inheritdoc/>
    public override CommandId ReadAsPropertyName(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.PropertyName)
        {
            throw new JsonException(
                $"Expected a command id property name but found {reader.TokenType}.");
        }

        var value = reader.GetString();

        if (!CommandId.TryCreate(value, out var id, out var error))
        {
            throw new JsonException(error);
        }

        return id;
    }

    /// <inheritdoc/>
    public override void WriteAsPropertyName(Utf8JsonWriter writer, CommandId value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WritePropertyName(value.Value);
    }
}

/// <summary>
/// Reads and writes a <see cref="ValueTypeRef"/> as a JSON string.
/// </summary>
public sealed class ValueTypeRefJsonConverter : JsonConverter<ValueTypeRef>
{
    /// <inheritdoc/>
    public override ValueTypeRef Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Expected a string value type name but found {reader.TokenType}.");
        }

        var name = reader.GetString();

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new JsonException("A value type name must not be empty.");
        }

        return new ValueTypeRef(name);
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, ValueTypeRef value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.Name);
    }
}

/// <summary>
/// Reads and writes an <see cref="Arity"/> as a JSON string such as <c>1</c>, <c>0..1</c>, or
/// <c>1..*</c>.
/// </summary>
/// <remarks>
/// The alternative — a pair of numbers — puts <see cref="Arity.Unbounded"/> on the wire as
/// <c>2147483647</c>, which is a .NET implementation detail leaking into a format meant to be
/// read by other runtimes. The range notation says what it means.
/// </remarks>
public sealed class ArityJsonConverter : JsonConverter<Arity>
{
    /// <inheritdoc/>
    public override Arity Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // A bare number is accepted as well as the range notation, since a hand-written
        // descriptor is a plausible source and "arity": 1 is the obvious thing to write.
        if (reader.TokenType == JsonTokenType.Number)
        {
            if (!reader.TryGetInt32(out var exact) || exact < 0)
            {
                throw new JsonException("An arity must be a non-negative integer.");
            }

            return new Arity(exact, exact);
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Expected a string or number arity but found {reader.TokenType}.");
        }

        var text = reader.GetString();

        if (!Arity.TryParse(text, out var arity))
        {
            throw new JsonException(
                $"'{text}' is not a valid arity. Expected a count such as '1', or a range such as '0..1' or '1..*'.");
        }

        return arity;
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, Arity value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.ToString());
    }
}
