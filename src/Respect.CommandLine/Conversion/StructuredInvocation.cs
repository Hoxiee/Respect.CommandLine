using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

#pragma warning disable RS0026 // Convenience overloads next to the explicit-options forms.

namespace Respect.CommandLine;

/// <summary>
/// Options for binding a structured invocation.
/// </summary>
public sealed record StructuredInvocationOptions
{
    private readonly ImmutableArray<OptionDescriptor> _inheritedOptions = [];

    /// <summary>Gets the parser options used to resolve the command's syntax.</summary>
    public ParserOptions Parser { get; init; } = ParserOptions.Default;

    /// <summary>Gets the sources and converters consulted when binding values.</summary>
    public BindingOptions Binding { get; init; } = new();

    /// <summary>
    /// Gets recursive options inherited from ancestors, nearest ancestor first, when the caller
    /// binds a descriptor without a catalog.
    /// </summary>
    public ImmutableArray<OptionDescriptor> InheritedOptions
    {
        get => _inheritedOptions;
        init => _inheritedOptions = value.IsDefault ? [] : value;
    }
}

/// <summary>
/// The bound values and diagnostics for one structured invocation.
/// </summary>
public sealed class StructuredInvocationResult
{
    internal StructuredInvocationResult(IParsedValues values, ImmutableArray<Diagnostic> diagnostics)
    {
        Values = values;
        Diagnostics = diagnostics;

        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Error)
            {
                HasErrors = true;
                break;
            }
        }
    }

    /// <summary>
    /// Gets the bound values.
    /// </summary>
    /// <remarks>
    /// Empty when the structured input contains shape errors or the parser rejects the resulting
    /// invocation; check <see cref="HasErrors"/> before reading values.
    /// </remarks>
    public IParsedValues Values { get; }

    /// <summary>
    /// Gets every diagnostic the invocation produced, in reporting order.
    /// </summary>
    public ImmutableArray<Diagnostic> Diagnostics { get; }

    /// <summary>Gets a value indicating whether any diagnostic is an error.</summary>
    public bool HasErrors { get; }
}

/// <summary>
/// Binds a structured argument object to a command's declared options and arguments.
/// </summary>
/// <remarks>
/// <para>
/// A host that owns a command descriptor or catalog snapshot can accept JSON input without
/// synthesizing command-line tokens. Property names are the declared option and argument names,
/// without dashes; a command with <see cref="CommandDescriptor.AllowUnmatchedTokens"/> also
/// accepts a <c>passthrough</c> array when that name is not already declared.
/// </para>
/// <para>
/// Conversion delegates to the same parser and binder the command-line path uses, so missing
/// required values, allowed-value checks, conflicts, dependencies, defaults, and the stable
/// <c>RCL</c> diagnostics match an equivalent argv invocation. Shape errors the CLI grammar cannot
/// express — unknown properties, wrong JSON kinds, an optional positional gap — are reported
/// with the same codes and messages as the MCP projection.
/// </para>
/// <para>
/// An option with an optional value (<see cref="Arity.ZeroOrOne"/>) accepts its value as a scalar
/// (or a one-element array) for the attached <c>--name=value</c> form, and an empty array for the
/// bare <c>--name</c> form. JSON <c>null</c> is not accepted as a value.
/// </para>
/// <para>
/// A descriptor that declares an option and an argument with the same name is reported as
/// <see cref="DiagnosticCodes.InvalidDescriptor"/> rather than silently omitting one from the
/// structured schema.
/// </para>
/// </remarks>
public static class StructuredInvocation
{
    /// <summary>Binds a structured JSON object to a command descriptor.</summary>
    /// <param name="command">The command declaration.</param>
    /// <param name="arguments">The structured input object.</param>
    /// <param name="options">Optional parser and binding settings.</param>
    /// <returns>The bound values and diagnostics.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="arguments"/> is not a JSON object.</exception>
    public static StructuredInvocationResult Bind(
        CommandDescriptor command,
        JsonElement arguments,
        StructuredInvocationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        return BindDescriptor(command, StructuredArgumentInput.FromElement(arguments, nameof(arguments)), options);
    }

    /// <summary>Binds a structured JSON object to a command descriptor.</summary>
    /// <param name="command">The command declaration.</param>
    /// <param name="arguments">The structured input object.</param>
    /// <param name="options">Optional parser and binding settings.</param>
    /// <returns>The bound values and diagnostics.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="command"/> or <paramref name="arguments"/> is <see langword="null"/>.
    /// </exception>
    public static StructuredInvocationResult Bind(
        CommandDescriptor command,
        JsonObject arguments,
        StructuredInvocationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        return BindDescriptor(command, StructuredArgumentInput.FromObject(arguments), options);
    }

    /// <summary>Binds a structured property map to a command descriptor.</summary>
    /// <param name="command">The command declaration.</param>
    /// <param name="arguments">The structured input object.</param>
    /// <param name="options">Optional parser and binding settings.</param>
    /// <returns>The bound values and diagnostics.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="command"/> or <paramref name="arguments"/> is <see langword="null"/>.
    /// </exception>
    public static StructuredInvocationResult Bind(
        CommandDescriptor command,
        IReadOnlyDictionary<string, JsonNode?> arguments,
        StructuredInvocationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        return BindDescriptor(command, StructuredArgumentInput.FromMap(arguments), options);
    }

    /// <summary>Binds a structured JSON object to a command in a catalog snapshot.</summary>
    /// <param name="catalog">The catalog snapshot.</param>
    /// <param name="commandId">The stable command identifier.</param>
    /// <param name="arguments">The structured input object.</param>
    /// <param name="options">Optional parser and binding settings.</param>
    /// <returns>The bound values and diagnostics.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="catalog"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="arguments"/> is not a JSON object.</exception>
    public static StructuredInvocationResult Bind(
        CommandCatalog catalog,
        CommandId commandId,
        JsonElement arguments,
        StructuredInvocationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return BindCatalog(
            catalog,
            commandId,
            StructuredArgumentInput.FromElement(arguments, nameof(arguments)),
            options);
    }

    /// <summary>Binds a structured JSON object to a command in a catalog snapshot.</summary>
    /// <param name="catalog">The catalog snapshot.</param>
    /// <param name="commandId">The stable command identifier.</param>
    /// <param name="arguments">The structured input object.</param>
    /// <param name="options">Optional parser and binding settings.</param>
    /// <returns>The bound values and diagnostics.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="catalog"/> or <paramref name="arguments"/> is <see langword="null"/>.
    /// </exception>
    public static StructuredInvocationResult Bind(
        CommandCatalog catalog,
        CommandId commandId,
        JsonObject arguments,
        StructuredInvocationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return BindCatalog(catalog, commandId, StructuredArgumentInput.FromObject(arguments), options);
    }

    /// <summary>Binds a structured property map to a command in a catalog snapshot.</summary>
    /// <param name="catalog">The catalog snapshot.</param>
    /// <param name="commandId">The stable command identifier.</param>
    /// <param name="arguments">The structured input object.</param>
    /// <param name="options">Optional parser and binding settings.</param>
    /// <returns>The bound values and diagnostics.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="catalog"/> or <paramref name="arguments"/> is <see langword="null"/>.
    /// </exception>
    public static StructuredInvocationResult Bind(
        CommandCatalog catalog,
        CommandId commandId,
        IReadOnlyDictionary<string, JsonNode?> arguments,
        StructuredInvocationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return BindCatalog(catalog, commandId, StructuredArgumentInput.FromMap(arguments), options);
    }

    /// <summary>Binds a structured JSON object to a command in a catalog snapshot.</summary>
    /// <param name="snapshot">The catalog snapshot.</param>
    /// <param name="commandId">The stable command identifier.</param>
    /// <param name="arguments">The structured input object.</param>
    /// <param name="options">
    /// Optional binding settings. When omitted, or when its <see cref="StructuredInvocationOptions.Parser"/>
    /// is still <see cref="ParserOptions.Default"/>, the snapshot's effective parser is used so
    /// captured global options and parser policy are not lost.
    /// </param>
    /// <returns>The bound values and diagnostics.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="arguments"/> is not a JSON object.</exception>
    public static StructuredInvocationResult Bind(
        CommandCatalogSnapshot snapshot,
        CommandId commandId,
        JsonElement arguments,
        StructuredInvocationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return BindSnapshot(snapshot, commandId, StructuredArgumentInput.FromElement(arguments, nameof(arguments)), options);
    }

    /// <summary>Binds a structured JSON object to a command in a catalog snapshot.</summary>
    /// <param name="snapshot">The catalog snapshot.</param>
    /// <param name="commandId">The stable command identifier.</param>
    /// <param name="arguments">The structured input object.</param>
    /// <param name="options">
    /// Optional binding settings. When omitted, or when its <see cref="StructuredInvocationOptions.Parser"/>
    /// is still <see cref="ParserOptions.Default"/>, the snapshot's effective parser is used so
    /// captured global options and parser policy are not lost.
    /// </param>
    /// <returns>The bound values and diagnostics.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="snapshot"/> or <paramref name="arguments"/> is <see langword="null"/>.
    /// </exception>
    public static StructuredInvocationResult Bind(
        CommandCatalogSnapshot snapshot,
        CommandId commandId,
        JsonObject arguments,
        StructuredInvocationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return BindSnapshot(snapshot, commandId, StructuredArgumentInput.FromObject(arguments), options);
    }

    /// <summary>Binds a structured property map to a command in a catalog snapshot.</summary>
    /// <param name="snapshot">The catalog snapshot.</param>
    /// <param name="commandId">The stable command identifier.</param>
    /// <param name="arguments">The structured input object.</param>
    /// <param name="options">
    /// Optional binding settings. When omitted, or when its <see cref="StructuredInvocationOptions.Parser"/>
    /// is still <see cref="ParserOptions.Default"/>, the snapshot's effective parser is used so
    /// captured global options and parser policy are not lost.
    /// </param>
    /// <returns>The bound values and diagnostics.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="snapshot"/> or <paramref name="arguments"/> is <see langword="null"/>.
    /// </exception>
    public static StructuredInvocationResult Bind(
        CommandCatalogSnapshot snapshot,
        CommandId commandId,
        IReadOnlyDictionary<string, JsonNode?> arguments,
        StructuredInvocationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return BindSnapshot(snapshot, commandId, StructuredArgumentInput.FromMap(arguments), options);
    }

    private static StructuredInvocationResult BindSnapshot(
        CommandCatalogSnapshot snapshot,
        CommandId commandId,
        StructuredArgumentInput input,
        StructuredInvocationOptions? options)
    {
        var settings = options ?? new StructuredInvocationOptions();

        if (ReferenceEquals(settings.Parser, ParserOptions.Default))
        {
            settings = settings with { Parser = snapshot.Parser };
        }

        return BindCatalog(snapshot.Catalog, commandId, input, settings);
    }

    private static StructuredInvocationResult BindDescriptor(
        CommandDescriptor command,
        StructuredArgumentInput input,
        StructuredInvocationOptions? options)
    {
        var settings = options ?? new StructuredInvocationOptions();
        var syntax = CommandSyntax.Create(command, settings.Parser, settings.InheritedOptions);
        return Bind(syntax, input, settings.Binding, settings.Parser);
    }

    private static StructuredInvocationResult BindCatalog(
        CommandCatalog catalog,
        CommandId commandId,
        StructuredArgumentInput input,
        StructuredInvocationOptions? options)
    {
        if (!catalog.TryGetById(commandId, out var command) || command is null)
        {
            var diagnostic = Diagnostic.Error(
                DiagnosticCodes.UnknownCommand,
                $"Unknown command '{commandId.Value}'.",
                commandId.Value);

            return new StructuredInvocationResult(EmptyParsedValues.Instance, [diagnostic]);
        }

        var settings = options ?? new StructuredInvocationOptions();
        var syntax = CommandSyntax.Create(
            command.FullDescriptor,
            settings.Parser,
            catalog.GetRecursiveOptions(command));

        var binding = settings.Binding;

        if (binding.CommandPath.IsDefaultOrEmpty && !command.Path.IsDefaultOrEmpty)
        {
            binding = binding.WithCommandPath(command.Path);
        }

        return Bind(syntax, input, binding, settings.Parser);
    }

    private static StructuredInvocationResult Bind(
        CommandSyntax syntax,
        StructuredArgumentInput input,
        BindingOptions binding,
        ParserOptions parser)
    {
        var maxSuggestions = parser.EnableSuggestions ? parser.MaxSuggestions : 0;
        var schema = StructuredArgumentSchema.Create(syntax, maxSuggestions, parser.StrictRepeats);
        ImmutableArray<Diagnostic>.Builder diagnostics = ImmutableArray.CreateBuilder<Diagnostic>(
            syntax.Diagnostics.Length + schema.Diagnostics.Length + 4);
        diagnostics.AddRange(syntax.Diagnostics);
        diagnostics.AddRange(schema.Diagnostics);

        if (!schema.Diagnostics.IsEmpty)
        {
            return new StructuredInvocationResult(EmptyParsedValues.Instance, diagnostics.ToImmutable());
        }

        var plan = StructuredArgumentConverter.Plan(schema, input);
        diagnostics.Capacity = Math.Max(diagnostics.Capacity, diagnostics.Count + plan.Diagnostics.Length + 4);

        if (!plan.IsSuccess)
        {
            diagnostics.AddRange(plan.Diagnostics);
            return new StructuredInvocationResult(EmptyParsedValues.Instance, diagnostics.ToImmutable());
        }

        var parse = ArgumentParser.Parse(syntax, InputToken.From(plan.Arguments!), parser);
        diagnostics.AddRange(parse.Diagnostics);

        if (parse.HasErrors)
        {
            return new StructuredInvocationResult(EmptyParsedValues.Instance, diagnostics.ToImmutable());
        }

        var bound = ValueBinder.Bind(parse, binding);
        diagnostics.AddRange(bound.Diagnostics);

        return new StructuredInvocationResult(bound.Values, diagnostics.ToImmutable());
    }
}

/// <summary>
/// The value set for an invocation that failed before binding produced any values.
/// </summary>
internal sealed class EmptyParsedValues : IParsedValues
{
    internal static readonly EmptyParsedValues Instance = new();

    private EmptyParsedValues()
    {
    }

    public IReadOnlyList<string> Names => [];

    public IReadOnlyList<string> UnparsedTokens => [];

    public bool WasSpecified(string name) => false;

    public ValueSource GetSource(string name) => ValueSource.None;

    public int GetOccurrenceCount(string name) => 0;

    public bool TryGetRawValue(string name, out object? value)
    {
        value = null;
        return false;
    }

    public IReadOnlyList<object?> GetRawValues(string name) => [];
}
