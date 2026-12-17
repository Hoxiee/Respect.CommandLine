using System.Collections;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Respect.CommandLine;

/// <summary>
/// Serializes the command model to and from JSON.
/// </summary>
/// <remarks>
/// <para>
/// A descriptor's serializability is the framework's central claim, not a convenience: it is
/// what makes runtime registration, out-of-process execution, <c>--help --json</c>, and a GUI
/// shell reading the same catalog all the same feature. So the wire format is treated as a
/// contract and pinned here rather than left to whatever a caller's
/// <see cref="JsonSerializerOptions"/> happens to be.
/// </para>
/// <para>
/// The format: camel-cased member names, enums as strings, nulls and empty collections omitted,
/// and the three value wrappers — <see cref="CommandId"/>, <see cref="ValueTypeRef"/>,
/// <see cref="Arity"/> — written as plain strings. See
/// <c>docs/schema/command-descriptor.schema.json</c>.
/// </para>
/// <para>
/// Everything here goes through source-generated metadata, so nothing on this path needs
/// reflection and the model stays usable from a trimmed or ahead-of-time-compiled host.
/// </para>
/// <para>
/// One consequence of that shapes the model itself. Because the descriptors combine
/// <see langword="required"/> and <see langword="init"/> members, the generated deserializer
/// cannot construct an instance and then assign to it; it builds every member into a single
/// object initializer, passing the type's default for whatever the JSON left out. A property
/// initializer therefore does <em>not</em> survive a round trip. Any member whose default is
/// something other than <c>default(T)</c> — <see cref="OptionDescriptor.ValueType"/>,
/// <see cref="ArgumentDescriptor.Arity"/> — applies that default in its
/// <see langword="init"/> accessor as well, exactly as the collection members normalize a
/// default <see cref="ImmutableArray{T}"/> to empty. The round-trip tests are what keep this
/// honest: a descriptor deserialized from minimal JSON must equal the same descriptor
/// constructed in code.
/// </para>
/// </remarks>
public static class CommandModelJson
{
    /// <summary>
    /// Gets the canonical options: compact output, and the format described on this type.
    /// </summary>
    public static JsonSerializerOptions Options { get; } = CreateOptions(writeIndented: false);

    /// <summary>
    /// Gets the canonical options with indentation, for output a person will read.
    /// </summary>
    public static JsonSerializerOptions IndentedOptions { get; } = CreateOptions(writeIndented: true);

    /// <summary>Gets the metadata for a single command descriptor.</summary>
    public static JsonTypeInfo<CommandDescriptor> DescriptorTypeInfo { get; } = TypeInfo<CommandDescriptor>(Options);

    /// <summary>Gets the metadata for a command contribution, as a plugin host hands one over.</summary>
    public static JsonTypeInfo<CommandContribution> ContributionTypeInfo { get; }
        = TypeInfo<CommandContribution>(Options);

    /// <summary>Gets the metadata for a list of command descriptors, as a catalog is rendered.</summary>
    public static JsonTypeInfo<ImmutableArray<CommandDescriptor>> DescriptorListTypeInfo { get; }
        = TypeInfo<ImmutableArray<CommandDescriptor>>(Options);

    /// <summary>
    /// Gets the metadata for a list of options, as the global options are rendered.
    /// </summary>
    /// <remarks>
    /// Global options belong to whoever assembled the application rather than to any one
    /// command, so machine-readable help emits them beside the descriptor instead of inside it.
    /// </remarks>
    public static JsonTypeInfo<ImmutableArray<OptionDescriptor>> OptionListTypeInfo { get; }
        = TypeInfo<ImmutableArray<OptionDescriptor>>(Options);

    /// <summary>
    /// Gets the metadata for a list of diagnostics, as an output envelope carries them.
    /// </summary>
    public static JsonTypeInfo<ImmutableArray<Diagnostic>> DiagnosticListTypeInfo { get; }
        = TypeInfo<ImmutableArray<Diagnostic>>(Options);

    /// <summary>Gets the metadata for a single follow-up command hint.</summary>
    public static JsonTypeInfo<NextCommand> NextCommandTypeInfo { get; } = TypeInfo<NextCommand>(Options);

    /// <summary>Gets the metadata for a list of follow-up command hints.</summary>
    public static JsonTypeInfo<ImmutableArray<NextCommand>> NextCommandListTypeInfo { get; }
        = TypeInfo<ImmutableArray<NextCommand>>(Options);

    /// <summary>Gets the metadata for a diagnostic list as carried over the process protocol.</summary>
    public static JsonTypeInfo<Diagnostic[]> DiagnosticArrayTypeInfo { get; } = TypeInfo<Diagnostic[]>(Options);

    /// <summary>Gets the metadata for a follow-up command array as carried over the process protocol.</summary>
    public static JsonTypeInfo<NextCommand[]> NextCommandArrayTypeInfo { get; } = TypeInfo<NextCommand[]>(Options);

    /// <summary>
    /// Gets the metadata for a completion question, as a provider outside this process receives it.
    /// </summary>
    /// <remarks>
    /// Registered because the question a provider is asked has to survive leaving the process, which
    /// is the same reason a descriptor does. Without it the only way across would be the reflection
    /// serializer, which is exactly what does not work under native AOT.
    /// </remarks>
    public static JsonTypeInfo<CompletionContext> CompletionContextTypeInfo { get; }
        = TypeInfo<CompletionContext>(Options);

    /// <summary>
    /// Gets the metadata for a list of completion candidates, as such a provider answers with.
    /// </summary>
    public static JsonTypeInfo<ImmutableArray<CompletionItem>> CompletionItemListTypeInfo { get; }
        = TypeInfo<ImmutableArray<CompletionItem>>(Options);

    /// <summary>
    /// Creates a fresh set of options in the canonical format.
    /// </summary>
    /// <param name="writeIndented">Whether to indent the output.</param>
    /// <returns>The options.</returns>
    /// <remarks>
    /// Use this when a host needs to vary one setting. Both <see cref="Options"/> and
    /// <see cref="IndentedOptions"/> are read-only once first used, as
    /// <see cref="JsonSerializerOptions"/> requires.
    /// </remarks>
    public static JsonSerializerOptions CreateOptions(bool writeIndented) => new(CommandModelJsonContext.Default.Options)
    {
        WriteIndented = writeIndented,

        // Command trees are bounded, but Diagnostic.Details accepts any host-parsed JSON value and
        // may be deeper than the descriptor model. System.Text.Json reads and writes JsonElement
        // iteratively, so leave the depth open rather than making a legal diagnostic fail to
        // render its envelope.
        MaxDepth = int.MaxValue,

        // The generated resolver is wrapped rather than replaced, so the source-generated
        // metadata is still what does the work.
        TypeInfoResolver = CommandModelJsonContext.Default.WithAddedModifier(OmitAbsentMembers),
    };

    /// <summary>
    /// Serializes a descriptor.
    /// </summary>
    /// <param name="descriptor">The descriptor.</param>
    /// <returns>The JSON.</returns>
    public static string Serialize(CommandDescriptor descriptor)
        => JsonSerializer.Serialize(descriptor, DescriptorTypeInfo);

    /// <summary>
    /// Deserializes a descriptor.
    /// </summary>
    /// <param name="json">The JSON.</param>
    /// <returns>The descriptor.</returns>
    /// <exception cref="JsonException">The JSON is not a valid descriptor.</exception>
    public static CommandDescriptor Deserialize(string json)
        => JsonSerializer.Deserialize(json, DescriptorTypeInfo)
            ?? throw new JsonException("Expected a command descriptor but found a JSON null.");

    private static JsonTypeInfo<T> TypeInfo<T>(JsonSerializerOptions options)
        => (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));

    /// <summary>
    /// Suppresses members a descriptor never stated, so that its JSON carries only its declaration.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The model normalizes every unset <see cref="ImmutableArray{T}"/> to empty rather than
    /// leaving it default, which is right for reading but means the serializer sees a present,
    /// empty value. Without this an option with no aliases, no allowed values, no conflicts, and
    /// no dependencies would emit four empty arrays.
    /// </para>
    /// <para>
    /// Nulls are handled here too rather than left to
    /// <see cref="JsonSerializerOptions.DefaultIgnoreCondition"/>, because assigning
    /// <see cref="JsonPropertyInfo.ShouldSerialize"/> replaces the ignore condition for that
    /// property instead of composing with it.
    /// </para>
    /// </remarks>
    private static void OmitAbsentMembers(JsonTypeInfo typeInfo)
    {
        foreach (var property in typeInfo.Properties)
        {
            var generated = property.ShouldSerialize;

            property.ShouldSerialize = generated is null
                ? static (_, value) => value is not (null or ICollection { Count: 0 })
                : (owner, value) => value is not (null or ICollection { Count: 0 })
                    && generated(owner, value);
        }
    }
}

/// <summary>
/// The source-generated metadata for the command model.
/// </summary>
/// <remarks>
/// Internal on purpose. The raw context omits the empty-collection suppression the documented wire
/// format assumes, so a caller reaching it directly would produce almost-right JSON; and its
/// members are generated, so exposing them would put the source generator's output under this
/// package's semver promise. <see cref="CommandModelJson"/> is the surface.
/// </remarks>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true,

    // A valid tree may nest 32 commands deep; each level costs an object, a subcommands array and
    // an option/hint object that can sit another few levels down, and the envelope adds wrappers
    // above it. The serializer's default of 64 would turn a legal descriptor into a crash when
    // help or an envelope was rendered. CreateOptions raises this further because
    // Diagnostic.Details carries host-parsed JSON of any depth.
    MaxDepth = 128)]
[JsonSerializable(typeof(CommandDescriptor))]
[JsonSerializable(typeof(CommandContribution))]
[JsonSerializable(typeof(ImmutableArray<CommandDescriptor>))]
[JsonSerializable(typeof(OptionDescriptor))]
[JsonSerializable(typeof(ImmutableArray<OptionDescriptor>))]
[JsonSerializable(typeof(ArgumentDescriptor))]
[JsonSerializable(typeof(ExampleDescriptor))]
[JsonSerializable(typeof(CompletionHint))]
[JsonSerializable(typeof(CompletionContext))]
[JsonSerializable(typeof(CompletionValue))]
[JsonSerializable(typeof(CompletionItem))]
[JsonSerializable(typeof(ImmutableArray<CompletionItem>))]
[JsonSerializable(typeof(Diagnostic))]
[JsonSerializable(typeof(ImmutableArray<Diagnostic>))]
[JsonSerializable(typeof(Diagnostic[]))]
[JsonSerializable(typeof(NextCommand))]
[JsonSerializable(typeof(ImmutableArray<NextCommand>))]
[JsonSerializable(typeof(NextCommand[]))]
internal sealed partial class CommandModelJsonContext : JsonSerializerContext;
