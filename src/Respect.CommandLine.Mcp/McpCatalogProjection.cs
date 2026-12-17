using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

internal enum McpParameterKind
{
    Option,
    Argument,
    Passthrough,
}

internal sealed class McpParameter
{
    internal required McpParameterKind Kind { get; init; }

    internal required string Name { get; init; }

    internal OptionDescriptor? Option { get; init; }

    internal ArgumentDescriptor? Argument { get; init; }
}

internal sealed class McpTool
{
    internal required CatalogCommand Command { get; init; }

    internal required string Name { get; init; }

    internal required string Title { get; init; }

    internal required string Description { get; init; }

    internal required byte[] InputSchemaJson { get; init; }

    internal required byte[] OutputSchemaJson { get; init; }

    internal required byte[] AnnotationsJson { get; init; }

    internal required ImmutableArray<OptionDescriptor> Options { get; init; }

    internal required ImmutableArray<ArgumentDescriptor> Arguments { get; init; }

    internal required string? PassthroughName { get; init; }

    internal required ImmutableDictionary<string, McpParameter> Parameters { get; init; }

    internal required ImmutableHashSet<string> ParameterNames { get; init; }

    internal required CommandEffect Effects { get; init; }

    internal required bool ReadOnly { get; init; }

    internal bool Destructive
        => !ReadOnly && (Effects & (CommandEffect.FileWrite | CommandEffect.FileDelete)) != 0;
}

internal sealed record McpDeniedTool(McpTool Tool, string Reason);

/// <summary>
/// A resolved view of one catalog snapshot as MCP tools.
/// </summary>
internal sealed class McpCatalogProjection
{
    private readonly McpServerIdentity _identity;
    private readonly bool _exposeResources;
    private readonly bool _supportsCatalogChanges;
    private readonly object _cacheGate = new();
    private readonly McpSerializedJson?[] _toolsArrays = new McpSerializedJson?[3];
    private readonly McpSerializedJson?[] _toolsListResults = new McpSerializedJson?[4];
    private McpSerializedJson? _manifestJson;
    private int _manifestObserved;

    internal McpCatalogProjection(
        CommandCatalog catalog,
        ImmutableArray<McpTool> tools,
        ImmutableDictionary<string, McpTool> toolsByName,
        ImmutableDictionary<string, McpDeniedTool> deniedToolsByName,
        ImmutableDictionary<string, McpTool> toolsByCommandId,
        int maxSuggestions,
        McpServerIdentity identity,
        bool exposeResources,
        bool supportsCatalogChanges)
    {
        Catalog = catalog;
        Tools = tools;
        ToolsByName = toolsByName;
        DeniedToolsByName = deniedToolsByName;
        ToolsByCommandId = toolsByCommandId;
        MaxSuggestions = maxSuggestions;
        _identity = identity;
        _exposeResources = exposeResources;
        _supportsCatalogChanges = supportsCatalogChanges;
    }

    internal CommandCatalog Catalog { get; }

    internal ImmutableArray<McpTool> Tools { get; }

    internal ImmutableDictionary<string, McpTool> ToolsByName { get; }

    internal ImmutableDictionary<string, McpDeniedTool> DeniedToolsByName { get; }

    internal ImmutableDictionary<string, McpTool> ToolsByCommandId { get; }

    internal int MaxSuggestions { get; }

    internal bool TryGetToolByCommandId(CommandId id, out McpTool? tool)
        => ToolsByCommandId.TryGetValue(id.Value, out tool);

    internal static McpCatalogProjection Build(
        CommandCatalog catalog,
        ApplicationOptions applicationOptions,
        McpOptions options,
        McpSecurityPolicy security,
        McpServerIdentity identity,
        bool supportsCatalogChanges)
    {
        var tools = ImmutableArray.CreateBuilder<McpTool>();
        var byName = ImmutableDictionary.CreateBuilder<string, McpTool>(StringComparer.Ordinal);
        var deniedByName = ImmutableDictionary.CreateBuilder<string, McpDeniedTool>(StringComparer.Ordinal);
        var byCommandId = ImmutableDictionary.CreateBuilder<string, McpTool>(StringComparer.Ordinal);
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        var maxSuggestions = Math.Max(0, applicationOptions.Parser.MaxSuggestions);
        var outputSchemas = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var annotationsCache = new Dictionary<(bool ReadOnly, bool Destructive, CommandEffect Effects), byte[]>();
        var schemaBuffer = new McpBufferWriter(512);
        using var schemaWriter = new Utf8JsonWriter(schemaBuffer);

        foreach (var command in catalog.EnumerateAll())
        {
            if (!ShouldExpose(command, options))
            {
                continue;
            }

            var tool = BuildTool(
                catalog,
                command,
                applicationOptions,
                options,
                usedNames,
                outputSchemas,
                annotationsCache,
                schemaBuffer,
                schemaWriter);
            var access = security.Evaluate(tool);

            if (!access.Allowed)
            {
                deniedByName[tool.Name] = new McpDeniedTool(tool, access.Reason ?? "Denied by security policy.");
                continue;
            }

            tools.Add(tool);
            byName[tool.Name] = tool;
            byCommandId[tool.Command.Id.Value] = tool;
        }

        return new McpCatalogProjection(
            catalog,
            tools.ToImmutable(),
            byName.ToImmutable(),
            deniedByName.ToImmutable(),
            byCommandId.ToImmutable(),
            maxSuggestions,
            identity,
            options.ExposeResources,
            supportsCatalogChanges);
    }

    private static bool ShouldExpose(CatalogCommand command, McpOptions options)
    {
        var id = command.Id.Value;

        if (string.Equals(id, McpCommands.GroupId.Value, StringComparison.Ordinal)
            || id.StartsWith("respect.mcp.", StringComparison.Ordinal)
            || string.Equals(command.SourceId, McpCommands.SourceId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!options.IncludeBuiltInCommands
            && (string.Equals(id, "respect.completion", StringComparison.Ordinal)
                || id.StartsWith("respect.completion.", StringComparison.Ordinal)
                || string.Equals(command.SourceId, "respect.completion", StringComparison.Ordinal)))
        {
            return false;
        }

        if (!options.IncludeHidden && command.Descriptor.Visibility == CommandVisibility.Hidden)
        {
            return false;
        }

        if (command.HasChildren)
        {
            return false;
        }

        return options.ToolFilter is not { } filter || filter(command);
    }

    private static McpTool BuildTool(
        CommandCatalog catalog,
        CatalogCommand command,
        ApplicationOptions applicationOptions,
        McpOptions options,
        HashSet<string> usedNames,
        Dictionary<string, byte[]> outputSchemas,
        Dictionary<(bool ReadOnly, bool Destructive, CommandEffect Effects), byte[]> annotationsCache,
        McpBufferWriter schemaBuffer,
        Utf8JsonWriter schemaWriter)
    {
        var descriptor = command.Descriptor;
        var arguments = descriptor.Arguments;

        var argumentNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var argument in arguments)
        {
            if (argument is not null)
            {
                argumentNames.Add(argument.Name);
            }
        }

        var reservedNames = new HashSet<string>(argumentNames, StringComparer.Ordinal);
        var effectiveOptions = new List<OptionDescriptor>();
        var visibleOptions = new List<OptionDescriptor>();

        foreach (var option in descriptor.Options)
        {
            if (option is null || !reservedNames.Add(option.Name))
            {
                continue;
            }

            effectiveOptions.Add(option);

            if (options.IncludeHidden || !option.Hidden)
            {
                visibleOptions.Add(option);
            }
        }

        foreach (var option in catalog.GetRecursiveOptions(command))
        {
            if (option is null || !reservedNames.Add(option.Name))
            {
                continue;
            }

            effectiveOptions.Add(option);

            if (options.IncludeHidden || !option.Hidden)
            {
                visibleOptions.Add(option);
            }
        }

        var parameters = ImmutableDictionary.CreateBuilder<string, McpParameter>(StringComparer.Ordinal);
        var properties = new JsonObject();
        var required = new JsonArray();

        foreach (var option in visibleOptions)
        {
            parameters.Add(option.Name, new McpParameter
            {
                Kind = McpParameterKind.Option,
                Name = option.Name,
                Option = option,
            });

            properties[option.Name] = BuildOptionSchema(option);

            if (option.Required)
            {
                required.Add((JsonNode?)JsonValue.Create(option.Name));
            }
        }

        foreach (var argument in arguments)
        {
            if (argument is null)
            {
                continue;
            }

            parameters.Add(argument.Name, new McpParameter
            {
                Kind = McpParameterKind.Argument,
                Name = argument.Name,
                Argument = argument,
            });

            properties[argument.Name] = BuildArgumentSchema(argument);

            if (argument.IsRequired)
            {
                required.Add((JsonNode?)JsonValue.Create(argument.Name));
            }
        }

        string? passthroughName = null;

        if (descriptor.AllowUnmatchedTokens && !parameters.ContainsKey("passthrough"))
        {
            passthroughName = "passthrough";
            parameters.Add(passthroughName, new McpParameter
            {
                Kind = McpParameterKind.Passthrough,
                Name = passthroughName,
            });

            properties[passthroughName] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject { ["type"] = "string" },
                ["description"] = "Additional raw CLI tokens forwarded after --.",
            };
        }

        var inputSchema = new JsonObject
        {
            ["type"] = "object",
        };

        if (properties.Count > 0)
        {
            inputSchema["properties"] = properties;
        }

        if (required.Count > 0)
        {
            inputSchema["required"] = required;
        }

        inputSchema["additionalProperties"] = false;

        var pathText = command.Path.IsDefaultOrEmpty ? command.Name : string.Join(' ', command.Path);
        var title = string.IsNullOrWhiteSpace(applicationOptions.Name)
            ? pathText
            : applicationOptions.Name + " " + pathText;

        var effects = descriptor.Effects;

        foreach (var option in effectiveOptions)
        {
            effects |= option.Effects;
        }

        foreach (var argument in arguments)
        {
            if (argument is not null)
            {
                effects |= argument.Effects;
            }
        }

        var readOnly = descriptor.Execution == CommandExecutionMode.ReadOnly
            && (effects & (CommandEffect.FileWrite | CommandEffect.FileDelete)) == 0;
        var destructive = !readOnly
            && (effects & (CommandEffect.FileWrite | CommandEffect.FileDelete)) != 0;
        var outputSchemaJson = GetOutputSchemaJson(descriptor.OutputSchema, outputSchemas);
        var annotationsKey = (readOnly, destructive, effects);

        if (!annotationsCache.TryGetValue(annotationsKey, out var annotationsJson))
        {
            annotationsJson = BuildAnnotationsJson(readOnly, destructive, effects);
            annotationsCache[annotationsKey] = annotationsJson;
        }

        var name = MakeToolName(descriptor.Id, usedNames);
        schemaBuffer.Clear();
        schemaWriter.Reset(schemaBuffer);
        inputSchema.WriteTo(schemaWriter);
        schemaWriter.Flush();
        var inputSchemaJson = schemaBuffer.ToArray();

        var tool = new McpTool
        {
            Command = command,
            Name = name,
            Title = title,
            Description = BuildCommandDescription(descriptor, pathText),
            InputSchemaJson = inputSchemaJson,
            OutputSchemaJson = outputSchemaJson,
            AnnotationsJson = annotationsJson,
            Options = [.. visibleOptions],
            Arguments = arguments,
            PassthroughName = passthroughName,
            Parameters = parameters.ToImmutable(),
            ParameterNames = ImmutableHashSet.CreateRange(StringComparer.Ordinal, parameters.Keys),
            Effects = effects,
            ReadOnly = readOnly,
        };

        usedNames.Add(name);
        return tool;
    }

    private static string MakeToolName(CommandId id, HashSet<string> existing)
    {
        var value = id.Value;

        if (value.Length > 128)
        {
            var hash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))
                .ToLowerInvariant()[..8];

            value = value[..119] + "-" + hash;
        }

        if (!existing.Contains(value))
        {
            return value;
        }

        for (var suffix = 2; ; suffix++)
        {
            var suffixText = "-" + suffix.ToString(CultureInfo.InvariantCulture);
            var trimmed = value[..Math.Min(value.Length, 128 - suffixText.Length)] + suffixText;

            if (!existing.Contains(trimmed))
            {
                return trimmed;
            }
        }
    }

    private static string BuildCommandDescription(CommandDescriptor descriptor, string pathText)
    {
        var summary = NullIfWhiteSpace(descriptor.Summary);
        var description = NullIfWhiteSpace(descriptor.Description);

        var text = (summary, description) switch
        {
            (null, null) => $"Run '{pathText}'.",
            (null, { } d) => d,
            ({ } s, null) => s,
            ({ } s, { } d) when string.Equals(s, d, StringComparison.Ordinal) => s,
            ({ } s, { } d) => s + "\n\n" + d,
        };

        if (descriptor.Visibility == CommandVisibility.Deprecated)
        {
            var notice = NullIfWhiteSpace(descriptor.DeprecationMessage);
            text += notice is null ? "\n\nDeprecated." : "\n\nDeprecated: " + notice;
        }

        return text;
    }

    private static JsonObject BuildOptionSchema(OptionDescriptor option)
    {
        var schema = new JsonObject();
        var notes = new List<string>();

        var description = Describe(option.Summary, option.Description);
        if (description is not null)
        {
            notes.Add(description);
        }

        if (option.Arity.IsFlag)
        {
            if (option.Repeatable)
            {
                schema["type"] = "integer";
                schema["minimum"] = JsonValue.Create(0);
                notes.Add("Number of occurrences of --" + option.Name + "; 0 omits the flag.");
            }
            else
            {
                schema["type"] = "boolean";

                if (!option.Secret && option.DefaultValue is { } flagDefault && TryParseBoolText(flagDefault, out var boolDefault))
                {
                    schema["default"] = JsonValue.Create(boolDefault);
                }

                if (option.SupportsNegation)
                {
                    notes.Add("Set to false to pass --" + option.GetNegatedName() + ".");
                }
            }
        }
        else if (option.Repeatable || option.Arity.IsVariadic)
        {
            var items = BuildScalarSchema(option.ValueType, option.AllowedValues, option.Secret, defaultValue: null, forItem: true);
            schema["type"] = "array";
            schema["items"] = items;

            if (option.Arity.MinValues > 0)
            {
                schema["minItems"] = JsonValue.Create(option.Arity.MinValues);
            }

            if (!option.Repeatable && !option.Arity.IsUnbounded)
            {
                schema["maxItems"] = JsonValue.Create(option.Arity.MaxValues);
            }
        }
        else
        {
            schema = BuildScalarSchema(
                option.ValueType,
                option.AllowedValues,
                option.Secret,
                option.DefaultValue,
                forItem: false);
        }

        if (option.Secret)
        {
            schema["writeOnly"] = true;
        }

        if (notes.Count > 0)
        {
            schema["description"] = string.Join("\n\n", notes);
        }

        return schema;
    }

    private static JsonObject BuildArgumentSchema(ArgumentDescriptor argument)
    {
        JsonObject schema;

        if (argument.Arity.IsVariadic)
        {
            var items = BuildScalarSchema(
                argument.ValueType,
                argument.AllowedValues,
                argument.Secret,
                defaultValue: null,
                forItem: true);

            schema = new JsonObject
            {
                ["type"] = "array",
                ["items"] = items,
            };

            if (argument.Arity.MinValues > 0)
            {
                schema["minItems"] = JsonValue.Create(argument.Arity.MinValues);
            }

            if (!argument.Arity.IsUnbounded)
            {
                schema["maxItems"] = JsonValue.Create(argument.Arity.MaxValues);
            }
        }
        else
        {
            schema = BuildScalarSchema(
                argument.ValueType,
                argument.AllowedValues,
                argument.Secret,
                argument.DefaultValue,
                forItem: false);
        }

        if (argument.Secret)
        {
            schema["writeOnly"] = true;
        }

        var description = Describe(argument.Summary, argument.Description);
        if (description is not null)
        {
            schema["description"] = description;
        }

        return schema;
    }

    private static JsonObject BuildScalarSchema(
        ValueTypeRef type,
        ImmutableArray<string> allowedValues,
        bool secret,
        string? defaultValue,
        bool forItem)
    {
        var schema = new JsonObject();

        if (!allowedValues.IsEmpty)
        {
            schema["type"] = "string";
            schema["enum"] = McpJson.StringArray(allowedValues);

            if (!forItem && !secret && defaultValue is not null && CanonicalAllowedValue(allowedValues, defaultValue) is { } canonical)
            {
                schema["default"] = JsonValue.Create(canonical);
            }

            return schema;
        }

        switch (type.Name)
        {
            case ValueTypeNames.Boolean:
                schema["type"] = "boolean";

                if (!forItem && !secret && defaultValue is not null && TryParseBoolText(defaultValue, out var flagDefault))
                {
                    schema["default"] = JsonValue.Create(flagDefault);
                }

                break;

            case ValueTypeNames.Int32:
                schema["type"] = "integer";
                schema["format"] = "int32";
                schema["minimum"] = JsonValue.Create(int.MinValue);
                schema["maximum"] = JsonValue.Create(int.MaxValue);
                AddIntegerDefault(schema, ValueTypeNames.Int32, secret, forItem, defaultValue);
                break;

            case ValueTypeNames.Int64:
                schema["type"] = "integer";
                schema["format"] = "int64";
                AddIntegerDefault(schema, ValueTypeNames.Int64, secret, forItem, defaultValue);
                break;

            case ValueTypeNames.Int16:
                schema["type"] = "integer";
                schema["minimum"] = JsonValue.Create(short.MinValue);
                schema["maximum"] = JsonValue.Create(short.MaxValue);
                AddIntegerDefault(schema, ValueTypeNames.Int16, secret, forItem, defaultValue);
                break;

            case ValueTypeNames.SByte:
                schema["type"] = "integer";
                schema["minimum"] = JsonValue.Create(sbyte.MinValue);
                schema["maximum"] = JsonValue.Create(sbyte.MaxValue);
                AddIntegerDefault(schema, ValueTypeNames.SByte, secret, forItem, defaultValue);
                break;

            case ValueTypeNames.Byte:
                schema["type"] = "integer";
                schema["minimum"] = JsonValue.Create(byte.MinValue);
                schema["maximum"] = JsonValue.Create(byte.MaxValue);
                AddIntegerDefault(schema, ValueTypeNames.Byte, secret, forItem, defaultValue);
                break;

            case ValueTypeNames.UInt16:
                schema["type"] = "integer";
                schema["minimum"] = JsonValue.Create(ushort.MinValue);
                schema["maximum"] = JsonValue.Create(ushort.MaxValue);
                AddIntegerDefault(schema, ValueTypeNames.UInt16, secret, forItem, defaultValue);
                break;

            case ValueTypeNames.UInt32:
                schema["type"] = "integer";
                schema["minimum"] = JsonValue.Create(uint.MinValue);
                schema["maximum"] = JsonValue.Create(uint.MaxValue);
                AddIntegerDefault(schema, ValueTypeNames.UInt32, secret, forItem, defaultValue);
                break;

            case ValueTypeNames.UInt64:
                schema["type"] = "integer";
                schema["minimum"] = JsonValue.Create(0);
                schema["maximum"] = JsonValue.Create(ulong.MaxValue);
                AddIntegerDefault(schema, ValueTypeNames.UInt64, secret, forItem, defaultValue);
                break;

            case ValueTypeNames.Double:
                schema["type"] = "number";
                schema["format"] = "double";
                AddFloatingDefault(schema, secret, forItem, defaultValue);
                break;

            case ValueTypeNames.Single:
                schema["type"] = "number";
                schema["format"] = "float";
                AddFloatingDefault(schema, secret, forItem, defaultValue);
                break;

            case ValueTypeNames.Decimal:
                schema["type"] = "number";
                AddDecimalDefault(schema, secret, forItem, defaultValue);
                break;

            default:
                schema["type"] = "string";

                if (string.Equals(type.Name, ValueTypeNames.Guid, StringComparison.Ordinal))
                {
                    schema["format"] = "uuid";
                }
                else if (string.Equals(type.Name, ValueTypeNames.Uri, StringComparison.Ordinal))
                {
                    schema["format"] = "uri";
                }
                else if (string.Equals(type.Name, ValueTypeNames.DateTimeOffset, StringComparison.Ordinal))
                {
                    schema["format"] = "date-time";
                }
                else if (string.Equals(type.Name, ValueTypeNames.DateOnly, StringComparison.Ordinal))
                {
                    schema["format"] = "date";
                }
                else if (string.Equals(type.Name, ValueTypeNames.TimeOnly, StringComparison.Ordinal))
                {
                    schema["format"] = "time";
                }

                if (!forItem && !secret && defaultValue is not null)
                {
                    schema["default"] = JsonValue.Create(defaultValue);
                }

                break;
        }

        return schema;
    }

    private static void AddIntegerDefault(
        JsonObject schema,
        string typeName,
        bool secret,
        bool forItem,
        string? defaultValue)
    {
        if (forItem || secret || defaultValue is null)
        {
            return;
        }

        if (string.Equals(typeName, ValueTypeNames.UInt64, StringComparison.Ordinal))
        {
            if (ulong.TryParse(defaultValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unsigned))
            {
                schema["default"] = JsonValue.Create(unsigned);
            }

            return;
        }

        if (long.TryParse(defaultValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var signed))
        {
            schema["default"] = JsonValue.Create(signed);
        }
    }

    private static void AddFloatingDefault(
        JsonObject schema,
        bool secret,
        bool forItem,
        string? defaultValue)
    {
        if (forItem || secret || defaultValue is null)
        {
            return;
        }

        if (double.TryParse(defaultValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            && double.IsFinite(number))
        {
            schema["default"] = JsonValue.Create(number);
        }
    }

    private static void AddDecimalDefault(
        JsonObject schema,
        bool secret,
        bool forItem,
        string? defaultValue)
    {
        if (forItem || secret || defaultValue is null)
        {
            return;
        }

        if (decimal.TryParse(defaultValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            schema["default"] = JsonValue.Create(number);
        }
    }

    private static bool TryParseBoolText(string text, out bool value)
    {
        if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(text, "1", StringComparison.Ordinal)
            || string.Equals(text, "yes", StringComparison.OrdinalIgnoreCase)
            || string.Equals(text, "on", StringComparison.OrdinalIgnoreCase))
        {
            value = true;
            return true;
        }

        if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase)
            || string.Equals(text, "0", StringComparison.Ordinal)
            || string.Equals(text, "no", StringComparison.OrdinalIgnoreCase)
            || string.Equals(text, "off", StringComparison.OrdinalIgnoreCase))
        {
            value = false;
            return true;
        }

        value = false;
        return false;
    }

    private static string? CanonicalAllowedValue(ImmutableArray<string> allowedValues, string value)
    {
        foreach (var allowed in allowedValues)
        {
            if (string.Equals(allowed, value, StringComparison.OrdinalIgnoreCase))
            {
                return allowed;
            }
        }

        return null;
    }

    private static string? Describe(string? summary, string? description)
    {
        var first = NullIfWhiteSpace(summary);
        var second = NullIfWhiteSpace(description);

        return (first, second) switch
        {
            (null, null) => null,
            (null, { } d) => d,
            ({ } s, null) => s,
            ({ } s, { } d) when string.Equals(s, d, StringComparison.Ordinal) => s,
            ({ } s, { } d) => s + "\n\n" + d,
        };
    }

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private static byte[] GetOutputSchemaJson(string? payloadSchemaJson, Dictionary<string, byte[]> cache)
    {
        if (string.IsNullOrWhiteSpace(payloadSchemaJson))
        {
            return McpSchema.DefaultOutputSchemaJson;
        }

        if (cache.TryGetValue(payloadSchemaJson, out var cached))
        {
            return cached;
        }

        var payloadSchema = McpSchema.TryParsePayloadSchema(payloadSchemaJson);
        var schemaJson = payloadSchema is null
            ? McpSchema.DefaultOutputSchemaJson
            : McpSchema.CreateOutputSchemaJson(payloadSchema);

        cache[payloadSchemaJson] = schemaJson;
        return schemaJson;
    }

    private static byte[] BuildAnnotationsJson(bool readOnly, bool destructive, CommandEffect effects)
    {
        var buffer = new McpBufferWriter(64);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("readOnlyHint", readOnly);

            if (readOnly)
            {
                writer.WriteBoolean("destructiveHint", false);
                writer.WriteBoolean("idempotentHint", true);
            }
            else if (destructive)
            {
                writer.WriteBoolean("destructiveHint", true);
            }

            if ((effects & (CommandEffect.Network | CommandEffect.Process)) != 0)
            {
                writer.WriteBoolean("openWorldHint", true);
            }

            writer.WriteEndObject();
            writer.Flush();
        }

        return buffer.ToArray();
    }

    internal McpSerializedJson GetToolsListResultJson(McpProtocolContext context)
    {
        var slot = ResultSlot(context);
        var cached = Volatile.Read(ref _toolsListResults[slot]);

        if (cached is not null)
        {
            return cached;
        }

        lock (_cacheGate)
        {
            cached = _toolsListResults[slot];

            if (cached is null)
            {
                cached = BuildToolsListResultJsonLocked(slot);
                Volatile.Write(ref _toolsListResults[slot], cached);
            }

            return cached;
        }
    }

    internal JsonObject GetManifestJsonObject()
    {
        var cached = Volatile.Read(ref _manifestJson);

        if (cached is not null)
        {
            return JsonNode.Parse(cached.Span)!.AsObject();
        }

        lock (_cacheGate)
        {
            cached = _manifestJson;

            if (cached is not null)
            {
                return JsonNode.Parse(cached.Span)!.AsObject();
            }

            var manifest = BuildManifestNode();

            // A one-shot `mcp describe` process calls this once: serializing into the warm cache
            // would only add work and allocations. Repeated calls (embedded hosts, tests) cache
            // the UTF-8 manifest on the second call and parse fresh copies afterwards.
            if (Interlocked.Exchange(ref _manifestObserved, 1) == 0)
            {
                return manifest;
            }

            var buffer = new McpBufferWriter(EstimateManifestCapacity());

            using (var writer = new Utf8JsonWriter(buffer))
            {
                manifest.WriteTo(writer);
                writer.Flush();
            }

            Volatile.Write(ref _manifestJson, buffer.ToSerializedJson());
            return manifest;
        }
    }

    private static int ResultSlot(McpProtocolContext context)
    {
        if (context.Modern)
        {
            return 0;
        }

        if (context.SupportsOutputSchema)
        {
            return 1;
        }

        return string.CompareOrdinal(context.Version, "2025-03-26") >= 0 ? 2 : 3;
    }

    private enum ToolJsonShape
    {
        Full,
        AnnotationsOnly,
        Minimal,
    }

    private static ToolJsonShape ShapeForSlot(int slot)
        => slot switch
        {
            0 or 1 => ToolJsonShape.Full,
            2 => ToolJsonShape.AnnotationsOnly,
            _ => ToolJsonShape.Minimal,
        };

    private McpSerializedJson BuildToolsListResultJsonLocked(int slot)
    {
        var toolsJson = GetToolsArrayJsonLocked(ShapeForSlot(slot));
        var buffer = new McpBufferWriter(toolsJson.Span.Length + 256);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("tools");
            writer.WriteRawValue(toolsJson.Span, skipInputValidation: true);

            if (slot == 0)
            {
                var context = new McpProtocolContext(true, McpVersions.Modern);
                writer.WriteNumber("ttlMs", 0);
                writer.WriteString("cacheScope", "public");
                writer.WriteString("resultType", "complete");
                writer.WritePropertyName("_meta");
                writer.WriteStartObject();
                writer.WritePropertyName("io.modelcontextprotocol/serverInfo");
                WriteServerInfo(writer, _identity, context);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.Flush();
        }

        return buffer.ToSerializedJson();
    }

    private JsonObject BuildManifestNode()
    {
        var context = new McpProtocolContext(true, McpVersions.Modern);
        var tools = new JsonArray();

        foreach (var tool in Tools)
        {
            tools.Add((JsonNode?)BuildToolNode(tool));
        }

        return new JsonObject
        {
            ["server"] = McpServerShapes.ServerInfo(_identity, context),
            ["protocolVersions"] = McpJson.StringArray([McpVersions.Modern]),
            ["legacyProtocolVersions"] = McpJson.StringArray(McpVersions.Legacy),
            ["capabilities"] = McpServerShapes.Capabilities(_exposeResources, _supportsCatalogChanges),
            ["instructions"] = _identity.Instructions,
            ["tools"] = tools,
            ["resources"] = _exposeResources
                ? McpResources.ListResources(context, _identity.Name)
                : new JsonArray(),
            ["resourceTemplates"] = _exposeResources
                ? McpResources.ListResourceTemplates(context)
                : new JsonArray(),
        };
    }

    private static JsonObject BuildToolNode(McpTool tool)
    {
        var json = new JsonObject
        {
            ["name"] = tool.Name,
        };

        if (!string.IsNullOrWhiteSpace(tool.Title))
        {
            json["title"] = tool.Title;
        }

        json["description"] = tool.Description;
        json["inputSchema"] = JsonNode.Parse(tool.InputSchemaJson)!;
        json["outputSchema"] = JsonNode.Parse(tool.OutputSchemaJson)!;
        json["annotations"] = BuildAnnotationsNode(tool);
        return json;
    }

    private static JsonObject BuildAnnotationsNode(McpTool tool)
    {
        var annotations = new JsonObject
        {
            ["readOnlyHint"] = tool.ReadOnly,
        };

        if (tool.ReadOnly)
        {
            annotations["destructiveHint"] = false;
            annotations["idempotentHint"] = true;
        }
        else if (tool.Destructive)
        {
            annotations["destructiveHint"] = true;
        }

        if ((tool.Effects & (CommandEffect.Network | CommandEffect.Process)) != 0)
        {
            annotations["openWorldHint"] = true;
        }

        return annotations;
    }

    private int EstimateManifestCapacity()
    {
        long estimate = 4096;

        foreach (var tool in Tools)
        {
            estimate += 48 + tool.Name.Length + tool.Description.Length + tool.InputSchemaJson.Length;
            estimate += 24 + tool.Title.Length + tool.OutputSchemaJson.Length;
            estimate += 16 + tool.AnnotationsJson.Length;
        }

        return estimate is > 0 and < int.MaxValue ? (int)estimate : 4096;
    }

    private McpSerializedJson GetToolsArrayJsonLocked(ToolJsonShape shape)
    {
        var index = (int)shape;
        var cached = _toolsArrays[index];

        if (cached is not null)
        {
            return cached;
        }

        long estimate = 2;

        foreach (var tool in Tools)
        {
            estimate += 48 + tool.Name.Length + tool.Description.Length + tool.InputSchemaJson.Length;
            estimate += shape == ToolJsonShape.Full
                ? 24 + tool.Title.Length + tool.OutputSchemaJson.Length
                : 0;
            estimate += shape == ToolJsonShape.Minimal ? 0 : 16 + tool.AnnotationsJson.Length;
        }

        var capacity = estimate is > 0 and < int.MaxValue ? (int)estimate : 4096;
        var buffer = new McpBufferWriter(capacity);

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();

            foreach (var tool in Tools)
            {
                WriteToolJson(writer, tool, shape);
            }

            writer.WriteEndArray();
            writer.Flush();
        }

        cached = buffer.ToSerializedJson();
        _toolsArrays[index] = cached;
        return cached;
    }

    private static void WriteToolJson(Utf8JsonWriter writer, McpTool tool, ToolJsonShape shape)
    {
        writer.WriteStartObject();
        writer.WriteString("name", tool.Name);

        if (shape == ToolJsonShape.Full && !string.IsNullOrWhiteSpace(tool.Title))
        {
            writer.WriteString("title", tool.Title);
        }

        writer.WriteString("description", tool.Description);
        writer.WritePropertyName("inputSchema");
        writer.WriteRawValue(tool.InputSchemaJson, skipInputValidation: true);

        if (shape == ToolJsonShape.Full)
        {
            writer.WritePropertyName("outputSchema");
            writer.WriteRawValue(tool.OutputSchemaJson, skipInputValidation: true);
        }

        if (shape != ToolJsonShape.Minimal)
        {
            writer.WritePropertyName("annotations");
            writer.WriteRawValue(tool.AnnotationsJson, skipInputValidation: true);
        }

        writer.WriteEndObject();
    }

    private static void WriteServerInfo(
        Utf8JsonWriter writer,
        McpServerIdentity identity,
        McpProtocolContext context)
    {
        writer.WriteStartObject();
        writer.WriteString("name", identity.Name);
        writer.WriteString("version", identity.Version);

        if (context.SupportsTitles && !string.IsNullOrWhiteSpace(identity.Title))
        {
            writer.WriteString("title", identity.Title);
        }

        if (context.Modern && !string.IsNullOrWhiteSpace(identity.Description))
        {
            writer.WriteString("description", identity.Description);
        }

        writer.WriteEndObject();
    }

}
