using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Respect.CommandLine;

/// <summary>
/// Resolves a flat set of contributions into an immutable command tree.
/// </summary>
/// <remarks>
/// <para>
/// A pure function of its inputs: the same contributions in the same order always produce the
/// same catalog, and nothing here reads the registry, the clock, or the environment. That is
/// what makes conflict resolution testable without a registry, and it is why the registry does
/// no tree work of its own.
/// </para>
/// <para>
/// Nothing in here throws. Every way a contribution can be wrong — malformed descriptor,
/// duplicate identifier, a name another command already holds, a parent that does not exist —
/// costs that contribution its place and produces a <see cref="Diagnostic"/>. A CLI whose
/// third-party plugin is broken must still run its own commands.
/// </para>
/// </remarks>
internal sealed class CatalogBuilder
{
    /// <summary>
    /// How deep a subcommand tree may go before it is treated as malformed.
    /// </summary>
    /// <remarks>
    /// Descriptors are data, and data can arrive from a plugin manifest or over a wire. Without a
    /// bound, a tree that references itself deeply enough would overflow the stack here and in
    /// every consumer that walks it. No real CLI is close to this.
    /// </remarks>
    private const int MaxDepth = 32;

    /// <summary>
    /// How many commands one catalog may hold before the rest are dropped.
    /// </summary>
    /// <remarks>
    /// The depth bound stops a tree that references itself; this one stops a tree that is wide.
    /// Descriptors are values, so one subtree shared between every branch describes a command for
    /// every path through it, and every consumer that walks the catalog — help, completion,
    /// validation — pays for all of them. Paired with <c>DescriptorValidator</c>'s identical
    /// literal, which cannot be shared across the package boundary; the two must move together.
    /// </remarks>
    internal const int MaxCommands = 10_000;

    private readonly ImmutableArray<Diagnostic>.Builder _diagnostics;
    private readonly Dictionary<CommandId, Node> _byId;
    private readonly Scope _root;
    private readonly ConflictPolicy _policy;
    private readonly CommandCatalog? _previous;
    private readonly IReadOnlyList<DescriptorValidationResult>? _validations;
    private int _placed;
    private bool _reportedFull;
    private bool _anyShadowed;

    private CatalogBuilder(
        ConflictPolicy policy,
        IReadOnlyList<Diagnostic> providerFailures,
        int expected,
        CommandCatalog? previous,
        IReadOnlyList<DescriptorValidationResult>? validations)
    {
        _policy = policy;
        _diagnostics = ImmutableArray.CreateBuilder<Diagnostic>(providerFailures.Count + 4);
        _diagnostics.AddRange(providerFailures);
        _byId = new Dictionary<CommandId, Node>(expected);
        _root = new Scope([], expected);
        _previous = previous;
        _validations = validations;
    }

    /// <summary>
    /// Builds a catalog.
    /// </summary>
    /// <param name="contributions">The contributions, in registration order.</param>
    /// <param name="policy">How to resolve two commands claiming one name.</param>
    /// <param name="version">The registry version to stamp the snapshot with.</param>
    /// <param name="providerFailures">
    /// Diagnostics for providers that could not be asked for their commands at all. They are
    /// seeded ahead of everything the contributions produce, because they explain commands the
    /// user cannot see rather than a contribution that was dropped.
    /// </param>
    /// <param name="previous">
    /// The last catalog built by the same registry, or <see langword="null"/>. Subtrees whose
    /// declaration and routing facts are unchanged are reused from it.
    /// </param>
    /// <param name="validations">
    /// Already-computed validation results aligned with the leading entries of
    /// <paramref name="contributions"/>, or <see langword="null"/> when every contribution must be
    /// validated here. Provider contributions are always validated here.
    /// </param>
    /// <returns>The catalog. Never <see langword="null"/>, and never partially built.</returns>
    internal static CommandCatalog Build(
        IReadOnlyList<CommandContribution> contributions,
        ConflictPolicy policy,
        long version,
        IReadOnlyList<Diagnostic> providerFailures,
        CommandCatalog? previous = null,
        IReadOnlyList<DescriptorValidationResult>? validations = null)
        => new CatalogBuilder(policy, providerFailures, contributions.Count, previous, validations)
            .Run(contributions, version);

    private CommandCatalog Run(IReadOnlyList<CommandContribution> contributions, long version)
    {
        var pending = Accepted(contributions);

        // Mounting is resolved in rounds rather than one pass, because a contribution may mount
        // under a command that is itself mounted by a later contribution: a plugin adding
        // "build wasm" can be registered before the plugin that adds "build".
        while (pending.Count > 0)
        {
            List<CommandContribution>? deferred = null;

            foreach (var contribution in pending)
            {
                if (contribution.ParentPath.Length >= MaxDepth)
                {
                    _diagnostics.Add(Diagnostic.Error(
                        DiagnosticCodes.InvalidDescriptor,
                        $"'{contribution.Descriptor.Name}' from '{contribution.SourceId}' mounts under a path " +
                        $"more than {MaxDepth} deep. The command was dropped.",
                        contribution.Descriptor.Name));
                    continue;
                }

                if (TryResolveParent(contribution.ParentPath, out var scope))
                {
                    Place(
                        contribution.Descriptor,
                        contribution.SourceId,
                        contribution.Priority,
                        contribution.InvocationTarget,
                        scope,
                        depth: 1);
                }
                else
                {
                    (deferred ??= new List<CommandContribution>()).Add(contribution);
                }
            }

            if (deferred is null)
            {
                pending = Array.Empty<CommandContribution>();
                break;
            }

            // A round that placed nothing will place nothing next time either: what is left is
            // waiting on a parent nobody contributes.
            if (deferred.Count == pending.Count)
            {
                pending = deferred;
                break;
            }

            pending = deferred;
        }

        foreach (var orphan in pending)
        {
            _diagnostics.Add(Diagnostic.Error(
                DiagnosticCodes.UnknownParentPath,
                $"'{orphan.Descriptor.Name}' from '{orphan.SourceId}' is mounted under " +
                $"'{string.Join(' ', orphan.ParentPath)}', which no command occupies. The command was dropped.",
                orphan.Descriptor.Name));
        }

        return Freeze(version);
    }

    /// <summary>
    /// Filters the contributions down to the ones that will be placed, resolving duplicate
    /// identifiers.
    /// </summary>
    private IReadOnlyList<CommandContribution> Accepted(IReadOnlyList<CommandContribution> contributions)
    {
        List<CommandContribution>? accepted = null;
        var slots = new Dictionary<CommandId, int>(contributions.Count);
        var acceptedCount = 0;

        for (var index = 0; index < contributions.Count; index++)
        {
            var contribution = contributions[index];

            if (contribution is null)
            {
                EnsureAccepted(index);
                continue;
            }

            // A provider is untrusted input, and `required` is a compile-time promise only. A
            // malformed contribution must cost its source its commands, not abort the whole
            // catalog build with an ArgumentNullException from the validator.
            if (contribution.Descriptor is null)
            {
                _diagnostics.Add(Diagnostic.Error(
                    DiagnosticCodes.InvalidDescriptor,
                    $"A contribution from '{contribution.SourceId}' has no descriptor and was dropped.",
                    contribution.SourceId));

                EnsureAccepted(index);
                continue;
            }

            var validation = _validations is not null && index < _validations.Count
                ? _validations[index]
                : DescriptorValidator.Validate(contribution.Descriptor);

            // Warnings travel with the catalog rather than being dropped: a host that wants to
            // show plugin authors what is questionable about their descriptors has nowhere else
            // to read them, since a warning does not stop registration.
            foreach (var diagnostic in validation.Diagnostics)
            {
                _diagnostics.Add(Attribute(diagnostic, contribution));
            }

            if (!validation.IsValid)
            {
                EnsureAccepted(index);
                continue;
            }

            var id = contribution.Descriptor.Id;

            if (slots.TryGetValue(id, out var slot))
            {
                EnsureAccepted(index);

                if (contribution.Replace)
                {
                    // The replacement takes the original's place in the ordering, so overriding a
                    // built-in command does not move it to the bottom of the help listing. Said
                    // out loud rather than done silently: Replace is a host-level decision, and a
                    // host diagnosing why a command changed behaviour has nowhere else to learn
                    // who stood in for whom.
                    _diagnostics.Add(new Diagnostic
                    {
                        Code = DiagnosticCodes.DuplicateCommandId,
                        Severity = DiagnosticSeverity.Info,
                        Message = $"Command '{id}' contributed by '{accepted![slot].SourceId}' was " +
                            $"replaced by '{contribution.SourceId}'.",
                        Target = id.Value,
                    });

                    accepted[slot] = contribution;
                }
                else
                {
                    _diagnostics.Add(Diagnostic.Error(
                        DiagnosticCodes.DuplicateCommandId,
                        $"Command '{id}' is contributed twice, by '{accepted![slot].SourceId}' and " +
                        $"'{contribution.SourceId}'. Set Replace to override deliberately; the second was dropped.",
                        id.Value));
                }

                continue;
            }

            slots[id] = acceptedCount++;
            accepted?.Add(contribution);
        }

        return accepted ?? contributions;

        void EnsureAccepted(int currentIndex)
        {
            if (accepted is not null)
            {
                return;
            }

            accepted = new List<CommandContribution>(contributions.Count);

            // Everything before the first anomaly was valid and unique, so it is exactly the
            // accepted prefix and already occupies the same slots.
            for (var prior = 0; prior < currentIndex; prior++)
            {
                if (contributions[prior] is not null)
                {
                    accepted.Add(contributions[prior]);
                }
            }
        }
    }

    private bool TryResolveParent(ImmutableArray<string> parentPath, [NotNullWhen(true)] out Scope? scope)
    {
        scope = _root;

        if (parentPath.IsDefaultOrEmpty)
        {
            return true;
        }

        foreach (var segment in parentPath)
        {
            // A null segment is malformed provider data. Reporting it as an unknown parent is
            // better than letting Dictionary.TryGetValue throw and take down every command.
            if (segment is null || !scope.TryGetKey(segment, out var parent))
            {
                scope = null;
                return false;
            }

            scope = parent.Scope;
        }

        return true;
    }

    /// <summary>
    /// Places one descriptor and everything it declares inline.
    /// </summary>
    /// <remarks>
    /// Inline subcommands go through exactly the same path as top-level contributions, inheriting
    /// their contribution's source and invocation target. A subcommand a plugin declared inline
    /// and one it mounted with <see cref="CommandContribution.ParentPath"/> therefore end up
    /// indistinguishable in the catalog, which is what lets the two mechanisms coexist.
    /// </remarks>
    private void Place(
        CommandDescriptor descriptor,
        string sourceId,
        int priority,
        string invocationTarget,
        Scope scope,
        int depth)
    {
        if (depth > MaxDepth)
        {
            _diagnostics.Add(Diagnostic.Error(
                DiagnosticCodes.InvalidDescriptor,
                $"'{descriptor.Name}' from '{sourceId}' nests subcommands more than {MaxDepth} deep. " +
                "The subtree was dropped.",
                descriptor.Name));

            return;
        }

        if (_placed == MaxCommands)
        {
            // Once, however many subtrees run into it: a catalog this size has a diagnostic per
            // dropped command to give, and the count is the only part that is news.
            if (!_reportedFull)
            {
                _reportedFull = true;

                _diagnostics.Add(Diagnostic.Error(
                    DiagnosticCodes.CommandTreeTooLarge,
                    $"The command tree holds {MaxCommands} commands, which is as many as the engine " +
                    $"will place. '{descriptor.Name}' from '{sourceId}' and everything after it was dropped.",
                    descriptor.Name));
            }

            return;
        }

        if (_byId.TryGetValue(descriptor.Id, out var owner))
        {
            _diagnostics.Add(Diagnostic.Error(
                DiagnosticCodes.DuplicateCommandId,
                $"Command '{descriptor.Id}' is already taken by '{Describe(owner)}' from '{owner.SourceId}'. " +
                $"'{descriptor.Name}' from '{sourceId}' was dropped.",
                descriptor.Id.Value));

            return;
        }

        var node = new Node(descriptor, sourceId, priority, invocationTarget, PathFor(scope, descriptor));

        if (!Attach(scope, node))
        {
            return;
        }

        _byId[descriptor.Id] = node;
        _placed++;

        foreach (var subcommand in descriptor.Subcommands)
        {
            Place(subcommand, sourceId, priority, invocationTarget, node.Scope, depth + 1);
        }
    }

    private ImmutableArray<string> PathFor(Scope scope, CommandDescriptor descriptor)
    {
        if (_previous is not null
            && _previous.TryGetById(descriptor.Id, out var prior)
            && prior is not null
            && !prior.IsShadowed
            && prior.Path.Length == scope.Path.Length + 1
            && string.Equals(prior.Path[^1], descriptor.Name, StringComparison.Ordinal))
        {
            var same = true;

            for (var index = 0; index < scope.Path.Length; index++)
            {
                if (!string.Equals(prior.Path[index], scope.Path[index], StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                return prior.Path;
            }
        }

        return scope.Path.Add(descriptor.Name);
    }

    /// <summary>
    /// Adds a node to a scope, resolving every token it wants to answer to.
    /// </summary>
    /// <returns><see langword="false"/> if the node was dropped instead of placed.</returns>
    private bool Attach(Scope scope, Node node)
    {
        var name = node.Descriptor.Name;
        var keys = scope.GetKeys();

        if (keys.TryGetValue(name, out var holder))
        {
            // Two commands from one source with one name at one path is a mistake in a single
            // plugin, not a conflict between plugins, and no policy makes it meaningful: the
            // qualified form that would rescue a loser is already taken by the winner.
            if (TryFindSameSourceName(scope, node, holder, out var twin))
            {
                _diagnostics.Add(Diagnostic.Error(
                    DiagnosticCodes.CommandNameConflict,
                    $"'{node.SourceId}' contributes two commands named '{name}' {At(scope)}: " +
                    $"'{twin.Descriptor.Id}' and '{node.Descriptor.Id}'. The second was dropped.",
                    name));

                return false;
            }

            if (!ResolveNameConflict(scope, node, holder))
            {
                return false;
            }
        }
        else
        {
            keys[name] = node;
        }

        foreach (var alias in node.Descriptor.Aliases)
        {
            if (!keys.TryGetValue(alias, out var aliasHolder))
            {
                keys[alias] = node;
                continue;
            }

            if (aliasHolder == node)
            {
                continue;
            }

            // An alias is never taken from whoever holds it, whatever the priorities: silently
            // moving one would change what an existing script means. Only the alias is lost, and
            // the command keeps its name.
            _diagnostics.Add(Conflict(
                $"'{name}' from '{node.SourceId}' cannot use the alias '{alias}' {At(scope)}: " +
                $"'{aliasHolder.Descriptor.Id}' already answers to it. The alias was not applied.",
                alias));
        }

        scope.GetChildren().Add(node);
        return true;
    }

    private static bool TryFindSameSourceName(
        Scope scope,
        Node node,
        Node holder,
        out Node twin)
    {
        if (string.Equals(holder.SourceId, node.SourceId, StringComparison.Ordinal)
            && string.Equals(holder.Descriptor.Name, node.Descriptor.Name, StringComparison.Ordinal))
        {
            twin = holder;
            return true;
        }

        if (scope.ChildrenOrNull is { } children)
        {
            foreach (var candidate in children)
            {
                if (string.Equals(candidate.SourceId, node.SourceId, StringComparison.Ordinal)
                    && string.Equals(candidate.Descriptor.Name, node.Descriptor.Name, StringComparison.Ordinal))
                {
                    twin = candidate;
                    return true;
                }
            }
        }

        twin = null!;
        return false;
    }

    /// <summary>
    /// Decides which of two commands claiming one name keeps it.
    /// </summary>
    /// <returns><see langword="false"/> if the candidate was dropped.</returns>
    private bool ResolveNameConflict(Scope scope, Node candidate, Node holder)
    {
        var name = candidate.Descriptor.Name;

        switch (_policy)
        {
            case ConflictPolicy.Fail:
                _diagnostics.Add(Diagnostic.Error(
                    DiagnosticCodes.CommandNameConflict,
                    $"'{name}' {At(scope)} is claimed by both '{holder.Descriptor.Id}' from " +
                    $"'{holder.SourceId}' and '{candidate.Descriptor.Id}' from '{candidate.SourceId}'. " +
                    "The second was dropped.",
                    name));

                return false;

            case ConflictPolicy.FirstWins:
                // Hidden rather than absent: the policy asks for silence in the output, not for
                // the fact to be unrecoverable by a host diagnosing why a command vanished.
                _diagnostics.Add(new Diagnostic
                {
                    Code = DiagnosticCodes.CommandNameConflict,
                    Severity = DiagnosticSeverity.Hidden,
                    Message = $"'{candidate.Descriptor.Id}' from '{candidate.SourceId}' was dropped: " +
                        $"'{holder.Descriptor.Id}' already answers to '{name}' {At(scope)}.",
                    Target = name,
                });

                return false;

            default:
                // Higher priority wins; equal priority leaves the name where it already is, so
                // registration order breaks the tie and the result does not depend on how the
                // host happened to enumerate its plugins.
                var loser = candidate.Priority > holder.Priority ? holder : candidate;

                if (loser == holder)
                {
                    scope.GetKeys()[name] = candidate;
                }

                loser.IsShadowed = true;
                _anyShadowed = true;

                _diagnostics.Add(Diagnostic.Warning(
                    DiagnosticCodes.CommandNameConflict,
                    $"'{name}' {At(scope)} is claimed by both '{holder.Descriptor.Id}' from " +
                    $"'{holder.SourceId}' and '{candidate.Descriptor.Id}' from '{candidate.SourceId}'. " +
                    $"'{loser.Descriptor.Id}' is reachable as '{loser.QualifiedName}'.",
                    name));

                return true;
        }
    }

    private CommandCatalog Freeze(long version)
    {
        var (roots, rootsByName) = FreezeScope(_root, [], _previous, []);

        return new CommandCatalog(
            version, roots, rootsByName, _byId.Count, _diagnostics.ToImmutable(), _anyShadowed);
    }

    private static (ImmutableArray<CatalogCommand> Children, FrozenDictionary<string, CatalogCommand> ByName) FreezeScope(
        Scope scope,
        ImmutableArray<string> path,
        CommandCatalog? previous,
        ImmutableArray<OptionDescriptor> inheritedRecursiveOptions)
    {
        if (!scope.HasChildren)
        {
            return (ImmutableArray<CatalogCommand>.Empty, CatalogCommand.EmptyChildrenByName);
        }

        var childNodes = scope.ChildrenOrNull!;
        var children = ImmutableArray.CreateBuilder<CatalogCommand>(childNodes.Count);

        foreach (var child in childNodes)
        {
            var command = FreezeNode(child, path, previous, inheritedRecursiveOptions);
            child.Frozen = command;
            children.Add(command);
        }

        var byName = scope.KeysOrNull!.ToFrozenDictionary(
            static entry => entry.Key,
            static entry => entry.Value.Frozen!,
            StringComparer.Ordinal);

        return (children.Count == children.Capacity ? children.MoveToImmutable() : children.ToImmutable(), byName);
    }

    private static CatalogCommand FreezeNode(
        Node node,
        ImmutableArray<string> parentPath,
        CommandCatalog? previous,
        ImmutableArray<OptionDescriptor> inheritedRecursiveOptions)
    {
        // The route is built here rather than while placing, because shadowing is not settled until
        // every contribution has been seen: a command placed first can lose its name to one
        // registered later, and the route it is reached by changes with it — as does the route of
        // everything underneath it, which is why the resolved path is threaded down rather than
        // patched afterwards.
        var path = ResolvePath(node, parentPath);
        var childInherited = WithRecursiveOptions(node.Descriptor, inheritedRecursiveOptions);
        var (children, byName) = node.ScopeOrNull is { } childScope
            ? FreezeScope(childScope, path, previous, childInherited)
            : (ImmutableArray<CatalogCommand>.Empty, CatalogCommand.EmptyChildrenByName);

        // A registry rebuild after one new command otherwise allocates a node for every command
        // that did not change. Reusing an old node is safe only when its declaration is the same
        // object and every fact that can affect routing matches; anything else falls back to a new
        // node, so conflict and shadowing behaviour is unchanged.
        if (previous is not null
            && previous.TryGetById(node.Descriptor.Id, out var prior)
            && prior is not null
            && ReferenceEquals(prior.Descriptor, node.Descriptor)
            && string.Equals(prior.SourceId, node.SourceId, StringComparison.Ordinal)
            && prior.Priority == node.Priority
            && string.Equals(prior.InvocationTarget, node.InvocationTarget, StringComparison.Ordinal)
            && prior.IsShadowed == node.IsShadowed
            && prior.Path.AsSpan().SequenceEqual(path.AsSpan())
            && prior.InheritedRecursiveOptions.AsSpan().SequenceEqual(inheritedRecursiveOptions.AsSpan())
            && SameChildren(prior.Children, children))
        {
            return prior;
        }

        return new CatalogCommand(
            node.Descriptor,
            path,
            node.SourceId,
            node.Priority,
            node.InvocationTarget,
            node.IsShadowed,
            children,
            byName,
            inheritedRecursiveOptions);
    }

    private static ImmutableArray<OptionDescriptor> WithRecursiveOptions(
        CommandDescriptor descriptor,
        ImmutableArray<OptionDescriptor> inherited)
    {
        ImmutableArray<OptionDescriptor>.Builder? result = null;
        HashSet<string>? seen = null;

        foreach (var option in descriptor.Options)
        {
            if (option is { Recursive: true })
            {
                result ??= ImmutableArray.CreateBuilder<OptionDescriptor>(descriptor.Options.Length + inherited.Length);
                seen ??= new HashSet<string>(StringComparer.Ordinal);

                if (seen.Add(option.Name))
                {
                    result.Add(option);
                }
            }
        }

        if (result is null)
        {
            return inherited;
        }

        foreach (var option in inherited)
        {
            if (option is not null && seen!.Add(option.Name))
            {
                result.Add(option);
            }
        }

        return result.ToImmutable();
    }

    private static bool SameChildren(
        ImmutableArray<CatalogCommand> previous,
        ImmutableArray<CatalogCommand> current)
    {
        if (previous.Length != current.Length)
        {
            return false;
        }

        for (var index = 0; index < current.Length; index++)
        {
            if (!ReferenceEquals(previous[index], current[index]))
            {
                return false;
            }
        }

        return true;
    }

    private static ImmutableArray<string> ResolvePath(Node node, ImmutableArray<string> parentPath)
    {
        if (node.IsShadowed)
        {
            return parentPath.Add(node.QualifiedName);
        }

        // A command that kept its name under an ancestry that kept theirs has exactly the path it
        // was placed at. Reusing that array avoids one allocation per ordinary node per build.
        var existing = node.Path;

        if (existing.Length == parentPath.Length + 1)
        {
            var same = true;

            for (var index = 0; index < parentPath.Length; index++)
            {
                if (!string.Equals(existing[index], parentPath[index], StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }

            if (same)
            {
                return existing;
            }
        }

        return parentPath.Add(node.Descriptor.Name);
    }

    /// <summary>
    /// Produces the diagnostic a non-fatal conflict deserves under the current policy.
    /// </summary>
    private Diagnostic Conflict(string message, string target)
        => _policy == ConflictPolicy.Fail
            ? Diagnostic.Error(DiagnosticCodes.CommandNameConflict, message, target)
            : Diagnostic.Warning(DiagnosticCodes.CommandNameConflict, message, target);

    private static Diagnostic Attribute(Diagnostic diagnostic, CommandContribution contribution)
        => diagnostic with { Message = $"{diagnostic.Message} (contributed by '{contribution.SourceId}')" };

    private static string At(Scope scope)
        => scope.Path.IsEmpty ? "at the top level" : $"under '{string.Join(' ', scope.Path)}'";

    private static string Describe(Node node) => string.Join(' ', node.Path);

    /// <summary>
    /// A place children can be attached: either the root of the tree or a command.
    /// </summary>
    /// <remarks>
    /// The child list and lookup table are materialized on first use; most commands in a wide
    /// catalog are leaves, and giving each of them an empty list and dictionary is pure overhead.
    /// </remarks>
    private sealed class Scope(ImmutableArray<string> path, int capacity = 0)
    {
        private List<Node>? _children;
        private Dictionary<string, Node>? _keys;

        /// <summary>Gets the declared route to this scope, used in diagnostics and for child routes.</summary>
        public ImmutableArray<string> Path { get; } = path;

        public bool HasChildren => _children is { Count: > 0 };

        public List<Node>? ChildrenOrNull => _children;

        public Dictionary<string, Node>? KeysOrNull => _keys;

        public List<Node> GetChildren() => _children ??= new List<Node>(capacity);

        public Dictionary<string, Node> GetKeys()
            => _keys ??= new Dictionary<string, Node>(capacity, StringComparer.Ordinal);

        public bool TryGetKey(string name, [NotNullWhen(true)] out Node? node)
        {
            if (_keys is not null && _keys.TryGetValue(name, out node))
            {
                return true;
            }

            var colon = name.LastIndexOf(':');

            if (colon > 0 && colon < name.Length - 1 && _children is not null)
            {
                var source = name.AsSpan(0, colon);
                var plain = name.AsSpan(colon + 1);

                foreach (var child in _children)
                {
                    if (child.SourceId.AsSpan().SequenceEqual(source)
                        && child.Descriptor.Name.AsSpan().SequenceEqual(plain))
                    {
                        node = child;
                        return true;
                    }
                }
            }

            node = null;
            return false;
        }
    }

    /// <summary>
    /// A command while the tree is still being assembled.
    /// </summary>
    /// <remarks>
    /// The mutable counterpart of <see cref="CatalogCommand"/>. It exists because shadowing is
    /// decided after a node is already in place, which an immutable node would make into a
    /// rebuild of everything beneath it.
    /// </remarks>
    private sealed class Node(
        CommandDescriptor descriptor,
        string sourceId,
        int priority,
        string invocationTarget,
        ImmutableArray<string> path)
    {
        private Scope? _scope;

        public CommandDescriptor Descriptor { get; } = descriptor;

        public string SourceId { get; } = sourceId;

        public int Priority { get; } = priority;

        public string InvocationTarget { get; } = invocationTarget;

        public ImmutableArray<string> Path { get; } = path;

        public Scope Scope => _scope ??= new Scope(Path, Descriptor.Subcommands.Length);

        public Scope? ScopeOrNull => _scope;

        public CatalogCommand? Frozen { get; set; }

        public bool IsShadowed { get; set; }

        public string QualifiedName => SourceId + ":" + Descriptor.Name;
    }
}
