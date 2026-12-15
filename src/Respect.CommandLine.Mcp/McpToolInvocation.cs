using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

internal sealed class McpToolCallPlan
{
    internal McpToolCallPlan(IReadOnlyList<string>? arguments, ImmutableArray<Diagnostic> diagnostics)
    {
        Arguments = arguments;
        Diagnostics = diagnostics;
    }

    internal IReadOnlyList<string>? Arguments { get; }

    internal ImmutableArray<Diagnostic> Diagnostics { get; }

    internal bool IsSuccess => Arguments is not null && Diagnostics.IsEmpty;
}

/// <summary>
/// Turns a tool call's JSON arguments into a literal command line.
/// </summary>
/// <remarks>
/// The descriptor is the schema, so conversion is deterministic and lives beside projection.
/// Missing required values and invalid allowed values are deliberately left to the engine's
/// parser and binders: that is what produces the same stable <c>RCL</c> diagnostics, suggestions,
/// and remedies a user sees on the command line. Only shape errors the CLI grammar cannot express
/// — unknown properties, wrong JSON kinds, an optional positional gap — are reported here.
/// </remarks>
internal static class McpToolInvocation
{
    private const int MaxFlagOccurrences = 10_000;

    internal static McpToolCallPlan Plan(McpTool tool, JsonObject arguments, int maxSuggestions)
    {
        var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();

        foreach (var pair in arguments)
        {
            if (!tool.Parameters.ContainsKey(pair.Key))
            {
                var suggestions = maxSuggestions > 0
                    ? Suggestions.For(pair.Key, tool.Parameters.Keys, maxSuggestions)
                    : [];

                diagnostics.Add(new Diagnostic
                {
                    Code = DiagnosticCodes.UnknownOption,
                    Severity = DiagnosticSeverity.Error,
                    Message = $"Unknown argument '{pair.Key}'.",
                    Target = pair.Key,
                    Suggestions = suggestions,
                });
            }
        }

        var optionTokens = new List<string>();
        var positionalTokens = new List<string>();
        var passthroughTokens = new List<string>();

        foreach (var option in tool.Options)
        {
            if (arguments.TryGetPropertyValue(option.Name, out var node))
            {
                ConvertOption(option, node, optionTokens, diagnostics);
            }
        }

        ConvertArguments(tool.Arguments, arguments, positionalTokens, diagnostics);

        if (tool.PassthroughName is { } passthroughName
            && arguments.TryGetPropertyValue(passthroughName, out var passthroughNode))
        {
            ConvertPassthrough(passthroughName, passthroughNode, passthroughTokens, diagnostics);
        }

        if (diagnostics.Count > 0)
        {
            return new McpToolCallPlan(null, diagnostics.ToImmutable());
        }

        var result = new List<string>(tool.Command.Path.Length + optionTokens.Count + positionalTokens.Count + passthroughTokens.Count + 2);
        result.AddRange(tool.Command.Path);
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

        return new McpToolCallPlan(result, []);
    }

    internal static CommandExecutionResult Failure(McpTool tool, ImmutableArray<Diagnostic> diagnostics)
        => Failure(tool, diagnostics, ExitCodes.UsageError);

    internal static CommandExecutionResult Failure(
        McpTool tool,
        ImmutableArray<Diagnostic> diagnostics,
        int exitCode)
    {
        var envelope = new OutputEnvelope
        {
            Command = tool.Command.Path.IsDefaultOrEmpty ? null : string.Join(' ', tool.Command.Path),
            CommandId = tool.Command.Id,
            Status = OutputEnvelope.StatusFor(exitCode),
            ExitCode = exitCode,
            Data = null,
            NextCommands = [],
            Diagnostics = diagnostics,
        };

        return new CommandExecutionResult
        {
            ExitCode = exitCode,
            Envelope = envelope,
            Text = string.Empty,
        };
    }

    internal static CommandExecutionResult PolicyFailure(McpTool tool, Diagnostic diagnostic)
        => Failure(tool, [diagnostic], ExitCodes.Failure);

    internal static JsonObject RedactArguments(McpTool tool, JsonObject arguments)
    {
        var redacted = new JsonObject();

        foreach (var pair in arguments)
        {
            if (!tool.Parameters.TryGetValue(pair.Key, out var parameter)
                || parameter.Kind == McpParameterKind.Passthrough
                || parameter.Option?.Secret == true
                || parameter.Argument?.Secret == true)
            {
                redacted[pair.Key] = JsonValue.Create(Redaction.Marker);
            }
            else
            {
                redacted[pair.Key] = pair.Value?.DeepClone();
            }
        }

        return redacted;
    }

    private static void ConvertOption(
        OptionDescriptor option,
        JsonNode? node,
        List<string> tokens,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        if (node is null)
        {
            diagnostics.Add(InvalidValue(option.Name, "null is not accepted."));
            return;
        }

        if (option.Arity.IsFlag)
        {
            if (option.Repeatable)
            {
                if (!McpJson.TryGetInt32(node, out var count) || count < 0)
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

            if (!McpJson.TryGetBool(node, out var value))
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

        if (node is not JsonArray array)
        {
            diagnostics.Add(InvalidValue(option.Name, "expected an array."));
            return;
        }

        var values = new List<string>(array.Count);

        for (var index = 0; index < array.Count; index++)
        {
            if (!TryConvertScalar(array[index], option.ValueType, option.AllowedValues, out var token, out var expected))
            {
                diagnostics.Add(InvalidValue(option.Name, $"element {index} must be {expected}."));
                return;
            }

            values.Add(token!);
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

    private static void ConvertArguments(
        ImmutableArray<ArgumentDescriptor> arguments,
        JsonObject values,
        List<string> tokens,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        string? firstAbsent = null;

        foreach (var argument in arguments)
        {
            if (argument is null)
            {
                continue;
            }

            if (!values.TryGetPropertyValue(argument.Name, out var node))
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

            if (argument.Arity.IsVariadic)
            {
                if (node is not JsonArray array)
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

                for (var index = 0; index < array.Count; index++)
                {
                    if (!TryConvertScalar(array[index], argument.ValueType, argument.AllowedValues, out var token, out var expected))
                    {
                        diagnostics.Add(InvalidValue(argument.Name, $"element {index} must be {expected}."));
                        failed = true;
                        break;
                    }

                    converted.Add(token!);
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
        JsonNode? node,
        List<string> tokens,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        if (node is not JsonArray array)
        {
            diagnostics.Add(InvalidValue(name, "expected an array of strings."));
            return;
        }

        for (var index = 0; index < array.Count; index++)
        {
            if (!McpJson.TryGetElement(array[index], out var element) || element.ValueKind != JsonValueKind.String)
            {
                diagnostics.Add(InvalidValue(name, $"element {index} must be a string."));
                return;
            }

            tokens.Add(element.GetString() ?? string.Empty);
        }
    }

    private static bool TryConvertScalar(
        JsonNode? node,
        ValueTypeRef type,
        ImmutableArray<string> allowedValues,
        out string? token,
        out string expected)
    {
        token = null;
        expected = ExpectedText(type, allowedValues);

        if (node is null || !McpJson.TryGetElement(node, out var element))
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
        var groups = new List<int>();
        var remaining = count;

        while (remaining > 0)
        {
            if (unbounded)
            {
                groups.Add(remaining);
                break;
            }

            if (maximum <= 0)
            {
                return null;
            }

            var take = Math.Min(maximum, remaining);
            var left = remaining - take;

            if (left > 0 && left < minimum)
            {
                var adjusted = remaining - minimum;

                if (adjusted >= minimum && adjusted <= maximum)
                {
                    take = adjusted;
                }
                else
                {
                    return null;
                }
            }

            if (take < minimum)
            {
                return null;
            }

            groups.Add(take);
            remaining -= take;
        }

        return groups;
    }

    private static bool LooksLikeCliOption(string token)
        => token.Length >= 2 && token[0] == '-';

    private static Diagnostic InvalidValue(string name, string detail)
        => Diagnostic.Error(DiagnosticCodes.InvalidValue, $"Invalid value for '{name}': {detail}", name);
}
