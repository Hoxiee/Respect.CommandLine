using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// A serializable snapshot of a resolved command catalog and the host metadata help and completion
/// need.
/// </summary>
/// <remarks>
/// <para>
/// A host can capture a snapshot from a live catalog and serialize it, then another process can
/// load it and render help or completion without constructing an application or loading any
/// handlers. The descriptors use the same canonical JSON shape as
/// <see cref="CommandModelJson"/> and <c>--help --json</c>; the snapshot wraps that model with
/// host metadata and version numbers rather than defining a second descriptor format. The
/// completion package's cached frontend (<c>CompletionSnapshot</c>) is a separate,
/// completion-only, disposable cache bound to build inputs; this snapshot is the complete
/// descriptor surface for passive hosts.
/// </para>
/// <para>
/// A snapshot carries compatibility data (format and model versions) only. Scope, catalog
/// generation, build version, trust mode, and freshness are host-owned concurrency and security
/// decisions and are deliberately not defined here.
/// </para>
/// </remarks>
public sealed class CommandCatalogSnapshot
{
    /// <summary>
    /// The version of the snapshot document shape written and understood by this build.
    /// </summary>
    public const int CurrentFormatVersion = 1;

    /// <summary>
    /// The version of the serialized command descriptor model the snapshot embeds.
    /// </summary>
    /// <remarks>
    /// Descriptors inside the snapshot are serialized by <see cref="CommandModelJson"/>. A build
    /// that cannot read that model version rejects the snapshot rather than guessing.
    /// </remarks>
    public const int CurrentModelVersion = 1;

    private const int MaxDepth = 128;

    private readonly ImmutableArray<CommandDescriptor> _commands;
    private readonly string _applicationName;
    private readonly string? _summary;
    private readonly string? _description;
    private readonly CommandId _rootCommandId;
    private readonly ParserOptions _parser;

    private CommandCatalogSnapshot(
        ImmutableArray<CommandDescriptor> commands,
        string applicationName,
        string? summary,
        string? description,
        CommandId rootCommandId,
        ParserOptions parser,
        CommandCatalog catalog)
    {
        _commands = commands;
        _applicationName = applicationName;
        _summary = summary;
        _description = description;
        _rootCommandId = rootCommandId;
        _parser = parser;
        Catalog = catalog;
    }

    /// <summary>Gets the application name used in help invocations.</summary>
    public string ApplicationName => _applicationName;

    /// <summary>Gets the one-line application summary shown in root help, if any.</summary>
    public string? Summary => _summary;

    /// <summary>Gets the longer application description shown in root help, if any.</summary>
    public string? Description => _description;

    /// <summary>Gets the identifier of the synthetic root command used for root help.</summary>
    public CommandId RootCommandId => _rootCommandId;

    /// <summary>
    /// Gets the effective parser options captured with the snapshot, including any injected
    /// standard global options.
    /// </summary>
    /// <remarks>
    /// Completion, structured invocation, and help requests built from this snapshot use these
    /// options so they agree with the live application that captured them. A host with its own
    /// parser-level policy can replace them on its own requests.
    /// </remarks>
    public ParserOptions Parser => _parser;

    /// <summary>
    /// Gets the immutable catalog rebuilt from the snapshot's descriptors.
    /// </summary>
    /// <remarks>
    /// Routing, completion, help, and <see cref="StructuredInvocation"/> all read this catalog,
    /// so a snapshot-backed host uses the same engine semantics as a live application.
    /// </remarks>
    public CommandCatalog Catalog { get; }

    /// <summary>
    /// Creates a snapshot from descriptors and application options.
    /// </summary>
    /// <param name="options">The application metadata and parser configuration.</param>
    /// <param name="commands">The root commands, each carrying its own inline subtree.</param>
    /// <param name="parser">
    /// The effective parser options to record, or <see langword="null"/> to resolve them from
    /// <paramref name="options"/> the same way constructing an application would.
    /// </param>
    /// <returns>The snapshot, with a catalog built from <paramref name="commands"/>.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="options"/> or <paramref name="commands"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// The application name or root command identifier is empty, a command is
    /// <see langword="null"/>, or the parser's global options are not valid option
    /// declarations.
    /// </exception>
    /// <exception cref="CommandRegistrationException">
    /// The descriptors do not form a valid command tree.
    /// </exception>
    public static CommandCatalogSnapshot Create(
        ApplicationOptions options,
        IEnumerable<CommandDescriptor> commands,
        ParserOptions? parser = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(commands);

        if (string.IsNullOrWhiteSpace(options.Name))
        {
            throw new ArgumentException("A snapshot needs a non-empty application name.", nameof(options));
        }

        if (options.RootCommandId.IsEmpty)
        {
            throw new ArgumentException("A snapshot needs a non-empty root command identifier.", nameof(options));
        }

        var descriptors = ImmutableArray.CreateBuilder<CommandDescriptor>();

        foreach (var command in commands)
        {
            if (command is null)
            {
                throw new ArgumentException("A snapshot command must not be null.", nameof(commands));
            }

            descriptors.Add(command);
        }

        var effectiveParser = parser ?? CommandLineApplication.BuildParserOptions(options);
        var globalOptionErrors = ValidateGlobalOptions(effectiveParser.GlobalOptions);

        if (!globalOptionErrors.IsEmpty)
        {
            throw new ArgumentException(
                "The snapshot parser global options are invalid." + Environment.NewLine +
                string.Join(Environment.NewLine, globalOptionErrors.Select(static diagnostic => diagnostic.ToString())),
                parser is null ? nameof(options) : nameof(parser));
        }

        CommandContribution[] contributions = descriptors.Count == 0
            ? []
            : new CommandContribution[descriptors.Count];

        for (var index = 0; index < descriptors.Count; index++)
        {
            contributions[index] = new CommandContribution
            {
                Descriptor = descriptors[index],
                SourceId = options.Name,
                Priority = CommandContribution.BuiltInPriority,
            };
        }

        var catalog = CatalogBuilder.Build(
            contributions,
            ConflictPolicy.Fail,
            version: 0,
            providerFailures: []);

        if (catalog.HasErrors)
        {
            var errors = ImmutableArray.CreateBuilder<Diagnostic>();

            foreach (var diagnostic in catalog.Diagnostics)
            {
                if (diagnostic.Severity == DiagnosticSeverity.Error)
                {
                    errors.Add(diagnostic);
                }
            }

            var built = errors.ToImmutable();
            throw new CommandRegistrationException(
                "The command catalog snapshot is invalid." + Environment.NewLine +
                string.Join(Environment.NewLine, built.Select(static diagnostic => diagnostic.ToString())),
                built);
        }

        return new CommandCatalogSnapshot(
            descriptors.ToImmutable(),
            options.Name,
            options.Summary,
            options.Description,
            options.RootCommandId,
            effectiveParser,
            catalog);
    }

    /// <summary>
    /// Captures a snapshot from an application and a catalog it produced.
    /// </summary>
    /// <param name="application">The configured application supplying metadata and parser options.</param>
    /// <param name="catalog">The resolved catalog to snapshot.</param>
    /// <returns>The snapshot.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="application"/>, <paramref name="catalog"/>, or its resolved command set is
    /// <see langword="null"/>.</exception>
    public static CommandCatalogSnapshot Capture(CommandLineApplication application, CommandCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(catalog);

        return Create(application.Options, catalog.ToDescriptors(), application.EffectiveParser);
    }

    /// <summary>
    /// Captures a snapshot from a sealed static application.
    /// </summary>
    /// <param name="application">The sealed application.</param>
    /// <returns>The snapshot.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="application"/> is <see langword="null"/>.</exception>
    public static CommandCatalogSnapshot Capture(StaticCommandLineApplication application)
    {
        ArgumentNullException.ThrowIfNull(application);

        return Create(application.Options, application.Catalog.ToDescriptors(), application.EffectiveParser);
    }

    /// <summary>
    /// Serializes the snapshot to JSON.
    /// </summary>
    /// <param name="indented">Whether to indent the output.</param>
    /// <returns>The snapshot JSON.</returns>
    public string Serialize(bool indented = false)
    {
        var parser = new JsonObject
        {
            ["posixlyCorrect"] = _parser.PosixlyCorrect,
            ["allowAbbreviations"] = _parser.AllowAbbreviations,
            ["strictRepeats"] = _parser.StrictRepeats,
            ["enableSuggestions"] = _parser.EnableSuggestions,
            ["maxSuggestions"] = _parser.MaxSuggestions,
            ["globalOptions"] = JsonSerializer.SerializeToNode(
                _parser.GlobalOptions, CommandModelJson.OptionListTypeInfo),
        };

        var application = new JsonObject
        {
            ["name"] = _applicationName,
            ["summary"] = _summary is null ? null : JsonValue.Create(_summary),
            ["description"] = _description is null ? null : JsonValue.Create(_description),
            ["rootCommandId"] = _rootCommandId.Value,
            ["parser"] = parser,
        };

        var document = new JsonObject
        {
            ["formatVersion"] = CurrentFormatVersion,
            ["modelVersion"] = CurrentModelVersion,
            ["application"] = application,
            ["commands"] = JsonSerializer.SerializeToNode(_commands, CommandModelJson.DescriptorListTypeInfo),
        };

        return document.ToJsonString(indented ? CommandModelJson.IndentedOptions : CommandModelJson.Options);
    }

    /// <summary>
    /// Deserializes a snapshot from JSON.
    /// </summary>
    /// <param name="json">The snapshot JSON.</param>
    /// <returns>The snapshot.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="json"/> is <see langword="null"/>.</exception>
    /// <exception cref="JsonException">
    /// The JSON is malformed, has an unsupported format or model version, is missing required
    /// members, or contains an invalid command tree.
    /// </exception>
    public static CommandCatalogSnapshot Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        if (TryDeserialize(json, out var snapshot, out var diagnostics))
        {
            return snapshot;
        }

        throw new JsonException(
            diagnostics.Length == 0
                ? "The command catalog snapshot is not valid."
                : string.Join(Environment.NewLine, diagnostics.Select(static diagnostic => diagnostic.ToString())));
    }

    /// <summary>
    /// Tries to deserialize a snapshot from JSON.
    /// </summary>
    /// <param name="json">The snapshot JSON.</param>
    /// <param name="snapshot">The snapshot when parsing and catalog validation succeed.</param>
    /// <param name="diagnostics">
    /// The problems found when parsing fails (code <see cref="DiagnosticCodes.InvalidCatalogSnapshot"/>),
    /// the catalog's validation errors, or catalog warnings on success.
    /// </param>
    /// <returns><see langword="true"/> when the snapshot is valid; otherwise <see langword="false"/>.</returns>
    /// <remarks>
    /// This method never throws for malformed or invalid snapshot content. Pass a host-owned
    /// storage read failure separately; missing or unreadable storage is the host's decision.
    /// </remarks>
    public static bool TryDeserialize(
        string json,
        [NotNullWhen(true)] out CommandCatalogSnapshot? snapshot,
        out ImmutableArray<Diagnostic> diagnostics)
    {
        snapshot = null;

        if (json is null)
        {
            diagnostics = [Invalid("The snapshot JSON is null.")];
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxDepth });
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                diagnostics = [Invalid("The snapshot must be a JSON object.")];
                return false;
            }

            if (!TryReadVersion(root, "formatVersion", CurrentFormatVersion, out var formatError))
            {
                diagnostics = [formatError!];
                return false;
            }

            if (!TryReadVersion(root, "modelVersion", CurrentModelVersion, out var modelError))
            {
                diagnostics = [modelError!];
                return false;
            }

            if (!root.TryGetProperty("application", out var applicationElement)
                || applicationElement.ValueKind != JsonValueKind.Object)
            {
                diagnostics = [Invalid("The snapshot is missing the 'application' object.", "application")];
                return false;
            }

            if (!TryReadApplication(
                    applicationElement,
                    out var applicationName,
                    out var summary,
                    out var description,
                    out var rootCommandId,
                    out var parser,
                    out var applicationError))
            {
                diagnostics = [applicationError!];
                return false;
            }

            if (!root.TryGetProperty("commands", out var commandsElement))
            {
                diagnostics = [Invalid("The snapshot is missing 'commands'.", "commands")];
                return false;
            }

            if (commandsElement.ValueKind != JsonValueKind.Array)
            {
                diagnostics = [Invalid("The snapshot 'commands' member must be an array.", "commands")];
                return false;
            }

            if (!TryCountSnapshotCommands(commandsElement, out var commandCount))
            {
                diagnostics =
                [
                    Invalid(
                        $"The snapshot 'commands' tree holds more than {CatalogBuilder.MaxCommands} commands.",
                        "commands"),
                ];
                return false;
            }

            var descriptors = ImmutableArray.CreateBuilder<CommandDescriptor>(commandCount);
            var index = 0;

            foreach (var element in commandsElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    diagnostics =
                    [
                        Invalid(
                            $"Snapshot command at index {index} must be a descriptor object.",
                            $"commands[{index}]"),
                    ];
                    return false;
                }

                CommandDescriptor? descriptor;

                try
                {
                    descriptor = JsonSerializer.Deserialize(
                        element.GetRawText(), CommandModelJson.DescriptorTypeInfo);
                }
                catch (JsonException exception)
                {
                    diagnostics =
                    [
                        Invalid(
                            $"Snapshot command at index {index} is not a valid descriptor: {exception.Message}",
                            $"commands[{index}]"),
                    ];
                    return false;
                }

                if (descriptor is null)
                {
                    diagnostics =
                    [
                        Invalid(
                            $"Snapshot command at index {index} must not be null.",
                            $"commands[{index}]"),
                    ];
                    return false;
                }

                descriptors.Add(descriptor);
                index++;
            }

            CommandContribution[] contributions = descriptors.Count == 0
                ? []
                : new CommandContribution[descriptors.Count];

            for (var contributionIndex = 0; contributionIndex < descriptors.Count; contributionIndex++)
            {
                contributions[contributionIndex] = new CommandContribution
                {
                    Descriptor = descriptors[contributionIndex],
                    SourceId = applicationName,
                    Priority = CommandContribution.BuiltInPriority,
                };
            }

            var catalog = CatalogBuilder.Build(
                contributions,
                ConflictPolicy.Fail,
                version: 0,
                providerFailures: []);

            if (catalog.HasErrors)
            {
                diagnostics = catalog.Diagnostics;
                return false;
            }

            snapshot = new CommandCatalogSnapshot(
                descriptors.ToImmutable(),
                applicationName,
                summary,
                description,
                rootCommandId,
                parser,
                catalog);
            diagnostics = catalog.Diagnostics;
            return true;
        }
        catch (JsonException exception)
        {
            diagnostics =
            [
                Invalid(
                    $"The snapshot could not be read: {exception.GetType().Name}: {exception.Message}"),
            ];
            return false;
        }
    }

    private static bool TryCountSnapshotCommands(JsonElement commandsElement, out int count)
    {
        // The catalog builder rejects a tree beyond its bound, but checking here first keeps a
        // hostile or corrupt snapshot from making the deserializer allocate for every entry.
        var rootCount = commandsElement.GetArrayLength();

        if (rootCount > CatalogBuilder.MaxCommands)
        {
            count = 0;
            return false;
        }

        var stack = new Stack<JsonElement>(rootCount);

        foreach (var element in commandsElement.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                stack.Push(element);
            }
        }

        var total = 0;

        while (stack.Count > 0)
        {
            if (++total > CatalogBuilder.MaxCommands)
            {
                count = 0;
                return false;
            }

            var descriptor = stack.Pop();

            foreach (var property in descriptor.EnumerateObject())
            {
                if (!property.NameEquals("subcommands") || property.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var child in property.Value.EnumerateArray())
                {
                    if (child.ValueKind == JsonValueKind.Object)
                    {
                        if (total + stack.Count >= CatalogBuilder.MaxCommands)
                        {
                            count = 0;
                            return false;
                        }

                        stack.Push(child);
                    }
                }
            }
        }

        count = total;
        return true;
    }

    /// <summary>
    /// Builds the help request for a command path or for the application root.
    /// </summary>
    /// <param name="commandPath">
    /// The command tokens as a user would type them, without the program name, such as
    /// <c>["build", "wasm"]</c>, or <see langword="null"/>/empty for root help. Aliases and
    /// qualified names resolve through the catalog, and the invocation path preserves the spelling
    /// typed, matching a live application.
    /// </param>
    /// <param name="includeHidden">Whether hidden options and subcommands are included.</param>
    /// <returns>The help request to pass to <see cref="HelpModel.For"/> or the JSON help renderer.</returns>
    /// <exception cref="ArgumentException">
    /// The command path names a command that does not exist in the snapshot.
    /// </exception>
    /// <remarks>
    /// Rendering stays with the existing public renderers: pass the request to
    /// <see cref="HelpModel.For"/> and <see cref="TextHelpRenderer"/>, or to
    /// <see cref="JsonHelpRenderer"/>. This method only resolves the path against the snapshot
    /// and assembles the same request a live application builds.
    /// </remarks>
    public HelpRequest CreateHelpRequest(IReadOnlyList<string>? commandPath = null, bool includeHidden = false)
    {
        var path = commandPath ?? Array.Empty<string>();
        var route = CommandRouter.Route(Catalog, path, Parser);

        if (route.HasErrors || (route.Command is null && !route.Path.IsEmpty))
        {
            // A parent can resolve even when the remaining token names no child; that is still
            // a path naming a command that does not exist, not a request for the parent's help.
            var error = route.Diagnostics.FirstOrDefault(
                static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

            throw new ArgumentException(
                error?.Message ?? "The command path does not resolve in this snapshot.",
                nameof(commandPath));
        }

        if (route.Command is null)
        {
            return CreateRootHelpRequest(includeHidden);
        }

        var command = route.Command!;
        var projected = command.ToDescriptor();
        var full = command.FullDescriptor;
        var descriptor = ReferenceEquals(projected, full)
            ? projected
            : full with { Subcommands = projected.Subcommands };

        var syntax = CommandSyntax.Create(descriptor, Parser, Catalog.GetRecursiveOptions(command));

        return new HelpRequest
        {
            Syntax = syntax,
            InvocationPath = [ApplicationName, .. route.Path],
            IncludeHidden = includeHidden,
            Shadowed = ShadowedCommand.Within(command),
        };
    }

    private HelpRequest CreateRootHelpRequest(bool includeHidden)
    {
        var root = new CommandDescriptor
        {
            Id = RootCommandId,
            Name = ApplicationName,
            Summary = Summary,
            Description = Description,
            Subcommands = Catalog.ToDescriptors(),
        };

        return new HelpRequest
        {
            Syntax = CommandSyntax.Create(root, Parser),
            InvocationPath = [ApplicationName],
            IncludeHidden = includeHidden,
            Shadowed = ShadowedCommand.Within(Catalog),
        };
    }

    private static bool TryReadVersion(JsonElement root, string member, int current, out Diagnostic? error)
    {
        error = null;

        if (!root.TryGetProperty(member, out var element))
        {
            error = Invalid($"The snapshot is missing '{member}'.", member);
            return false;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var version))
        {
            error = Invalid($"The snapshot '{member}' must be an integer.", member);
            return false;
        }

        if (version != current)
        {
            error = Invalid(
                $"Unsupported snapshot {member} {version}; this build supports {current}.",
                member);
            return false;
        }

        return true;
    }

    private static bool TryReadApplication(
        JsonElement application,
        out string name,
        out string? summary,
        out string? description,
        out CommandId rootCommandId,
        out ParserOptions parser,
        out Diagnostic? error)
    {
        name = string.Empty;
        summary = null;
        description = null;
        rootCommandId = default;
        parser = ParserOptions.Default;
        error = null;

        var hasName = false;
        var hasRootCommandId = false;

        foreach (var property in application.EnumerateObject())
        {
            switch (property.Name)
            {
                case "name":
                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        error = Invalid("The snapshot application name must be a string.", "application.name");
                        return false;
                    }

                    name = property.Value.GetString() ?? string.Empty;
                    hasName = true;
                    break;

                case "summary":
                    if (!TryReadOptionalString(property.Value, out summary))
                    {
                        error = Invalid("The snapshot application summary must be a string or null.", "application.summary");
                        return false;
                    }

                    break;

                case "description":
                    if (!TryReadOptionalString(property.Value, out description))
                    {
                        error = Invalid("The snapshot application description must be a string or null.", "application.description");
                        return false;
                    }

                    break;

                case "rootCommandId":
                    if (property.Value.ValueKind != JsonValueKind.String)
                    {
                        error = Invalid(
                            "The snapshot application rootCommandId must be a string.",
                            "application.rootCommandId");
                        return false;
                    }

                    if (!CommandId.TryCreate(property.Value.GetString(), out rootCommandId, out var idError))
                    {
                        error = Invalid(
                            $"The snapshot application rootCommandId is not a valid command id: {idError}.",
                            "application.rootCommandId");
                        return false;
                    }

                    hasRootCommandId = true;
                    break;

                case "parser":
                    if (property.Value.ValueKind != JsonValueKind.Object)
                    {
                        error = Invalid("The snapshot application parser must be an object.", "application.parser");
                        return false;
                    }

                    if (!TryReadParser(property.Value, out parser, out error))
                    {
                        return false;
                    }

                    break;
            }
        }

        if (!hasName || string.IsNullOrWhiteSpace(name))
        {
            error = Invalid("The snapshot application needs a non-empty name.", "application.name");
            return false;
        }

        if (!hasRootCommandId || rootCommandId.IsEmpty)
        {
            error = Invalid("The snapshot application needs a rootCommandId.", "application.rootCommandId");
            return false;
        }

        return true;
    }

    private static bool TryReadParser(JsonElement parserElement, out ParserOptions parser, out Diagnostic? error)
    {
        var defaults = ParserOptions.Default;
        var posixlyCorrect = defaults.PosixlyCorrect;
        var allowAbbreviations = defaults.AllowAbbreviations;
        var strictRepeats = defaults.StrictRepeats;
        var enableSuggestions = defaults.EnableSuggestions;
        var maxSuggestions = defaults.MaxSuggestions;
        ImmutableArray<OptionDescriptor> globalOptions = [];
        error = null;

        foreach (var property in parserElement.EnumerateObject())
        {
            switch (property.Name)
            {
                case "posixlyCorrect":
                    if (!TryReadBoolean(property.Value, "application.parser.posixlyCorrect", out posixlyCorrect, out error))
                    {
                        parser = defaults;
                        return false;
                    }

                    break;

                case "allowAbbreviations":
                    if (!TryReadBoolean(property.Value, "application.parser.allowAbbreviations", out allowAbbreviations, out error))
                    {
                        parser = defaults;
                        return false;
                    }

                    break;

                case "strictRepeats":
                    if (!TryReadBoolean(property.Value, "application.parser.strictRepeats", out strictRepeats, out error))
                    {
                        parser = defaults;
                        return false;
                    }

                    break;

                case "enableSuggestions":
                    if (!TryReadBoolean(property.Value, "application.parser.enableSuggestions", out enableSuggestions, out error))
                    {
                        parser = defaults;
                        return false;
                    }

                    break;

                case "maxSuggestions":
                    if (property.Value.ValueKind != JsonValueKind.Number
                        || !property.Value.TryGetInt32(out maxSuggestions)
                        || maxSuggestions < 0)
                    {
                        error = Invalid(
                            "The snapshot application parser maxSuggestions must be a non-negative integer.",
                            "application.parser.maxSuggestions");
                        parser = defaults;
                        return false;
                    }

                    break;

                case "globalOptions":
                    if (property.Value.ValueKind != JsonValueKind.Array)
                    {
                        error = Invalid(
                            "The snapshot application parser globalOptions must be an array.",
                            "application.parser.globalOptions");
                        parser = defaults;
                        return false;
                    }

                    try
                    {
                        var parsedOptions = JsonSerializer.Deserialize(
                            property.Value.GetRawText(), CommandModelJson.OptionListTypeInfo);
                        globalOptions = parsedOptions.IsDefault ? [] : parsedOptions;
                    }
                    catch (JsonException exception)
                    {
                        error = Invalid(
                            $"The snapshot application parser globalOptions are invalid: {exception.Message}",
                            "application.parser.globalOptions");
                        parser = defaults;
                        return false;
                    }

                    var globalErrors = ValidateGlobalOptions(globalOptions);

                    if (!globalErrors.IsEmpty)
                    {
                        error = globalErrors[0];
                        parser = defaults;
                        return false;
                    }

                    break;
            }
        }

        parser = new ParserOptions
        {
            PosixlyCorrect = posixlyCorrect,
            AllowAbbreviations = allowAbbreviations,
            StrictRepeats = strictRepeats,
            EnableSuggestions = enableSuggestions,
            MaxSuggestions = maxSuggestions,
            GlobalOptions = globalOptions,
        };

        return true;
    }

    private static ImmutableArray<Diagnostic> ValidateGlobalOptions(ImmutableArray<OptionDescriptor> options)
    {
        var diagnostics = DescriptorValidator.ValidateGlobalOptions(options);
        ImmutableArray<Diagnostic>.Builder? errors = null;

        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Severity != DiagnosticSeverity.Error)
            {
                continue;
            }

            (errors ??= ImmutableArray.CreateBuilder<Diagnostic>()).Add(Invalid(
                $"The snapshot application parser globalOptions are invalid: {diagnostic.Message}",
                "application.parser.globalOptions"));
        }

        return errors?.ToImmutable() ?? [];
    }

    private static bool TryReadBoolean(JsonElement element, string path, out bool value, out Diagnostic? error)
    {
        error = null;

        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = element.GetBoolean();
            return true;
        }

        value = false;
        error = Invalid($"The snapshot {path} must be a boolean.", path);
        return false;
    }

    private static bool TryReadOptionalString(JsonElement element, out string? value)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                value = element.GetString();
                return true;

            case JsonValueKind.Null:
                value = null;
                return true;

            default:
                value = null;
                return false;
        }
    }

    private static Diagnostic Invalid(string message, string? target = null)
        => Diagnostic.Error(DiagnosticCodes.InvalidCatalogSnapshot, message, target);
}
