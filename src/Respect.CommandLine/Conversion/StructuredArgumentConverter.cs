using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// The input properties a structured invocation accepts, resolved from a command's syntax or an
/// MCP tool projection.
/// </summary>
internal sealed class StructuredArgumentSchema
{
    private StructuredArgumentSchema(
        ImmutableArray<OptionDescriptor> options,
        ImmutableArray<ArgumentDescriptor> arguments,
        string? passthroughName,
        ImmutableHashSet<string> parameterNames,
        int maxSuggestions,
        bool strictRepeats,
        ImmutableArray<Diagnostic> diagnostics)
    {
        Options = options;
        Arguments = arguments;
        PassthroughName = passthroughName;
        ParameterNames = parameterNames;
        MaxSuggestions = maxSuggestions;
        StrictRepeats = strictRepeats;
        Diagnostics = diagnostics;
    }

    internal ImmutableArray<OptionDescriptor> Options { get; }

    internal ImmutableArray<ArgumentDescriptor> Arguments { get; }

    internal string? PassthroughName { get; }

    internal ImmutableHashSet<string> ParameterNames { get; }

    internal int MaxSuggestions { get; }

    internal bool StrictRepeats { get; }

    internal ImmutableArray<Diagnostic> Diagnostics { get; }

    internal static StructuredArgumentSchema Create(CommandSyntax syntax, int maxSuggestions, bool strictRepeats = false)
    {
        var arguments = ImmutableArray.CreateBuilder<ArgumentDescriptor>(syntax.Arguments.Length);
        var argumentNames = new HashSet<string>(StringComparer.Ordinal);
        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        ImmutableArray<Diagnostic>.Builder? diagnostics = null;

        foreach (var argument in syntax.Arguments)
        {
            if (argument is null)
            {
                continue;
            }

            if (!argumentNames.Add(argument.Name))
            {
                (diagnostics ??= ImmutableArray.CreateBuilder<Diagnostic>()).Add(Diagnostic.Error(
                    DiagnosticCodes.InvalidDescriptor,
                    $"Command '{syntax.Command.Name}' declares argument '{argument.Name}' more than once.",
                    argument.Name));
                continue;
            }

            arguments.Add(argument);
            names.Add(argument.Name);
        }

        var options = ImmutableArray.CreateBuilder<OptionDescriptor>(syntax.Options.Length);
        var optionNames = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string>? commandOptionNames = null;

        foreach (var declared in syntax.Command.Options)
        {
            if (declared is not null)
            {
                (commandOptionNames ??= new HashSet<string>(StringComparer.Ordinal)).Add(declared.Name);
            }
        }

        foreach (var option in syntax.Options)
        {
            if (option is null)
            {
                continue;
            }

            if (argumentNames.Contains(option.Name))
            {
                // Positional arguments and options are separate namespaces in argv. An
                // inherited or global option that happens to share an argument name therefore
                // does not make the command invalid; the structured property names the argument,
                // matching the MCP projection's reserved-name resolution. Only a descriptor that
                // declares both on the command itself is ambiguous and rejected.
                if (commandOptionNames?.Contains(option.Name) == true)
                {
                    (diagnostics ??= ImmutableArray.CreateBuilder<Diagnostic>()).Add(Diagnostic.Error(
                        DiagnosticCodes.InvalidDescriptor,
                        $"Command '{syntax.Command.Name}' declares option '--{option.Name}' and argument '{option.Name}' " +
                        "with the same name; bound values are resolved by name, so one would shadow the other.",
                        option.Name));
                }

                continue;
            }

            if (!optionNames.Add(option.Name))
            {
                (diagnostics ??= ImmutableArray.CreateBuilder<Diagnostic>()).Add(Diagnostic.Error(
                    DiagnosticCodes.InvalidDescriptor,
                    $"Command '{syntax.Command.Name}' declares option '--{option.Name}' more than once.",
                    option.Name));
                continue;
            }

            options.Add(option);
            names.Add(option.Name);
        }

        string? passthroughName = null;

        if (syntax.Command.AllowUnmatchedTokens && !names.Contains("passthrough"))
        {
            passthroughName = "passthrough";
            names.Add(passthroughName);
        }

        return new StructuredArgumentSchema(
            options.ToImmutable(),
            arguments.ToImmutable(),
            passthroughName,
            names.ToImmutable(),
            maxSuggestions,
            strictRepeats,
            diagnostics?.ToImmutable() ?? []);
    }

    internal static StructuredArgumentSchema Create(
        ImmutableArray<OptionDescriptor> options,
        ImmutableArray<ArgumentDescriptor> arguments,
        string? passthroughName,
        ImmutableHashSet<string> parameterNames,
        int maxSuggestions,
        bool strictRepeats = false)
    {
        var compactOptions = ImmutableArray.CreateBuilder<OptionDescriptor>(options.Length);

        foreach (var option in options)
        {
            if (option is not null)
            {
                compactOptions.Add(option);
            }
        }

        var compactArguments = ImmutableArray.CreateBuilder<ArgumentDescriptor>(arguments.Length);

        foreach (var argument in arguments)
        {
            if (argument is not null)
            {
                compactArguments.Add(argument);
            }
        }

        return new StructuredArgumentSchema(
            compactOptions.ToImmutable(),
            compactArguments.ToImmutable(),
            passthroughName,
            parameterNames,
            maxSuggestions,
            strictRepeats,
            []);
    }
}

/// <summary>
/// A property value read from structured input, without copying a JSON document into a node tree.
/// </summary>
internal readonly struct StructuredArgumentValue
{
    private readonly JsonElement _element;
    private readonly JsonNode? _node;
    private readonly byte _kind;
    private readonly bool _isNull;

    private StructuredArgumentValue(JsonElement element, JsonNode? node, byte kind, bool isNull)
    {
        _element = element;
        _node = node;
        _kind = kind;
        _isNull = isNull;
    }

    internal bool IsNull => _isNull;

    internal static StructuredArgumentValue FromElement(JsonElement element)
        => new(
            element,
            node: null,
            kind: 0,
            isNull: element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined);

    internal static StructuredArgumentValue FromNode(JsonNode? node)
    {
        if (node is null)
        {
            return new StructuredArgumentValue(default, node: null, kind: 1, isNull: true);
        }

        var isNull = node is JsonValue value
            && value.TryGetValue<JsonElement>(out var element)
            && element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined;

        return new StructuredArgumentValue(default, node, kind: 1, isNull);
    }

    internal bool TryGetElement(out JsonElement element)
    {
        if (_isNull)
        {
            element = default;
            return false;
        }

        if (_kind == 0)
        {
            element = _element;
            return element.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
        }

        return StructuredJson.TryGetElement(_node, out element)
            && element.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
    }

    internal bool TryGetBool(out bool value)
    {
        value = false;

        if (!TryGetElement(out var element))
        {
            return false;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                value = true;
                return true;
            case JsonValueKind.False:
                value = false;
                return true;
            default:
                return false;
        }
    }

    internal bool TryGetInt32(out int value)
    {
        value = 0;

        return TryGetElement(out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out value);
    }

    internal bool TryGetArray(out StructuredArgumentArray array)
    {
        if (_isNull)
        {
            array = default;
            return false;
        }

        if (_kind == 0)
        {
            if (_element.ValueKind != JsonValueKind.Array)
            {
                array = default;
                return false;
            }

            array = new StructuredArgumentArray(_element);
            return true;
        }

        if (_node is JsonArray nodeArray)
        {
            array = new StructuredArgumentArray(nodeArray);
            return true;
        }

        array = default;
        return false;
    }
}

/// <summary>
/// Iterates a structured array whether it came from a <see cref="JsonElement"/> or a node tree.
/// </summary>
internal ref struct StructuredArgumentArray
{
    private readonly JsonElement _element;
    private JsonElement.ArrayEnumerator _enumerator;
    private readonly JsonArray? _array;
    private readonly byte _kind;
    private int _index;

    internal StructuredArgumentArray(JsonElement element)
    {
        _element = element;
        _enumerator = element.EnumerateArray();
        _array = null;
        _kind = 0;
        _index = 0;
    }

    internal StructuredArgumentArray(JsonArray array)
    {
        _element = default;
        _enumerator = default;
        _array = array;
        _kind = 1;
        _index = 0;
    }

    internal int Count => _kind == 0 ? _element.GetArrayLength() : _array!.Count;

    internal bool MoveNext(out StructuredArgumentValue value)
    {
        if (_kind == 0)
        {
            if (_enumerator.MoveNext())
            {
                value = StructuredArgumentValue.FromElement(_enumerator.Current);
                return true;
            }
        }
        else if (_index < _array!.Count)
        {
            value = StructuredArgumentValue.FromNode(_array[_index++]);
            return true;
        }

        value = default;
        return false;
    }
}

/// <summary>
/// A structured argument object in any of the public input representations.
/// </summary>
internal readonly struct StructuredArgumentInput
{
    private readonly JsonElement _element;
    private readonly JsonObject? _object;
    private readonly IReadOnlyDictionary<string, JsonNode?>? _map;
    private readonly byte _kind;

    private StructuredArgumentInput(byte kind, JsonElement element, JsonObject? obj, IReadOnlyDictionary<string, JsonNode?>? map)
    {
        _kind = kind;
        _element = element;
        _object = obj;
        _map = map;
    }

    internal static StructuredArgumentInput FromElement(JsonElement element, string parameterName)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("Structured arguments must be a JSON object.", parameterName);
        }

        return new StructuredArgumentInput(0, element, null, null);
    }

    /// <summary>
    /// Detaches a <see cref="JsonElement"/> input from its source <see cref="JsonDocument"/> so
    /// an async run cannot observe the document after disposal or mutation.
    /// </summary>
    internal StructuredArgumentInput CloneElement()
        => _kind == 0 ? new StructuredArgumentInput(0, _element.Clone(), null, null) : this;

    internal static StructuredArgumentInput FromObject(JsonObject value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new StructuredArgumentInput(1, default, value, null);
    }

    internal static StructuredArgumentInput FromMap(IReadOnlyDictionary<string, JsonNode?> value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new StructuredArgumentInput(2, default, null, value);
    }

    internal void AppendNames(List<string> names)
    {
        switch (_kind)
        {
            case 0:
                foreach (var property in _element.EnumerateObject())
                {
                    names.Add(property.Name);
                }

                break;
            case 1:
                foreach (var pair in _object!)
                {
                    names.Add(pair.Key);
                }

                break;
            default:
                foreach (var key in _map!.Keys)
                {
                    names.Add(key);
                }

                break;
        }
    }

    /// <summary>
    /// Collects every value a property name occurs with. Raw <see cref="JsonElement"/> objects
    /// may repeat a property name; other representations are keyed maps and yield at most one.
    /// </summary>
    internal void CollectOccurrences(string name, List<StructuredArgumentValue> values)
    {
        switch (_kind)
        {
            case 0:
                foreach (var property in _element.EnumerateObject())
                {
                    if (string.Equals(property.Name, name, StringComparison.Ordinal))
                    {
                        values.Add(StructuredArgumentValue.FromElement(property.Value));
                    }
                }

                break;
            case 1:
                if (_object!.TryGetPropertyValue(name, out var node))
                {
                    values.Add(StructuredArgumentValue.FromNode(node));
                }

                break;
            default:
                if (_map!.TryGetValue(name, out var mapNode))
                {
                    values.Add(StructuredArgumentValue.FromNode(mapNode));
                }

                break;
        }
    }
}

internal sealed class StructuredArgumentPlan
{
    internal StructuredArgumentPlan(IReadOnlyList<string>? arguments, ImmutableArray<Diagnostic> diagnostics)
    {
        Arguments = arguments;
        Diagnostics = diagnostics;
    }

    internal IReadOnlyList<string>? Arguments { get; }

    internal ImmutableArray<Diagnostic> Diagnostics { get; }

    internal bool IsSuccess => Arguments is not null && Diagnostics.IsEmpty;
}

/// <summary>
/// Turns a structured argument object into literal CLI tokens using the descriptor as the schema.
/// </summary>
/// <remarks>
/// Missing required values and invalid allowed values are deliberately left to the engine's parser
/// and binders: that is what produces the same stable <c>RCL</c> diagnostics, suggestions, and
/// remedies a user sees on the command line. Only shape errors the CLI grammar cannot express —
/// unknown properties, wrong JSON kinds, an optional positional gap — are reported here.
/// </remarks>
internal static class StructuredArgumentConverter
{
    private const int MaxFlagOccurrences = 10_000;

    internal static StructuredArgumentPlan Plan(StructuredArgumentSchema schema, StructuredArgumentInput arguments)
    {
        var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
        var names = new List<string>();
        arguments.AppendNames(names);
        HashSet<string>? reportedUnknown = null;

        foreach (var name in names)
        {
            if (!schema.ParameterNames.Contains(name))
            {
                // Repeated unknown properties name the same mistake once.
                if (!(reportedUnknown ??= new HashSet<string>(StringComparer.Ordinal)).Add(name))
                {
                    continue;
                }

                var suggestions = schema.MaxSuggestions > 0
                    ? Suggestions.For(name, schema.ParameterNames, schema.MaxSuggestions)
                    : [];

                diagnostics.Add(new Diagnostic
                {
                    Code = DiagnosticCodes.UnknownOption,
                    Severity = DiagnosticSeverity.Error,
                    Message = $"Unknown argument '{name}'.",
                    Target = name,
                    Suggestions = suggestions,
                });
            }
        }

        var optionTokens = new List<string>();
        var positionalTokens = new List<string>();
        var passthroughTokens = new List<string>();
        var occurrences = new List<StructuredArgumentValue>();

        foreach (var option in schema.Options)
        {
            occurrences.Clear();
            arguments.CollectOccurrences(option.Name, occurrences);

            if (occurrences.Count == 0)
            {
                continue;
            }

            if (occurrences.Count > 1 && !option.Repeatable)
            {
                // A repeated property is a repeated option. Under StrictRepeats it is an error
                // exactly as on the command line; otherwise the last occurrence wins, which is
                // what the parser and binder would do with the same argv.
                if (schema.StrictRepeats)
                {
                    diagnostics.Add(Diagnostic.Error(
                        DiagnosticCodes.RepeatedOption,
                        $"Option '--{option.Name}' may be given only once.",
                        option.Name));
                    continue;
                }

                ConvertOption(option, occurrences[^1], optionTokens, diagnostics);
                continue;
            }

            foreach (var value in occurrences)
            {
                ConvertOption(option, value, optionTokens, diagnostics);
            }
        }

        ConvertArguments(schema.Arguments, arguments, positionalTokens, diagnostics);

        if (schema.PassthroughName is { } passthroughName)
        {
            occurrences.Clear();
            arguments.CollectOccurrences(passthroughName, occurrences);

            if (occurrences.Count > 1)
            {
                diagnostics.Add(InvalidValue(
                    passthroughName,
                    "property appears more than once in structured input."));
            }
            else if (occurrences.Count == 1)
            {
                ConvertPassthrough(passthroughName, occurrences[0], passthroughTokens, diagnostics);
            }
        }

        if (diagnostics.Count > 0)
        {
            return new StructuredArgumentPlan(null, diagnostics.ToImmutable());
        }

        var result = new List<string>(optionTokens.Count + positionalTokens.Count + passthroughTokens.Count + 2);
        result.AddRange(optionTokens);

        var suspicious = -1;

        for (var index = 0; index < positionalTokens.Count; index++)
        {
            if (LooksLikeCliOption(positionalTokens[index]))
            {
                suspicious = index;
                break;
            }
        }

        if (suspicious >= 0)
        {
            for (var index = 0; index < suspicious; index++)
            {
                result.Add(positionalTokens[index]);
            }

            result.Add("--");

            for (var index = suspicious; index < positionalTokens.Count; index++)
            {
                result.Add(positionalTokens[index]);
            }

            result.AddRange(passthroughTokens);
        }
        else
        {
            result.AddRange(positionalTokens);

            if (passthroughTokens.Count > 0)
            {
                result.Add("--");
                result.AddRange(passthroughTokens);
            }
        }

        return new StructuredArgumentPlan(result, []);
    }

    private static void ConvertOption(
        OptionDescriptor option,
        StructuredArgumentValue node,
        List<string> tokens,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        if (node.IsNull)
        {
            diagnostics.Add(InvalidValue(option.Name, "null is not accepted."));
            return;
        }

        if (option.Arity.IsFlag)
        {
            if (option.Repeatable)
            {
                if (!node.TryGetInt32(out var count) || count < 0)
                {
                    diagnostics.Add(InvalidValue(option.Name, "expected a non-negative integer occurrence count."));
                    return;
                }

                if (count > MaxFlagOccurrences)
                {
                    diagnostics.Add(InvalidValue(option.Name, $"expected at most {MaxFlagOccurrences} occurrences."));
                    return;
                }

                for (var index = 0; index < count; index++)
                {
                    tokens.Add("--" + option.Name);
                }

                return;
            }

            if (!node.TryGetBool(out var value))
            {
                diagnostics.Add(InvalidValue(option.Name, "expected a boolean."));
                return;
            }

            if (value)
            {
                tokens.Add("--" + option.Name);
            }
            else if (option.SupportsNegation)
            {
                tokens.Add("--" + option.GetNegatedName());
            }

            return;
        }

        if (!option.Repeatable && option.Arity.IsValueOptional && !option.Arity.IsVariadic)
        {
            ConvertOptionalValueOption(option, node, tokens, diagnostics);
            return;
        }

        var arrayShape = option.Repeatable || option.Arity.IsVariadic;

        if (!arrayShape)
        {
            if (!TryConvertScalar(node, option.ValueType, option.AllowedValues, out var token, out var expected))
            {
                diagnostics.Add(InvalidValue(option.Name, "expected " + expected + "."));
                return;
            }

            tokens.Add("--" + option.Name + "=" + token);
            return;
        }

        if (!node.TryGetArray(out var array))
        {
            diagnostics.Add(InvalidValue(option.Name, "expected an array."));
            return;
        }

        var values = new List<string>(array.Count);
        var elementIndex = 0;

        while (array.MoveNext(out var element))
        {
            if (!TryConvertScalar(element, option.ValueType, option.AllowedValues, out var token, out var expected))
            {
                diagnostics.Add(InvalidValue(option.Name, $"element {elementIndex} must be {expected}."));
                return;
            }

            values.Add(token!);
            elementIndex++;
        }

        if (!option.Repeatable)
        {
            if (values.Count < option.Arity.MinValues)
            {
                diagnostics.Add(InvalidValue(option.Name, $"expected at least {option.Arity.MinValues} value(s)."));
                return;
            }

            if (!option.Arity.IsUnbounded && values.Count > option.Arity.MaxValues)
            {
                diagnostics.Add(InvalidValue(option.Name, $"expected at most {option.Arity.MaxValues} value(s)."));
                return;
            }

            if (option.Arity.MinValues == 0)
            {
                if (values.Count == 0)
                {
                    tokens.Add("--" + option.Name);
                    return;
                }

                if (values.Count > 1)
                {
                    diagnostics.Add(InvalidValue(
                        option.Name,
                        "an option with an optional value takes one attached value per occurrence."));
                    return;
                }

                tokens.Add("--" + option.Name + "=" + values[0]);
                return;
            }

            if (values.Count == 0)
            {
                return;
            }

            for (var index = 1; index < values.Count; index++)
            {
                if (LooksLikeCliOption(values[index]))
                {
                    diagnostics.Add(InvalidValue(
                        option.Name,
                        $"element {index} cannot begin with '-' for a multi-value option."));
                    return;
                }
            }

            tokens.Add("--" + option.Name);
            tokens.AddRange(values);
            return;
        }

        if (values.Count == 0)
        {
            return;
        }

        if (option.Arity.MinValues == 0)
        {
            foreach (var value in values)
            {
                tokens.Add("--" + option.Name + "=" + value);
            }

            return;
        }

        if (values.Count < option.Arity.MinValues)
        {
            diagnostics.Add(InvalidValue(option.Name, $"expected at least {option.Arity.MinValues} value(s) per occurrence."));
            return;
        }

        if (option.Arity.MaxValues == 1)
        {
            foreach (var value in values)
            {
                tokens.Add("--" + option.Name + "=" + value);
            }

            return;
        }

        var groups = PartitionValues(values.Count, option.Arity.MinValues, option.Arity.MaxValues, option.Arity.IsUnbounded);

        if (groups is null)
        {
            diagnostics.Add(InvalidValue(
                option.Name,
                $"{values.Count} value(s) cannot be split into occurrences of {option.Arity.MinValues} to " +
                $"{option.Arity.MaxValues} values."));
            return;
        }

        var offset = 0;

        foreach (var size in groups)
        {
            for (var index = 1; index < size; index++)
            {
                if (LooksLikeCliOption(values[offset + index]))
                {
                    diagnostics.Add(InvalidValue(
                        option.Name,
                        $"element {offset + index} cannot begin with '-' for a multi-value option."));
                    return;
                }
            }

            offset += size;
        }

        offset = 0;

        foreach (var size in groups)
        {
            tokens.Add("--" + option.Name);

            for (var index = 0; index < size; index++)
            {
                tokens.Add(values[offset + index]);
            }

            offset += size;
        }
    }

    private static void ConvertOptionalValueOption(
        OptionDescriptor option,
        StructuredArgumentValue node,
        List<string> tokens,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        if (node.TryGetArray(out var array))
        {
            if (array.Count == 0)
            {
                // An explicit empty array is the structured spelling of the bare option
                // (`--pager`), which carries presence without an attached value.
                tokens.Add("--" + option.Name);
                return;
            }

            if (array.Count > 1)
            {
                diagnostics.Add(InvalidValue(
                    option.Name,
                    $"expected at most one value, found {array.Count}; use an empty array for a bare --{option.Name}."));
                return;
            }

            if (!array.MoveNext(out var element))
            {
                tokens.Add("--" + option.Name);
                return;
            }

            if (!TryConvertScalar(element, option.ValueType, option.AllowedValues, out var elementToken, out var elementExpected))
            {
                diagnostics.Add(InvalidValue(option.Name, "expected " + elementExpected + "."));
                return;
            }

            tokens.Add("--" + option.Name + "=" + elementToken);
            return;
        }

        if (!TryConvertScalar(node, option.ValueType, option.AllowedValues, out var token, out var expected))
        {
            diagnostics.Add(InvalidValue(option.Name, "expected " + expected + "."));
            return;
        }

        tokens.Add("--" + option.Name + "=" + token);
    }

    private static void ConvertArguments(
        ImmutableArray<ArgumentDescriptor> arguments,
        StructuredArgumentInput values,
        List<string> tokens,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        string? firstAbsent = null;

        var occurrences = new List<StructuredArgumentValue>();

        foreach (var argument in arguments)
        {
            if (argument is null)
            {
                continue;
            }

            occurrences.Clear();
            values.CollectOccurrences(argument.Name, occurrences);

            if (occurrences.Count == 0)
            {
                firstAbsent ??= argument.Name;
                continue;
            }

            if (firstAbsent is not null)
            {
                diagnostics.Add(Diagnostic.Error(
                    DiagnosticCodes.MissingRequiredArgument,
                    $"Argument '{firstAbsent}' must be supplied before '{argument.Name}'.",
                    firstAbsent));
                firstAbsent = null;
            }

            if (occurrences.Count > 1)
            {
                diagnostics.Add(InvalidValue(
                    argument.Name,
                    "property appears more than once in structured input."));
                continue;
            }

            var node = occurrences[0];

            if (argument.Arity.IsVariadic)
            {
                if (!node.TryGetArray(out var array))
                {
                    diagnostics.Add(InvalidValue(argument.Name, "expected an array."));
                    continue;
                }

                if (!argument.Arity.IsUnbounded && array.Count > argument.Arity.MaxValues)
                {
                    diagnostics.Add(InvalidValue(argument.Name, $"expected at most {argument.Arity.MaxValues} value(s)."));
                    continue;
                }

                var converted = new List<string>(array.Count);
                var failed = false;
                var elementIndex = 0;

                while (array.MoveNext(out var item))
                {
                    if (!TryConvertScalar(item, argument.ValueType, argument.AllowedValues, out var token, out var expected))
                    {
                        diagnostics.Add(InvalidValue(argument.Name, $"element {elementIndex} must be {expected}."));
                        failed = true;
                        break;
                    }

                    converted.Add(token!);
                    elementIndex++;
                }

                if (!failed)
                {
                    tokens.AddRange(converted);
                }

                continue;
            }

            if (!TryConvertScalar(node, argument.ValueType, argument.AllowedValues, out var scalar, out var scalarExpected))
            {
                diagnostics.Add(InvalidValue(argument.Name, "expected " + scalarExpected + "."));
                continue;
            }

            tokens.Add(scalar!);
        }
    }

    private static void ConvertPassthrough(
        string name,
        StructuredArgumentValue node,
        List<string> tokens,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        if (!node.TryGetArray(out var array))
        {
            diagnostics.Add(InvalidValue(name, "expected an array of strings."));
            return;
        }

        var elementIndex = 0;

        while (array.MoveNext(out var item))
        {
            if (!item.TryGetElement(out var element) || element.ValueKind != JsonValueKind.String)
            {
                diagnostics.Add(InvalidValue(name, $"element {elementIndex} must be a string."));
                return;
            }

            tokens.Add(element.GetString() ?? string.Empty);
            elementIndex++;
        }
    }

    private static bool TryConvertScalar(
        StructuredArgumentValue node,
        ValueTypeRef type,
        ImmutableArray<string> allowedValues,
        out string? token,
        out string expected)
    {
        token = null;
        expected = ExpectedText(type, allowedValues);

        if (!node.TryGetElement(out var element))
        {
            return false;
        }

        if (!allowedValues.IsEmpty)
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            token = element.GetString() ?? string.Empty;
            return true;
        }

        switch (type.Name)
        {
            case ValueTypeNames.Boolean:
                if (element.ValueKind == JsonValueKind.True)
                {
                    token = "true";
                    return true;
                }

                if (element.ValueKind == JsonValueKind.False)
                {
                    token = "false";
                    return true;
                }

                return false;

            case ValueTypeNames.Int32:
            case ValueTypeNames.Int64:
            case ValueTypeNames.Int16:
            case ValueTypeNames.SByte:
            case ValueTypeNames.Byte:
            case ValueTypeNames.UInt16:
            case ValueTypeNames.UInt32:
                if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out var signed))
                {
                    return false;
                }

                token = signed.ToString(CultureInfo.InvariantCulture);
                return true;

            case ValueTypeNames.UInt64:
                if (element.ValueKind != JsonValueKind.Number || !element.TryGetUInt64(out var unsigned))
                {
                    return false;
                }

                token = unsigned.ToString(CultureInfo.InvariantCulture);
                return true;

            case ValueTypeNames.Double:
            case ValueTypeNames.Single:
            case ValueTypeNames.Decimal:
                if (element.ValueKind != JsonValueKind.Number)
                {
                    return false;
                }

                token = element.GetRawText();
                return true;

            default:
                if (element.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                token = element.GetString() ?? string.Empty;
                return true;
        }
    }

    private static string ExpectedText(ValueTypeRef type, ImmutableArray<string> allowedValues)
    {
        if (!allowedValues.IsEmpty)
        {
            return "one of: " + string.Join(", ", allowedValues);
        }

        return type.Name switch
        {
            ValueTypeNames.Boolean => "a boolean",
            ValueTypeNames.Int32 or ValueTypeNames.Int64 or ValueTypeNames.Int16
                or ValueTypeNames.SByte or ValueTypeNames.Byte or ValueTypeNames.UInt16
                or ValueTypeNames.UInt32 or ValueTypeNames.UInt64 => "an integer",
            ValueTypeNames.Double or ValueTypeNames.Single or ValueTypeNames.Decimal => "a number",
            _ => "a string",
        };
    }

    private static List<int>? PartitionValues(int count, int minimum, int maximum, bool unbounded)
    {
        if (unbounded)
        {
            return [count];
        }

        if (count <= 0 || minimum <= 0 || maximum < minimum)
        {
            return minimum == 0 && count == 0 ? [] : null;
        }

        // The fewest occurrences capable of holding count values. Every count in
        // [groups * minimum, groups * maximum] is then feasible; distributing one extra value at
        // a time keeps every occurrence balanced within the allowed range.
        var groups = (int)(((long)count + maximum - 1) / maximum);

        if ((long)groups * minimum > count || (long)groups * maximum < count)
        {
            return null;
        }

        var sizes = new List<int>(groups);
        var baseSize = count / groups;
        var remainder = count % groups;

        for (var index = 0; index < groups; index++)
        {
            sizes.Add(baseSize + (index < remainder ? 1 : 0));
        }

        return sizes;
    }

    private static bool LooksLikeCliOption(string token)
        => token.Length >= 2 && token[0] == '-';

    private static Diagnostic InvalidValue(string name, string detail)
        => Diagnostic.Error(DiagnosticCodes.InvalidValue, $"Invalid value for '{name}': {detail}", name);
}
