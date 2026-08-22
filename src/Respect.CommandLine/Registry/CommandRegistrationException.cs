using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Thrown when a command cannot be registered because its own declaration is invalid.
/// </summary>
/// <remarks>
/// <para>
/// The registry draws a deliberate line here. A descriptor that is wrong <em>in itself</em> —
/// a malformed name, a variadic argument that is not last, an option depending on one that does
/// not exist — is a bug in the code that wrote it, and throwing puts the stack trace inside the
/// plugin that caused it, at the moment it caused it. That is worth an exception.
/// </para>
/// <para>
/// A conflict <em>between</em> plugins is not: it is nobody's bug, it is discovered while
/// resolving the tree rather than while registering, and killing the CLI over it would let one
/// plugin take down a host it has no relationship with. Those become
/// <see cref="CommandCatalog.Diagnostics"/> instead, and building a catalog never throws.
/// </para>
/// </remarks>
public sealed class CommandRegistrationException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="CommandRegistrationException"/> class.</summary>
    public CommandRegistrationException()
        : base("The command could not be registered.")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="CommandRegistrationException"/> class.</summary>
    /// <param name="message">The message.</param>
    public CommandRegistrationException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="CommandRegistrationException"/> class.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The cause.</param>
    public CommandRegistrationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    internal CommandRegistrationException(string message, ImmutableArray<Diagnostic> diagnostics)
        : base(message)
        => Diagnostics = diagnostics.IsDefault ? [] : diagnostics;

    /// <summary>
    /// Gets the validation failures behind this exception, or empty if it was thrown without them.
    /// </summary>
    /// <remarks>
    /// Carries the stable <see cref="Diagnostic.Code"/> of each failure, so a plugin host can
    /// report them the same way it reports any other diagnostic rather than parsing
    /// <see cref="Exception.Message"/>.
    /// </remarks>
    public ImmutableArray<Diagnostic> Diagnostics { get; } = [];
}
