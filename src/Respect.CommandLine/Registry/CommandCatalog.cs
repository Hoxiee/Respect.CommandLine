using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// A command as it sits in a resolved catalog: what was declared, where it ended up, and who
/// contributed it.
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="CommandDescriptor"/> on its own does not know its place in the tree — a plugin
/// can mount a command under a command it has never seen. This is the node that knows both, and
/// it is immutable: once a catalog is taken, nothing about it changes, however much the registry
/// it came from changes afterwards.
/// </para>
/// <para>
/// <see cref="Children"/> is authoritative for the tree, not
/// <see cref="CommandDescriptor.Subcommands"/>. The descriptor lists only what its own author
/// declared inline; the children here also include whatever was mounted underneath it by
/// someone else.
/// </para>
/// </remarks>
public sealed class CatalogCommand
{
    private readonly ImmutableDictionary<string, CatalogCommand> _childrenByName;
    private readonly ImmutableArray<CatalogCommand> _children;
    private readonly Lazy<(ImmutableArray<CatalogCommand> Children, ImmutableDictionary<string, CatalogCommand> ByName)>? _lazyChildren;
    private readonly Lazy<CommandDescriptor>? _lazyDescriptor;

    internal CatalogCommand(
        CommandDescriptor descriptor,
        ImmutableArray<string> path,
        string sourceId,
        int priority,
        string invocationTarget,
        bool isShadowed,
        ImmutableArray<CatalogCommand> children,
        ImmutableDictionary<string, CatalogCommand> childrenByName)
    {
        Descriptor = descriptor;
        Path = path;
        SourceId = sourceId;
        Priority = priority;
        InvocationTarget = invocationTarget;
        IsShadowed = isShadowed;
        _children = children;
        _childrenByName = childrenByName;
    }

    /// <summary>
    /// Creates a node whose children and full descriptor are read from a snapshot on first use.
    /// </summary>
    /// <remarks>
    /// Completion only needs the full options of the command on the route; every other node in a
    /// large root listing needs its name and summary. This keeps a cached hit proportional to the
    /// line rather than to the whole catalog.
    /// </remarks>
    internal CatalogCommand(
        CommandDescriptor descriptor,
        ImmutableArray<string> path,
        string sourceId,
        bool isShadowed,
        Func<(ImmutableArray<CatalogCommand> Children, ImmutableDictionary<string, CatalogCommand> ByName)>? children,
        Func<CommandDescriptor> fullDescriptor)
        : this(
            descriptor,
            path,
            sourceId,
            priority: 0,
            invocationTarget: string.Empty,
            isShadowed,
            children: [],
            childrenByName: ImmutableDictionary<string, CatalogCommand>.Empty.WithComparers(StringComparer.Ordinal))
    {
        _lazyChildren = children is null
            ? null
            : new Lazy<(ImmutableArray<CatalogCommand>, ImmutableDictionary<string, CatalogCommand>)>(
                children, LazyThreadSafetyMode.ExecutionAndPublication);

        _lazyDescriptor = new Lazy<CommandDescriptor>(
            fullDescriptor, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Gets the declaration, exactly as it was contributed.</summary>
    public CommandDescriptor Descriptor { get; }

    /// <summary>Gets the identifier the handler is resolved by.</summary>
    public CommandId Id => Descriptor.Id;

    /// <summary>Gets the command's own name, without its route.</summary>
    public string Name => Descriptor.Name;

    /// <summary>
    /// Gets the route to this command, as a user would type it.
    /// </summary>
    /// <remarks><c>["build", "wasm"]</c> for <c>app build wasm</c>. Empty for a root command's parent.</remarks>
    public ImmutableArray<string> Path { get; }

    /// <summary>Gets who contributed this command.</summary>
    public string SourceId { get; }

    /// <summary>Gets the precedence this command was contributed with.</summary>
    public int Priority { get; }

    /// <summary>Gets which invoker executes this command.</summary>
    public string InvocationTarget { get; }

    /// <summary>
    /// Gets a value indicating whether another command took this one's name.
    /// </summary>
    /// <remarks>
    /// Under <see cref="ConflictPolicy.PriorityThenQualify"/> the loser of a name conflict is kept
    /// rather than discarded: it stays reachable as <see cref="QualifiedName"/>, and by any alias
    /// it still holds, so a plugin cannot make another plugin's command unreachable merely by
    /// picking the same name. Its own subcommands are unaffected.
    /// </remarks>
    public bool IsShadowed { get; }

    /// <summary>
    /// Gets the name qualified by its source, as in <c>acme:build</c>.
    /// </summary>
    /// <remarks>
    /// Accepted wherever the plain name is, unless another command from the same source already
    /// claimed it. This is how a shadowed command is reached.
    /// </remarks>
    public string QualifiedName => SourceId + ":" + Descriptor.Name;

    /// <summary>
    /// Gets the name to offer this command under: its own, or the qualified form if it was shadowed.
    /// </summary>
    /// <remarks>
    /// The one rule that decides what a user should be told to type, in one place. A shadowed
    /// command's plain name routes to whoever won it, so advertising that name anywhere — help,
    /// completion, a suggestion after a typo — would name a command other than the one meant.
    /// The last segment of <see cref="Path"/> is this same name, resolved for every ancestor too.
    /// </remarks>
    public string AdvertisedName => IsShadowed ? QualifiedName : Descriptor.Name;

    /// <summary>Gets the commands mounted under this one, in the order they were contributed.</summary>
    public ImmutableArray<CatalogCommand> Children => _lazyChildren?.Value.Children ?? _children;

    internal ImmutableDictionary<string, CatalogCommand> ChildrenByName
        => _lazyChildren?.Value.ByName ?? _childrenByName;

    /// <summary>Gets the complete declaration, materialising a snapshot node on first use.</summary>
    /// <remarks>
    /// For an ordinary catalog this is <see cref="Descriptor"/>. A snapshot node starts with the
    /// fields a listing needs; the options and arguments are read only when the node is routed.
    /// </remarks>
    internal CommandDescriptor FullDescriptor => _lazyDescriptor?.Value ?? Descriptor;

    /// <summary>Gets a value indicating whether this command dispatches to subcommands.</summary>
    public bool HasChildren => !Children.IsEmpty;

    /// <summary>
    /// Finds the child a token resolves to.
    /// </summary>
    /// <param name="name">The token, matched against names, aliases, and qualified names.</param>
    /// <param name="child">The child, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if a child answers to <paramref name="name"/>.</returns>
    public bool TryGetChild(string name, out CatalogCommand? child)
    {
        if (name is null)
        {
            child = null;
            return false;
        }

        return ChildrenByName.TryGetValue(name, out child);
    }

    /// <summary>
    /// Enumerates this command and everything under it, depth first.
    /// </summary>
    /// <returns>This command, then each descendant.</returns>
    public IEnumerable<CatalogCommand> EnumerateSelfAndDescendants()
    {
        yield return this;

        foreach (var child in Children)
        {
            foreach (var descendant in child.EnumerateSelfAndDescendants())
            {
                yield return descendant;
            }
        }
    }

    /// <summary>
    /// Projects this node back into a self-contained descriptor, with the mounted tree inlined
    /// into <see cref="CommandDescriptor.Subcommands"/>.
    /// </summary>
    /// <returns>The descriptor.</returns>
    /// <remarks>
    /// <para>
    /// This is what makes the composed tree serializable again, and it is the point of keeping
    /// the model free of executable state: what a plugin mounted at runtime comes back out as
    /// ordinary data, which is what <c>--help --json</c> emits and what a GUI shell or another
    /// process can consume without referencing this assembly.
    /// </para>
    /// <para>
    /// Shadowed children are omitted, because a descriptor cannot express two subcommands with
    /// the same name and their qualified form is not a legal name. They are still reachable
    /// through <see cref="Children"/> and are reported in <see cref="CommandCatalog.Diagnostics"/>.
    /// </para>
    /// </remarks>
    public CommandDescriptor ToDescriptor()
    {
        var visible = ImmutableArray.CreateBuilder<CommandDescriptor>(Children.Length);

        foreach (var child in Children)
        {
            if (!child.IsShadowed)
            {
                visible.Add(child.ToDescriptor());
            }
        }

        return Descriptor with { Subcommands = visible.ToImmutable() };
    }

    /// <inheritdoc/>
    public override string ToString() => Path.IsEmpty ? Name : string.Join(' ', Path);
}

/// <summary>
/// An immutable snapshot of every command a registry knows about, resolved into a tree.
/// </summary>
/// <remarks>
/// <para>
/// The split between <see cref="CommandRegistry"/> and this type is what makes dynamic
/// registration safe. Routing, parsing, help, and execution all read a snapshot, so a plugin
/// finishing its load halfway through an invocation cannot change the tree the invocation is
/// being resolved against. Nothing here is lazy and nothing here can be mutated.
/// </para>
/// <para>
/// Building a catalog never throws. A plugin that contributes a malformed descriptor, claims a
/// name another plugin already has, or mounts under a command that does not exist produces a
/// <see cref="Diagnostic"/> and loses that one command; the rest of the CLI keeps working. A
/// host that would rather not run at all can check <see cref="HasErrors"/>.
/// </para>
/// </remarks>
public sealed class CommandCatalog
{
    private readonly ImmutableDictionary<string, CatalogCommand> _rootsByName;
    private readonly ImmutableDictionary<CommandId, CatalogCommand> _byId;

    internal CommandCatalog(
        long version,
        ImmutableArray<CatalogCommand> roots,
        ImmutableDictionary<string, CatalogCommand> rootsByName,
        ImmutableDictionary<CommandId, CatalogCommand> byId,
        ImmutableArray<Diagnostic> diagnostics)
    {
        Version = version;
        Roots = roots;
        _rootsByName = rootsByName;
        _byId = byId;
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

    /// <summary>Gets an empty catalog.</summary>
    public static CommandCatalog Empty { get; } = new(
        version: 0,
        roots: [],
        rootsByName: ImmutableDictionary<string, CatalogCommand>.Empty.WithComparers(StringComparer.Ordinal),
        byId: ImmutableDictionary<CommandId, CatalogCommand>.Empty,
        diagnostics: []);

    /// <summary>
    /// Gets the registry version this snapshot was taken at.
    /// </summary>
    /// <remarks>
    /// Monotonic, and the only thing needed to tell whether a held snapshot is stale. A GUI shell
    /// that caches a rendered command palette compares this rather than the tree.
    /// </remarks>
    public long Version { get; }

    /// <summary>Gets the top-level commands, in the order they were contributed.</summary>
    public ImmutableArray<CatalogCommand> Roots { get; }

    internal ImmutableDictionary<string, CatalogCommand> RootsByName => _rootsByName;

    /// <summary>
    /// Gets everything that went wrong while resolving the tree, in the order discovered.
    /// </summary>
    /// <remarks>
    /// Rebuilt with the catalog, so the same problem is reported again by the next snapshot until
    /// the contribution behind it is withdrawn or fixed.
    /// </remarks>
    public ImmutableArray<Diagnostic> Diagnostics { get; }

    /// <summary>Gets a value indicating whether any diagnostic is an error.</summary>
    public bool HasErrors { get; }

    /// <summary>Gets the number of commands in the tree, at every depth.</summary>
    public int Count => _byId.Count;

    /// <summary>
    /// Finds a top-level command by the token a user typed.
    /// </summary>
    /// <param name="name">The token, matched against names, aliases, and qualified names.</param>
    /// <param name="command">The command, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if a root command answers to <paramref name="name"/>.</returns>
    public bool TryGetRoot(string name, out CatalogCommand? command)
    {
        if (name is null)
        {
            command = null;
            return false;
        }

        return _rootsByName.TryGetValue(name, out command);
    }

    /// <summary>
    /// Finds a command by identifier, at any depth.
    /// </summary>
    /// <param name="id">The identifier.</param>
    /// <param name="command">The command, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if the catalog contains <paramref name="id"/>.</returns>
    /// <remarks>
    /// This is the lookup execution uses: a handler is resolved by identifier, never by name, so
    /// that renaming a command to resolve a collision cannot change which code runs.
    /// </remarks>
    public bool TryGetById(CommandId id, out CatalogCommand? command)
        => _byId.TryGetValue(id, out command);

    /// <summary>
    /// Walks a route of tokens from the root.
    /// </summary>
    /// <param name="path">The tokens, as a user would type them.</param>
    /// <param name="command">The command at the end of the route, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if the whole route resolves.</returns>
    public bool TryGetByPath(ImmutableArray<string> path, out CatalogCommand? command)
    {
        command = null;

        if (path.IsDefaultOrEmpty)
        {
            return false;
        }

        if (!TryGetRoot(path[0], out var current))
        {
            return false;
        }

        for (var i = 1; i < path.Length; i++)
        {
            if (!current!.TryGetChild(path[i], out current))
            {
                return false;
            }
        }

        command = current;
        return true;
    }

    /// <summary>
    /// Enumerates every command in the tree, depth first.
    /// </summary>
    /// <returns>Each command, roots in contribution order.</returns>
    /// <remarks>Includes shadowed commands, which <see cref="ToDescriptors"/> leaves out.</remarks>
    public IEnumerable<CatalogCommand> EnumerateAll()
    {
        foreach (var root in Roots)
        {
            foreach (var command in root.EnumerateSelfAndDescendants())
            {
                yield return command;
            }
        }
    }

    /// <summary>
    /// Projects the whole resolved tree back into descriptors.
    /// </summary>
    /// <returns>One descriptor per top-level command, each carrying its subtree inline.</returns>
    /// <remarks>
    /// The composed tree, including everything mounted at runtime, as plain serializable data.
    /// See <see cref="CatalogCommand.ToDescriptor"/>.
    /// </remarks>
    public ImmutableArray<CommandDescriptor> ToDescriptors()
    {
        var descriptors = ImmutableArray.CreateBuilder<CommandDescriptor>(Roots.Length);

        foreach (var root in Roots)
        {
            if (!root.IsShadowed)
            {
                descriptors.Add(root.ToDescriptor());
            }
        }

        return descriptors.ToImmutable();
    }
}
