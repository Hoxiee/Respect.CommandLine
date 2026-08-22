namespace Respect.CommandLine;

/// <summary>
/// What to do when two commands claim the same name at the same place in the tree.
/// </summary>
/// <remarks>
/// <para>
/// A framework whose command set is fixed at compile time does not need this: a duplicate name is
/// a build error. Once plugins contribute commands at runtime, a collision is not a programming
/// mistake but an ordinary consequence of installing two plugins whose authors never met, and the
/// host — not the framework — is the only party that can say what should happen.
/// </para>
/// <para>
/// Every policy is deterministic and independent of how the host happened to enumerate its
/// plugins, except through registration order, which is used only to break exact ties.
/// </para>
/// </remarks>
public enum ConflictPolicy
{
    /// <summary>
    /// The higher <see cref="CommandContribution.Priority"/> takes the name, ties go to whichever
    /// was registered first, and the loser stays reachable by its qualified name.
    /// </summary>
    /// <remarks>
    /// The default, and the only policy under which nothing is lost. A host that gives its
    /// built-in commands <see cref="CommandContribution.BuiltInPriority"/> cannot have them
    /// shadowed by a plugin, and a plugin whose command loses is still reachable as
    /// <c>source:name</c> — see <see cref="CatalogCommand.IsShadowed"/>. Reported as a warning.
    /// </remarks>
    PriorityThenQualify = 0,

    /// <summary>
    /// The command already holding the name keeps it, and the newcomer is dropped silently.
    /// </summary>
    /// <remarks>
    /// For a host that wants first-registered-wins and no qualified names to explain to its users.
    /// The drop is recorded as a <see cref="DiagnosticSeverity.Hidden"/> diagnostic, so it is
    /// available to tooling without being printed.
    /// </remarks>
    FirstWins = 1,

    /// <summary>
    /// The newcomer is dropped and the collision is reported as an error.
    /// </summary>
    /// <remarks>
    /// Catalog construction still does not throw — it never does — but
    /// <see cref="CommandCatalog.HasErrors"/> becomes <see langword="true"/>, which lets a host
    /// that treats its plugin set as a curated, tested configuration refuse to run rather than
    /// guess which command the user meant.
    /// </remarks>
    Fail = 2,
}

/// <summary>
/// How a <see cref="CommandRegistry"/> resolves the tree.
/// </summary>
/// <remarks>
/// Read once when the registry is constructed. The properties are init-only so that a snapshot
/// cannot be built under rules different from the ones the registry was created with.
/// </remarks>
public sealed class CommandRegistryOptions
{
    /// <summary>
    /// Gets what to do when two commands claim the same name.
    /// Defaults to <see cref="ConflictPolicy.PriorityThenQualify"/>.
    /// </summary>
    public ConflictPolicy ConflictPolicy { get; init; } = ConflictPolicy.PriorityThenQualify;
}
