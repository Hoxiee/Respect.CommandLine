using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Whether a command appears in help and completion output.
/// </summary>
public enum CommandVisibility
{
    /// <summary>Listed normally.</summary>
    Normal = 0,

    /// <summary>Invocable but omitted from help listings. Used for internal or experimental commands.</summary>
    Hidden = 1,

    /// <summary>
    /// Listed with a deprecation notice and still invocable, but invoking it emits a warning
    /// diagnostic. See <see cref="CommandDescriptor.DeprecationMessage"/>.
    /// </summary>
    Deprecated = 2,
}

/// <summary>
/// A worked example shown in the <c>EXAMPLES</c> section of generated help.
/// </summary>
public sealed record ExampleDescriptor
{
    /// <summary>Gets the command line to show, without a leading shell prompt.</summary>
    public required string CommandLine { get; init; }

    /// <summary>Gets a one-line explanation of what the example does.</summary>
    public string? Description { get; init; }
}

/// <summary>
/// How a shell should produce completion candidates for a value.
/// </summary>
/// <remarks>
/// Nothing in version 0.1 consumes this. It is part of the model from the start so that
/// adding completion generation later is an additive change rather than a breaking one.
/// </remarks>
public enum CompletionKind
{
    /// <summary>No completion is offered.</summary>
    None = 0,

    /// <summary>Complete from a fixed list, taken from <see cref="CompletionHint.Values"/>.</summary>
    Values = 1,

    /// <summary>Complete filenames.</summary>
    File = 2,

    /// <summary>Complete directory names.</summary>
    Directory = 3,

    /// <summary>Complete from executables on <c>PATH</c>.</summary>
    Command = 4,

    /// <summary>
    /// Complete from the <see cref="ICompletionProvider"/> that <see cref="CompletionHint.Provider"/>
    /// names.
    /// </summary>
    /// <remarks>
    /// The name is a key in a table the host registered, not a command to spawn. A descriptor can
    /// arrive from outside this process, so a hint that spawned what it named would make pressing
    /// Tab execute a string that came over a socket.
    /// </remarks>
    Custom = 5,
}

/// <summary>
/// A declarative hint about how to complete a value.
/// </summary>
public sealed record CompletionHint
{
    private readonly ImmutableArray<string> _values = [];

    /// <summary>Gets the kind of completion to offer.</summary>
    public CompletionKind Kind { get; init; } = CompletionKind.None;

    /// <summary>Gets the fixed candidates used when <see cref="Kind"/> is <see cref="CompletionKind.Values"/>.</summary>
    public ImmutableArray<string> Values
    {
        get => _values;
        init => _values = value.OrEmpty();
    }

    /// <summary>
    /// Gets the name of the <see cref="ICompletionProvider"/> to ask when <see cref="Kind"/> is
    /// <see cref="CompletionKind.Custom"/>.
    /// </summary>
    /// <remarks>
    /// Resolved against a table the host registered. See <see cref="CompletionKind.Custom"/> for
    /// why it is a name and not a command line.
    /// </remarks>
    public string? Provider { get; init; }

    /// <summary>Gets a glob for completing filenames, such as <c>*.csproj</c>.</summary>
    public string? FilePattern { get; init; }

    /// <inheritdoc/>
    /// <remarks>Compares <see cref="Values"/> element by element; see <see cref="StructuralEquality"/>.</remarks>
    public bool Equals(CompletionHint? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
            && Kind == other.Kind
            && string.Equals(Provider, other.Provider, StringComparison.Ordinal)
            && string.Equals(FilePattern, other.FilePattern, StringComparison.Ordinal)
            && StructuralEquality.SequenceEqual(Values, other.Values);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(Kind, Provider, FilePattern, StructuralEquality.Combine(Values));
}
