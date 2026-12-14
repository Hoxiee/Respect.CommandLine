namespace Respect.CommandLine;

/// <summary>
/// The invocation-target strings the process transport claims.
/// </summary>
/// <remarks>
/// A contribution declares <c>process:NAME</c> to ask for a worker registered under
/// <c>NAME</c>. The prefix keeps process targets separate from
/// <see cref="InvocationTargets.InProcess"/> and from any other transport a host installs.
/// </remarks>
public static class ProcessInvocationTargets
{
    /// <summary>The prefix every process invocation target starts with.</summary>
    public const string Prefix = "process:";

    /// <summary>
    /// Builds the invocation target for a named worker.
    /// </summary>
    /// <param name="name">The worker name, for example <c>git</c> or <c>sample-worker</c>.</param>
    /// <returns>The target string, <c>process:NAME</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or contains whitespace or a control character.</exception>
    public static string For(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (string.IsNullOrWhiteSpace(name) || name.Any(static character => char.IsWhiteSpace(character) || char.IsControl(character)))
        {
            throw new ArgumentException(
                "A process target name must not be empty or contain whitespace or control characters.",
                nameof(name));
        }

        return Prefix + name;
    }

    /// <summary>
    /// Determines whether an invocation target belongs to the process transport.
    /// </summary>
    /// <param name="invocationTarget">The target string declared by a contribution.</param>
    /// <returns><see langword="true"/> when the target starts with <see cref="Prefix"/>.</returns>
    public static bool IsProcessTarget(string? invocationTarget)
        => invocationTarget is not null
            && invocationTarget.StartsWith(Prefix, StringComparison.Ordinal);
}
