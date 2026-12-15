using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Respect.CommandLine.Typed.Generators;

/// <summary>
/// Builds a JSON Schema string for a typed command's <c>OutputType</c> without runtime reflection.
/// </summary>
internal static class OutputSchemaEmitter
{
    private const int MaxDepth = 8;

    public static string? Build(ITypeSymbol type, out string? error)
    {
        error = null;

        if (type is IErrorTypeSymbol || type is ITypeParameterSymbol || type.SpecialType == SpecialType.System_Void)
        {
            error = $"output type '{type.ToDisplayString()}' cannot be represented by a JSON Schema";
            return null;
        }

        var stack = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        return BuildType(type, stack, depth: 0);
    }

    private static string BuildType(ITypeSymbol type, HashSet<ITypeSymbol> stack, int depth)
    {
        if (type.NullableAnnotation == NullableAnnotation.Annotated && type.IsReferenceType)
        {
            var nonNullable = type.WithNullableAnnotation(NullableAnnotation.None);
            return "{\"anyOf\":[" + BuildType(nonNullable, stack, depth) + ",{\"type\":\"null\"}]}";
        }

        if (type is INamedTypeSymbol nullable
            && nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            && nullable.TypeArguments.Length == 1)
        {
            return "{\"anyOf\":[" + BuildType(nullable.TypeArguments[0], stack, depth) + ",{\"type\":\"null\"}]}";
        }

        var primitive = BuildPrimitive(type);

        if (primitive is not null)
        {
            return primitive;
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            return "{\"type\":\"string\"}";
        }

        if (type is IArrayTypeSymbol array)
        {
            return "{\"type\":\"array\",\"items\":" + BuildType(array.ElementType, stack, depth + 1) + "}";
        }

        if (type is INamedTypeSymbol named)
        {
            if (named.OriginalDefinition.TypeKind == TypeKind.Delegate)
            {
                return "{}";
            }

            var collection = TryCollectionElement(named, out var dictionaryValue);

            if (collection is not null)
            {
                return dictionaryValue
                    ? "{\"type\":\"object\",\"additionalProperties\":" + BuildType(collection, stack, depth + 1) + "}"
                    : "{\"type\":\"array\",\"items\":" + BuildType(collection, stack, depth + 1) + "}";
            }
        }

        if (depth >= MaxDepth || !stack.Add(type))
        {
            return "{}";
        }

        try
        {
            return BuildObject(type, stack, depth);
        }
        finally
        {
            stack.Remove(type);
        }
    }

    private static string? BuildPrimitive(ITypeSymbol type)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
                return "{\"type\":\"boolean\"}";
            case SpecialType.System_String:
                return "{\"type\":\"string\"}";
            case SpecialType.System_Byte:
            case SpecialType.System_SByte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
                return "{\"type\":\"integer\"}";
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
                return "{\"type\":\"integer\",\"format\":\"int32\"}";
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
                return "{\"type\":\"integer\",\"format\":\"int64\"}";
            case SpecialType.System_Single:
                return "{\"type\":\"number\",\"format\":\"float\"}";
            case SpecialType.System_Double:
                return "{\"type\":\"number\",\"format\":\"double\"}";
            case SpecialType.System_Decimal:
                return "{\"type\":\"number\"}";
        }

        var fullName = type.ToDisplayString();

        return fullName switch
        {
            "System.Guid" => "{\"type\":\"string\",\"format\":\"uuid\"}",
            "System.Uri" => "{\"type\":\"string\",\"format\":\"uri\"}",
            "System.DateTime" or "System.DateTimeOffset" => "{\"type\":\"string\",\"format\":\"date-time\"}",
            "System.DateOnly" => "{\"type\":\"string\",\"format\":\"date\"}",
            "System.TimeOnly" => "{\"type\":\"string\",\"format\":\"time\"}",
            "System.TimeSpan" => "{\"type\":\"string\",\"format\":\"duration\"}",
            _ => null,
        };
    }

    private static ITypeSymbol? TryCollectionElement(INamedTypeSymbol named, out bool dictionary)
    {
        dictionary = false;
        var name = named.OriginalDefinition.Name;
        var ns = named.OriginalDefinition.ContainingNamespace?.ToDisplayString();

        if (ns == "System.Collections.Generic")
        {
            if (name is "Dictionary" or "IDictionary" or "IReadOnlyDictionary")
            {
                if (named.TypeArguments.Length == 2)
                {
                    dictionary = true;
                    return named.TypeArguments[1];
                }

                return null;
            }

            if (name is "List" or "IList" or "IReadOnlyList" or "ICollection" or "IEnumerable")
            {
                return named.TypeArguments.Length == 1 ? named.TypeArguments[0] : null;
            }
        }

        if (ns == "System.Collections.Immutable"
            && name is "ImmutableArray" or "ImmutableList" or "IImmutableList")
        {
            return named.TypeArguments.Length == 1 ? named.TypeArguments[0] : null;
        }

        return null;
    }

    private static string BuildObject(ITypeSymbol type, HashSet<ITypeSymbol> stack, int depth)
    {
        var properties = new List<(string Name, string Schema, bool Required)>();

        foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
        {
            if (property.IsStatic
                || property.IsIndexer
                || property.Parameters.Length != 0
                || property.GetMethod is null
                || property.GetMethod.DeclaredAccessibility != Accessibility.Public
                || property.GetAttributes().Any(IsJsonIgnore))
            {
                continue;
            }

            var name = PropertyName(property);
            var schema = BuildType(property.Type, stack, depth + 1);
            var isRequired = property.IsRequired
                || (property.Type.IsValueType
                    && !(property.Type is INamedTypeSymbol nullable
                        && nullable.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T));

            properties.Add((name, schema, isRequired));
        }

        if (properties.Count == 0)
        {
            return "{\"type\":\"object\"}";
        }

        var builder = new StringBuilder();
        builder.Append("{\"type\":\"object\",\"properties\":{");

        for (var index = 0; index < properties.Count; index++)
        {
            if (index > 0)
            {
                builder.Append(',');
            }

            builder.Append(JsonString(properties[index].Name));
            builder.Append(':');
            builder.Append(properties[index].Schema);
        }

        builder.Append('}');

        var requiredNames = properties.Where(static item => item.Required).Select(static item => item.Name).ToList();

        if (requiredNames.Count > 0)
        {
            builder.Append(",\"required\":[");
            for (var index = 0; index < requiredNames.Count; index++)
            {
                if (index > 0)
                {
                    builder.Append(',');
                }

                builder.Append(JsonString(requiredNames[index]));
            }

            builder.Append(']');
        }

        builder.Append('}');
        return builder.ToString();
    }

    private static string PropertyName(IPropertySymbol property)
    {
        foreach (var attribute in property.GetAttributes())
        {
            if (attribute.AttributeClass?.Name == "JsonPropertyNameAttribute"
                && attribute.ConstructorArguments.Length == 1
                && attribute.ConstructorArguments[0].Value is string explicitName
                && !string.IsNullOrEmpty(explicitName))
            {
                return explicitName;
            }
        }

        var name = property.Name;

        if (name.Length == 0 || char.IsLower(name[0]))
        {
            return name;
        }

        return char.ToLowerInvariant(name[0]) + name.Substring(1);
    }

    private static bool IsJsonIgnore(AttributeData attribute)
        => attribute.AttributeClass?.Name == "JsonIgnoreAttribute"
            && attribute.AttributeClass.ContainingNamespace?.ToDisplayString() == "System.Text.Json.Serialization";

    private static string JsonString(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');

        foreach (var character in value)
        {
            switch (character)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (character < 0x20)
                    {
                        builder.Append("\\u");
                        builder.Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }
}
