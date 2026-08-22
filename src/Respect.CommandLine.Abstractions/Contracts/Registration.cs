using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// A command offered to the registry, together with where it should be mounted and who
/// offered it.
/// </summary>
/// <remarks>
/// The descriptor says what the command is; the contribution says how it joins the tree. They
/// are separate because a plugin can mount a command underneath a command it did not declare,
/// and therefore cannot edit.
/// </remarks>
public sealed record CommandContribution
{
    private readonly ImmutableArray<string> _parentPath = [];
    private readonly string _invocationTarget = InvocationTargets.InProcess;

    /// <summary>Gets the command being contributed.</summary>
    public required CommandDescriptor Descriptor { get; init; }

    /// <summary>
    /// Gets who contributed this command, used to attribute conflicts and to unregister as a group.
    /// </summary>
    /// <remarks>
    /// Conventionally the plugin identifier. It also supplies the qualifier used to reach a
    /// command that lost a name conflict, as in <c>acme:build</c>.
    /// </remarks>
    public required string SourceId { get; init; }

    /// <summary>
    /// Gets the route under which this command is mounted. Empty mounts it at the root.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the second of the two ways a command tree is composed, and the reason
    /// <see cref="CommandDescriptor.Subcommands"/> is not sufficient on its own. A plugin adding
    /// <c>build wasm</c> sets <c>["build"]</c> here; it never sees the <c>build</c> descriptor and
    /// could not have declared the relationship inline.
    /// </para>
    /// <para>
    /// The path is matched against command names as the user types them, so <c>["build"]</c>
    /// mounts under whatever command currently answers to <c>build</c>.
    /// </para>
    /// </remarks>
    public ImmutableArray<string> ParentPath
    {
        get => _parentPath;
        init => _parentPath = value.OrEmpty();
    }

    /// <summary>
    /// Gets the precedence used when two contributions claim the same name at the same path.
    /// Higher wins.
    /// </summary>
    /// <remarks>
    /// Built-in commands conventionally use <see cref="BuiltInPriority"/> so that a plugin
    /// cannot silently shadow them by loading first.
    /// </remarks>
    public int Priority { get; init; }

    /// <summary>
    /// Gets which invoker executes this command. Defaults to
    /// <see cref="InvocationTargets.InProcess"/>.
    /// </summary>
    /// <remarks>
    /// The default is applied by the setter as well as by the field initializer, so that a
    /// contribution read from a plugin manifest that omits the field still names an invoker —
    /// see <see cref="CommandModelJson"/>.
    /// </remarks>
    public string InvocationTarget
    {
        get => _invocationTarget;
        init => _invocationTarget = string.IsNullOrEmpty(value) ? InvocationTargets.InProcess : value;
    }

    /// <summary>
    /// Gets a value indicating whether this contribution intentionally replaces an existing
    /// command with the same identifier.
    /// </summary>
    /// <remarks>
    /// Without this, a duplicate identifier is a registration error. Requiring the intent to be
    /// stated keeps an accidental double-registration from looking like a deliberate override.
    /// </remarks>
    public bool Replace { get; init; }

    /// <summary>The priority conventionally used by a host's own built-in commands.</summary>
    public const int BuiltInPriority = 1000;

    /// <inheritdoc/>
    /// <remarks>Compares <see cref="ParentPath"/> element by element; see <see cref="StructuralEquality"/>.</remarks>
    public bool Equals(CommandContribution? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
            && Descriptor == other.Descriptor
            && string.Equals(SourceId, other.SourceId, StringComparison.Ordinal)
            && Priority == other.Priority
            && string.Equals(InvocationTarget, other.InvocationTarget, StringComparison.Ordinal)
            && Replace == other.Replace
            && StructuralEquality.SequenceEqual(ParentPath, other.ParentPath);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(
            Descriptor,
            SourceId,
            Priority,
            InvocationTarget,
            Replace,
            StructuralEquality.Combine(ParentPath));
}

/// <summary>
/// A source of commands, consulted by the registry.
/// </summary>
/// <remarks>
/// <para>
/// This is the contract a plugin implements to contribute commands. It is asynchronous and
/// pull-based so that a host can register a plugin's <em>existence</em> cheaply and only
/// materialize its descriptors when the command tree is actually needed — which matters when
/// a CLI has to start fast and most invocations touch one command.
/// </para>
/// <para>
/// Implementations must be safe to call from more than one thread and should be idempotent.
/// </para>
/// </remarks>
public interface ICommandProvider
{
    /// <summary>
    /// Gets the identifier attributed to every command this provider returns.
    /// </summary>
    string SourceId { get; }

    /// <summary>
    /// Produces this provider's commands.
    /// </summary>
    /// <param name="cancellationToken">Signalled if catalog construction is abandoned.</param>
    /// <returns>The contributions, or an empty list.</returns>
    ValueTask<IReadOnlyList<CommandContribution>> GetCommandsAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Converts a raw string token into a typed value.
/// </summary>
/// <remarks>
/// Registered under <see cref="TypeName"/> and resolved by name, because a descriptor names its
/// value types as strings rather than referencing <see cref="System.Type"/>. Implementations
/// must be pure and thread-safe: they run during parsing, which the engine treats as a
/// side-effect-free operation.
/// </remarks>
public interface IValueConverter
{
    /// <summary>
    /// Gets the name this converter is registered under, as it appears in
    /// <see cref="ValueTypeRef"/>.
    /// </summary>
    string TypeName { get; }

    /// <summary>
    /// Attempts the conversion.
    /// </summary>
    /// <param name="raw">The token as the user typed it.</param>
    /// <param name="context">What is being converted, for use in the failure message.</param>
    /// <param name="value">The converted value on success.</param>
    /// <param name="error">
    /// On failure, a message written for the person who typed the wrong thing. It should say
    /// what was expected, not merely that parsing failed.
    /// </param>
    /// <returns><see langword="true"/> on success.</returns>
    bool TryConvert(string raw, ValueConversionContext context, out object? value, out string? error);
}

/// <summary>
/// What is being converted, supplied to an <see cref="IValueConverter"/>.
/// </summary>
public sealed record ValueConversionContext
{
    private readonly ImmutableArray<string> _allowedValues = [];

    /// <summary>Gets the declared name of the option or argument, for the failure message.</summary>
    public required string Target { get; init; }

    /// <summary>Gets the declared value type.</summary>
    public required ValueTypeRef ValueType { get; init; }

    /// <summary>
    /// Gets the closed set of acceptable values, or empty when unrestricted.
    /// </summary>
    /// <remarks>
    /// The engine checks membership before invoking the converter, so a converter only needs to
    /// read this to improve its own message.
    /// </remarks>
    public ImmutableArray<string> AllowedValues
    {
        get => _allowedValues;
        init => _allowedValues = value.OrEmpty();
    }

    /// <inheritdoc/>
    /// <remarks>Compares <see cref="AllowedValues"/> element by element; see <see cref="StructuralEquality"/>.</remarks>
    public bool Equals(ValueConversionContext? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
            && string.Equals(Target, other.Target, StringComparison.Ordinal)
            && ValueType == other.ValueType
            && StructuralEquality.SequenceEqual(AllowedValues, other.AllowedValues);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(Target, ValueType, StructuralEquality.Combine(AllowedValues));
}

/// <summary>
/// Supplies option values from somewhere other than the command line or the environment,
/// typically a configuration file.
/// </summary>
/// <remarks>
/// <para>
/// Consulted third in the precedence chain the Command Line Interface Guidelines recommend:
/// command line, then environment variable, then this, then the declared default.
/// </para>
/// <para>
/// The engine ships no implementation. Where configuration lives, what format it is in, and how
/// it is discovered are decisions a CLI framework has no business making for its host.
/// </para>
/// </remarks>
public interface IConfigurationSource
{
    /// <summary>
    /// Attempts to supply a value for an option.
    /// </summary>
    /// <param name="commandPath">The resolved route, allowing per-command configuration.</param>
    /// <param name="optionName">The declared option name, without leading dashes.</param>
    /// <param name="value">The configured value, in its unparsed string form.</param>
    /// <returns><see langword="true"/> if this source has a value.</returns>
    bool TryGetValue(ImmutableArray<string> commandPath, string optionName, out string? value);
}

/// <summary>
/// The version of the plugin contract this assembly implements.
/// </summary>
/// <remarks>
/// A host loading a plugin compiled against a different major version of
/// <c>Respect.CommandLine.Abstractions</c> can reject it before its types are touched, which
/// turns a confusing <see cref="TypeLoadException"/> into a clear message. A plugin states which
/// version it was built against with <see cref="PluginContractAttribute"/>. See
/// <c>docs/versioning.md</c> for the policy.
/// </remarks>
public static class ContractVersion
{
    /// <summary>The contract version of this assembly.</summary>
    public const int Current = 1;

    /// <summary>The oldest contract version this assembly still understands.</summary>
    public const int MinimumSupported = 1;

    /// <summary>
    /// Determines whether a plugin built against the given contract version can be loaded.
    /// </summary>
    /// <param name="version">The version the plugin reports.</param>
    /// <returns><see langword="true"/> if the plugin is compatible.</returns>
    public static bool IsSupported(int version)
        => version >= MinimumSupported && version <= Current;
}

/// <summary>
/// Declares the plugin contract version an assembly was built against.
/// </summary>
/// <remarks>
/// <para>
/// A plugin writes <c>[assembly: PluginContract(ContractVersion.Current)]</c> once, and any host
/// can then answer the only question worth asking before it loads one: will this assembly's types
/// mean what I think they mean?
/// </para>
/// <para>
/// An attribute rather than a member on <see cref="ICommandProvider"/>, because the point of
/// asking is to reject an assembly <em>before</em> trusting it. A member has to be reached
/// through a type, and reaching a type means the type was loaded and, for an instance member, its
/// constructor was run — so the check would run the plugin's code to decide whether to run the
/// plugin's code, and would fail with the very <see cref="TypeLoadException"/> it exists to
/// prevent. An assembly attribute is metadata, readable with
/// <see cref="System.Reflection.CustomAttributeExtensions.GetCustomAttribute{T}(System.Reflection.Assembly)"/>
/// without executing anything.
/// </para>
/// <para>
/// An assembly that carries no such attribute is not a version-zero plugin; it is an assembly of
/// unknown provenance, which may not be a plugin at all. A host should say so and decline rather
/// than guess.
/// </para>
/// </remarks>
/// <param name="version">
/// The contract version, conventionally <see cref="ContractVersion.Current"/> as it stood when
/// the plugin was compiled. It is baked into the plugin's metadata as a constant, which is what
/// makes it readable without loading anything the plugin references.
/// </param>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class PluginContractAttribute(int version) : Attribute
{
    /// <summary>Gets the contract version the assembly was built against.</summary>
    public int Version { get; } = version;
}
