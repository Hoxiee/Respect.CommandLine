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
    private const int MaxCommands = 10_000;

    private readonly ImmutableArray<Diagnostic>.Builder _diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
    private readonly Dictionary<CommandId, Node> _byId = [];
    private readonly Scope _root = new([]);
    private readonly ConflictPolicy _policy;
    private int _placed;
    private bool _reportedFull;

    private CatalogBuilder(ConflictPolicy policy, IReadOnlyList<Diagnostic> providerFailures)
    {
        _policy = policy;
        _diagnostics.AddRange(providerFailures);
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
    /// <returns>The catalog. Never <see langword="null"/>, and never partially built.</returns>
    internal static CommandCatalog Build(
        IReadOnlyList<CommandContribution> contributions,
        ConflictPolicy policy,
        long version,
        IReadOnlyList<Diagnostic> providerFailures)
        => new CatalogBuilder(policy, providerFailures).Run(contributions, version);

    private CommandCatalog Run(IReadOnlyList<CommandContribution> contributions, long version)
    {
        var pending = Accepted(contributions);

        // Mounting is resolved in rounds rather than one pass, because a contribution may mount
        // under a command that is itself mounted by a later contribution: a plugin adding
        // "build wasm" can be registered before the plugin that adds "build".
        while (pending.Count > 0)
        {
            var deferred = new List<CommandContribution>();

            foreach (var contribution in pending)
            {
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
                    deferred.Add(contribution);
                }
            }

            // A round that placed nothing will place nothing next time either: what is left is
            // waiting on a parent nobody contributes.
            if (deferred.Count == pending.Count)
            {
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
    private List<CommandContribution> Accepted(IReadOnlyList<CommandContribution> contributions)
    {
        var accepted = new List<CommandContribution>(contributions.Count);
        var slots = new Dictionary<CommandId, int>();

        foreach (var contribution in contributions)
        {
            if (contribution is null)
            {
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

                continue;
            }

            var validation = DescriptorValidator.Validate(contribution.Descriptor);

            // Warnings travel with the catalog rather than being dropped: a host that wants to
            // show plugin authors what is questionable about their descriptors has nowhere else
            // to read them, since a warning does not stop registration.
            foreach (var diagnostic in validation.Diagnostics)
            {
                _diagnostics.Add(Attribute(diagnostic, contribution));
            }

            if (!validation.IsValid)
            {
                continue;
            }

            var id = contribution.Descriptor.Id;

            if (slots.TryGetValue(id, out var slot))
            {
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
                        Message = $"Command '{id}' contributed by '{accepted[slot].SourceId}' was " +
                            $"replaced by '{contribution.SourceId}'.",
                        Target = id.Value,
                    });

                    accepted[slot] = contribution;
                }
                else
                {
                    _diagnostics.Add(Diagnostic.Error(
                        DiagnosticCodes.DuplicateCommandId,
                        $"Command '{id}' is contributed twice, by '{accepted[slot].SourceId}' and " +
                        $"'{contribution.SourceId}'. Set Replace to override deliberately; the second was dropped.",
                        id.Value));
                }

                continue;
            }

            slots[id] = accepted.Count;
            accepted.Add(contribution);
        }

        return accepted;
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
            if (segment is null || !scope.Keys.TryGetValue(segment, out var parent))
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

        var node = new Node(descriptor, sourceId, priority, invocationTarget, scope.Path.Add(descriptor.Name));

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

    /// <summary>
    /// Adds a node to a scope, resolving every token it wants to answer to.
    /// </summary>
    /// <returns><see langword="false"/> if the node was dropped instead of placed.</returns>
    private bool Attach(Scope scope, Node node)
    {
        var name = node.Descriptor.Name;
        var qualified = node.QualifiedName;

        // Two commands from one source with one name at one path is a mistake in a single
        // plugin, not a conflict between plugins, and no policy makes it meaningful: the
        // qualified form that would rescue a loser is already taken by the winner.
        if (scope.Keys.TryGetValue(qualified, out var twin))
        {
            _diagnostics.Add(Diagnostic.Error(
                DiagnosticCodes.CommandNameConflict,
                $"'{node.SourceId}' contributes two commands named '{name}' {At(scope)}: " +
                $"'{twin.Descriptor.Id}' and '{node.Descriptor.Id}'. The second was dropped.",
                name));

            return false;
        }

        if (scope.Keys.TryGetValue(name, out var holder))
        {
            if (!ResolveNameConflict(scope, node, holder))
            {
                return false;
            }
        }
        else
        {
            scope.Keys[name] = node;
        }

        // Registered unconditionally, not only when a command is shadowed. It means the qualified
        // form of any command is always accepted, so a script that spells one out keeps working
        // when the conflict that made it necessary is resolved — and it guarantees that a command
        // shadowed later still has a way to be reached.
        scope.Keys[qualified] = node;

        foreach (var alias in node.Descriptor.Aliases)
        {
            if (!scope.Keys.TryGetValue(alias, out var aliasHolder))
            {
                scope.Keys[alias] = node;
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

        scope.Children.Add(node);
        return true;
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
                    scope.Keys[name] = candidate;
                }

                loser.IsShadowed = true;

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
        var frozen = new Dictionary<Node, CatalogCommand>();
        var (roots, rootsByName) = FreezeScope(_root, [], frozen);

        var byId = ImmutableDictionary.CreateBuilder<CommandId, CatalogCommand>();

        foreach (var (id, node) in _byId)
        {
            byId.Add(id, frozen[node]);
        }

        return new CommandCatalog(version, roots, rootsByName, byId.ToImmutable(), _diagnostics.ToImmutable());
    }

    private static (ImmutableArray<CatalogCommand> Children, ImmutableDictionary<string, CatalogCommand> ByName) FreezeScope(
        Scope scope,
        ImmutableArray<string> path,
        Dictionary<Node, CatalogCommand> frozen)
    {
        var children = ImmutableArray.CreateBuilder<CatalogCommand>(scope.Children.Count);

        foreach (var child in scope.Children)
        {
            var command = FreezeNode(child, path, frozen);
            frozen[child] = command;
            children.Add(command);
        }

        var byName = ImmutableDictionary.CreateBuilder<string, CatalogCommand>(StringComparer.Ordinal);

        foreach (var (key, target) in scope.Keys)
        {
            byName.Add(key, frozen[target]);
        }

        return (children.ToImmutable(), byName.ToImmutable());
    }

    private static CatalogCommand FreezeNode(
        Node node,
        ImmutableArray<string> parentPath,
        Dictionary<Node, CatalogCommand> frozen)
    {
        // The route is built here rather than while placing, because shadowing is not settled until
        // every contribution has been seen: a command placed first can lose its name to one
        // registered later, and the route it is reached by changes with it — as does the route of
        // everything underneath it, which is why the resolved path is threaded down rather than
        // patched afterwards.
        var path = parentPath.Add(node.IsShadowed ? node.QualifiedName : node.Descriptor.Name);
        var (children, byName) = FreezeScope(node.Scope, path, frozen);

        return new CatalogCommand(
            node.Descriptor,
            path,
            node.SourceId,
            node.Priority,
            node.InvocationTarget,
            node.IsShadowed,
            children,
            byName);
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

    private static string Describe(Node node) => string.Join(' ', node.Scope.Path);

    /// <summary>
    /// A place children can be attached: either the root of the tree or a command.
    /// </summary>
    private sealed class Scope(ImmutableArray<string> path)
    {
        /// <summary>Gets the declared route to this scope, used in diagnostics and for child routes.</summary>
        public ImmutableArray<string> Path { get; } = path;

        /// <summary>Gets the children, in the order they were placed.</summary>
        public List<Node> Children { get; } = [];

        /// <summary>
        /// Gets every token that resolves to a child: names, aliases, and qualified names.
        /// </summary>
        /// <remarks>
        /// Several keys map to one child, and a child that lost its name keeps the others. Only
        /// children present in <see cref="Children"/> are ever targets.
        /// </remarks>
        public Dictionary<string, Node> Keys { get; } = new(StringComparer.Ordinal);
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
        public CommandDescriptor Descriptor { get; } = descriptor;

        public string SourceId { get; } = sourceId;

        public int Priority { get; } = priority;

        public string InvocationTarget { get; } = invocationTarget;

        public Scope Scope { get; } = new(path);

        public bool IsShadowed { get; set; }

        public string QualifiedName => SourceId + ":" + Descriptor.Name;
    }
}
