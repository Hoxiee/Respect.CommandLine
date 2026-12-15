using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// The lazy shape of a snapshot-backed catalog node: it can answer routing lookups without
/// materializing every sibling, and deserialize its full descriptor only when a command is reached.
/// </summary>
internal abstract class LazyCatalogCommand
{
    public abstract bool HasChildren(CatalogCommand command);

    public abstract bool TryGetChild(CatalogCommand command, string name, out CatalogCommand? child);

    public abstract ImmutableArray<CatalogCommand> GetChildren(CatalogCommand command);

    public abstract CommandDescriptor GetFullDescriptor(CatalogCommand command);
}

/// <summary>
/// The lazy shape of a snapshot-backed root scope.
/// </summary>
internal abstract class LazyCatalogRoots
{
    public abstract ImmutableArray<CatalogCommand> GetRoots();

    public abstract bool TryGetRoot(string name, out CatalogCommand? command);

    /// <summary>
    /// Lists the root candidates without materializing a <see cref="CatalogCommand"/> per root.
    /// </summary>
    /// <remarks>
    /// A snapshot root listing is the hot path for every empty prompt. Most roots are never routed,
    /// so their full node, path, and descriptor projection is not needed just to print a menu.
    /// </remarks>
    public virtual bool TryListCompletion(
        string prefix,
        bool includeHidden,
        out ImmutableArray<CompletionItem> items)
    {
        items = [];
        return false;
    }
}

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
    internal static readonly FrozenDictionary<string, CatalogCommand> EmptyChildrenByName =
        FrozenDictionary<string, CatalogCommand>.Empty;

    private readonly ImmutableArray<CatalogCommand> _children;
    private readonly FrozenDictionary<string, CatalogCommand>? _childrenByName;
    private readonly LazyCatalogCommand? _lazy;

    internal CatalogCommand(
        CommandDescriptor descriptor,
        ImmutableArray<string> path,
        string sourceId,
        int priority,
        string invocationTarget,
        bool isShadowed,
        ImmutableArray<CatalogCommand> children,
        FrozenDictionary<string, CatalogCommand> childrenByName,
        ImmutableArray<OptionDescriptor> inheritedRecursiveOptions = default)
    {
        Descriptor = descriptor;
        Path = path;
        SourceId = sourceId;
        Priority = priority;
        InvocationTarget = invocationTarget;
        IsShadowed = isShadowed;
        _children = children;
        _childrenByName = childrenByName;
        InheritedRecursiveOptions = inheritedRecursiveOptions.IsDefault ? [] : inheritedRecursiveOptions;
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
        LazyCatalogCommand lazy)
        : this(
            descriptor,
            path,
            sourceId,
            priority: 0,
            invocationTarget: string.Empty,
            isShadowed,
            children: ImmutableArray<CatalogCommand>.Empty,
            childrenByName: EmptyChildrenByName)
    {
        _lazy = lazy;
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
    public ImmutableArray<CatalogCommand> Children
        => _lazy is { } lazy ? lazy.GetChildren(this) : _children;

    internal FrozenDictionary<string, CatalogCommand> ChildrenByName
        => _childrenByName ?? throw new InvalidOperationException(
            "A snapshot-backed command does not expose a materialized child lookup table.");

    /// <summary>Gets the complete declaration, materialising a snapshot node on first use.</summary>
    /// <remarks>
    /// For an ordinary catalog this is <see cref="Descriptor"/>. A snapshot node starts with the
    /// fields a listing needs; the options and arguments are read only when the node is routed.
    /// </remarks>
    internal CommandDescriptor FullDescriptor
        => _lazy is { } lazy ? lazy.GetFullDescriptor(this) : Descriptor;

    /// <summary>Gets a value indicating whether this command dispatches to subcommands.</summary>
    public bool HasChildren => _lazy is { } lazy ? lazy.HasChildren(this) : !_children.IsEmpty;

    /// <summary>Gets recursive options inherited from ancestors, nearest ancestor first.</summary>
    internal ImmutableArray<OptionDescriptor> InheritedRecursiveOptions { get; }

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

        if (_lazy is { } lazy)
        {
            return lazy.TryGetChild(this, name, out child);
        }

        if (_childrenByName!.TryGetValue(name, out child))
        {
            return true;
        }

        return TryResolveQualified(name, _childrenByName, _children, out child);
    }

    internal static bool TryResolveQualified(
        string name,
        FrozenDictionary<string, CatalogCommand> byName,
        ImmutableArray<CatalogCommand> commands,
        out CatalogCommand? command)
    {
        command = null;
        var colon = name.LastIndexOf(':');

        if (colon <= 0 || colon >= name.Length - 1)
        {
            return false;
        }

        var source = name.AsSpan(0, colon);
        var plain = name.AsSpan(colon + 1);
        var plainName = name[(colon + 1)..];

        if (byName.TryGetValue(plainName, out var candidate)
            && candidate.SourceId.AsSpan().SequenceEqual(source)
            && candidate.Descriptor.Name.AsSpan().SequenceEqual(plain))
        {
            command = candidate;
            return true;
        }

        foreach (var candidate2 in commands)
        {
            if (candidate2.IsShadowed
                && candidate2.SourceId.AsSpan().SequenceEqual(source)
                && candidate2.Descriptor.Name.AsSpan().SequenceEqual(plain))
            {
                command = candidate2;
                return true;
            }
        }

        return false;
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
        if (!HasChildren && Descriptor.Subcommands.IsEmpty)
        {
            return Descriptor;
        }

        var children = Children;
        var visible = ImmutableArray.CreateBuilder<CommandDescriptor>(children.Length);

        foreach (var child in children)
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
    private readonly ImmutableArray<CatalogCommand> _roots;
    private readonly FrozenDictionary<string, CatalogCommand>? _rootsByName;
    private readonly LazyCatalogRoots? _lazyRoots;
    private FrozenDictionary<CommandId, CatalogCommand>? _byId;
    private int _count;
    private ImmutableArray<CommandDescriptor> _descriptorProjection;
    private int _projectionBuilt;

    internal CommandCatalog(
        long version,
        ImmutableArray<CatalogCommand> roots,
        FrozenDictionary<string, CatalogCommand> rootsByName,
        int count,
        ImmutableArray<Diagnostic> diagnostics,
        bool hasShadowed = false)
    {
        Version = version;
        _roots = roots;
        _rootsByName = rootsByName;
        _byId = roots.IsEmpty ? FrozenDictionary<CommandId, CatalogCommand>.Empty : null;
        _count = count;
        Diagnostics = diagnostics;
        HasShadowed = hasShadowed;

        foreach (var diagnostic in diagnostics)
        {
            if (diagnostic.Severity == DiagnosticSeverity.Error)
            {
                HasErrors = true;
                break;
            }
        }
    }

    internal CommandCatalog(long version, LazyCatalogRoots lazyRoots)
    {
        Version = version;
        _roots = [];
        _lazyRoots = lazyRoots;
        _byId = null;
        _count = -1;
        Diagnostics = [];
    }

    /// <summary>Gets an empty catalog.</summary>
    public static CommandCatalog Empty { get; } = new(
        version: 0,
        roots: [],
        rootsByName: FrozenDictionary<string, CatalogCommand>.Empty,
        count: 0,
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
    public ImmutableArray<CatalogCommand> Roots
        => _lazyRoots is { } lazy ? lazy.GetRoots() : _roots;

    internal FrozenDictionary<string, CatalogCommand> RootsByName
        => _rootsByName ?? throw new InvalidOperationException(
            "A snapshot-backed catalog does not expose a materialized root lookup table.");

    internal bool TryListRootCompletion(
        string prefix,
        bool includeHidden,
        out ImmutableArray<CompletionItem> items)
    {
        if (_lazyRoots is { } lazyRoots)
        {
            return lazyRoots.TryListCompletion(prefix, includeHidden, out items);
        }

        items = [];
        return false;
    }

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

    internal bool HasShadowed { get; }

    /// <summary>Gets the number of commands in the tree, at every depth.</summary>
    public int Count
    {
        get
        {
            var count = Volatile.Read(ref _count);

            if (count >= 0)
            {
                return count;
            }

            var computed = 0;

            foreach (var _ in EnumerateAll())
            {
                computed++;
            }

            Volatile.Write(ref _count, computed);
            return computed;
        }
    }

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

        if (_rootsByName is { } rootsByName)
        {
            if (rootsByName.TryGetValue(name, out command))
            {
                return true;
            }

            return CatalogCommand.TryResolveQualified(name, rootsByName, _roots, out command);
        }

        return _lazyRoots!.TryGetRoot(name, out command);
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
    {
        var byId = Volatile.Read(ref _byId);

        if (byId is null)
        {
            var built = BuildById();
            byId = Interlocked.CompareExchange(ref _byId, built, null) ?? built;
        }

        return byId.TryGetValue(id, out command);
    }

    private FrozenDictionary<CommandId, CatalogCommand> BuildById()
    {
        var roots = Roots;
        var map = new Dictionary<CommandId, CatalogCommand>(roots.Length);

        Add(roots);

        return FrozenDictionary.ToFrozenDictionary(
            map,
            static entry => entry.Key,
            static entry => entry.Value,
            EqualityComparer<CommandId>.Default);

        void Add(ImmutableArray<CatalogCommand> commands)
        {
            foreach (var command in commands)
            {
                map[command.Id] = command;

                if (command.HasChildren)
                {
                    Add(command.Children);
                }
            }
        }
    }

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
    /// Gets the recursive options inherited by a command from its ancestors in this catalog.
    /// </summary>
    /// <param name="command">The command, which should belong to this catalog.</param>
    /// <returns>The inherited recursive options, nearest ancestor first.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// A recursive option is declared on an ancestor and applies to every descendant. The
    /// nearest ancestor wins when two declare the same option name. The result is used to build
    /// the command's effective syntax for parsing, help, and completion.
    /// </remarks>
    public ImmutableArray<OptionDescriptor> GetRecursiveOptions(CatalogCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (_lazyRoots is null)
        {
            return command.InheritedRecursiveOptions;
        }

        var path = command.Path;

        if (path.IsDefaultOrEmpty || path.Length <= 1)
        {
            return [];
        }

        ImmutableArray<OptionDescriptor>.Builder? result = null;
        HashSet<string>? seen = null;

        for (var length = path.Length - 1; length >= 1; length--)
        {
            if (!TryGetByPath(path[..length], out var ancestor) || ancestor is null)
            {
                continue;
            }

            foreach (var option in ancestor.FullDescriptor.Options)
            {
                if (option is not { Recursive: true })
                {
                    continue;
                }

                seen ??= new HashSet<string>(StringComparer.Ordinal);

                if (seen.Add(option.Name))
                {
                    (result ??= ImmutableArray.CreateBuilder<OptionDescriptor>()).Add(option);
                }
            }
        }

        return result?.ToImmutable() ?? [];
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
        if (Volatile.Read(ref _projectionBuilt) != 0)
        {
            return _descriptorProjection;
        }

        var roots = Roots;

        if (roots.IsEmpty)
        {
            _descriptorProjection = ImmutableArray<CommandDescriptor>.Empty;
            Volatile.Write(ref _projectionBuilt, 1);
            return _descriptorProjection;
        }

        var descriptors = ImmutableArray.CreateBuilder<CommandDescriptor>(roots.Length);

        foreach (var root in roots)
        {
            if (!root.IsShadowed)
            {
                descriptors.Add(root.ToDescriptor());
            }
        }

        var built = descriptors.ToImmutable();
        _descriptorProjection = built;
        Volatile.Write(ref _projectionBuilt, 1);
        return built;
    }
}
