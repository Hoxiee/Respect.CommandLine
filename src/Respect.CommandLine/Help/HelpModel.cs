using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Respect.CommandLine;

/// <summary>
/// How a help section's body is arranged.
/// </summary>
/// <remarks>
/// A renderer needs this much and no more: the model decides what a section says, the kind says
/// what shape it has, and how many columns that becomes is the renderer's business.
/// </remarks>
public enum HelpSectionKind
{
    /// <summary>Prose, reflowed to the available width.</summary>
    Prose = 0,

    /// <summary>Invocation forms, one per line, wrapped with a hanging indent and never joined.</summary>
    Synopsis = 1,

    /// <summary>Term-and-description pairs, aligned in two columns.</summary>
    Definitions = 2,
}

/// <summary>
/// A stable identity for a help section, independent of its heading text.
/// </summary>
/// <remarks>
/// <para>
/// The heading (<c>"EXIT STATUS"</c>) is prose a locale could translate; the identity is what a
/// caller keys off when it wants to hide a section or style it. Kept apart from
/// <see cref="HelpSectionKind"/> because kind is <i>shape</i> — <c>COMMANDS</c> and
/// <c>OPTIONS</c> are both <see cref="HelpSectionKind.Definitions"/> — while this is <i>which</i>
/// section it is.
/// </para>
/// <para>
/// The ordering matches the section order in <c>docs/help-output.md</c>. <see cref="Custom"/> is
/// the identity of any section a caller builds by hand, so hiding by identity never silently
/// matches a section the caller did not name.
/// </para>
/// </remarks>
public enum HelpSectionId
{
    /// <summary>A section the model does not itself produce.</summary>
    Custom = 0,

    /// <summary><c>USAGE</c>.</summary>
    Usage = 2,

    /// <summary><c>DESCRIPTION</c>.</summary>
    Description = 3,

    /// <summary><c>COMMANDS</c>.</summary>
    Commands = 4,

    /// <summary><c>ARGUMENTS</c>.</summary>
    Arguments = 5,

    /// <summary><c>OPTIONS</c>.</summary>
    Options = 6,

    /// <summary><c>GLOBAL OPTIONS</c>.</summary>
    GlobalOptions = 7,

    /// <summary><c>ENVIRONMENT</c>.</summary>
    Environment = 8,

    /// <summary><c>EXAMPLES</c>.</summary>
    Examples = 9,

    /// <summary><c>EXIT STATUS</c>.</summary>
    ExitStatus = 10,

    /// <summary><c>SEE ALSO</c>.</summary>
    SeeAlso = 11,

    /// <summary><c>INHERITED OPTIONS</c>.</summary>
    InheritedOptions = 12,
}

/// <summary>
/// One term in a help section and what is said about it.
/// </summary>
public sealed record HelpEntry
{
    private readonly ImmutableArray<string> _annotations = [];

    /// <summary>
    /// Gets the term being described: <c>--output=FILE</c>, <c>FILE</c>, <c>COLUMNS</c>, <c>2</c>.
    /// </summary>
    public required string Term { get; init; }

    /// <summary>
    /// Gets the short form that shares this term's meaning — <c>-o</c> — or <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// Kept apart from <see cref="Term"/> so a renderer can align long forms under short ones
    /// without parsing a string to find out whether a short form was there.
    /// </remarks>
    public string? ShortForm { get; init; }

    /// <summary>Gets the one-line description, if the descriptor supplied one.</summary>
    public string? Summary { get; init; }

    /// <summary>
    /// Gets the facts that belong to this term but not to its prose — <c>required</c>,
    /// <c>default: -</c>, <c>env: OUTPUT</c> — in the fixed order described in
    /// <c>docs/help-output.md</c>.
    /// </summary>
    /// <remarks>
    /// Written without brackets: bracketing is punctuation, and punctuation is layout.
    /// </remarks>
    public ImmutableArray<string> Annotations
    {
        get => _annotations;
        init => _annotations = value.IsDefault ? [] : value;
    }
}

/// <summary>
/// One section of a command's help.
/// </summary>
public sealed record HelpSection
{
    private readonly ImmutableArray<string> _paragraphs = [];
    private readonly ImmutableArray<HelpEntry> _entries = [];

    /// <summary>Gets the heading, upper-cased as man(1) writes it.</summary>
    public required string Heading { get; init; }

    /// <summary>Gets the stable identity of this section, for hiding or styling it by role.</summary>
    /// <remarks>
    /// Defaults to <see cref="HelpSectionId.Custom"/>: a section built without saying which one it
    /// is answers to no built-in identity, so a caller's hide-list cannot match it by accident.
    /// </remarks>
    public HelpSectionId Id { get; init; } = HelpSectionId.Custom;

    /// <summary>Gets the arrangement of the body.</summary>
    public HelpSectionKind Kind { get; init; } = HelpSectionKind.Prose;

    /// <summary>Gets the paragraphs, for a <see cref="HelpSectionKind.Prose"/> or synopsis section.</summary>
    public ImmutableArray<string> Paragraphs
    {
        get => _paragraphs;
        init => _paragraphs = value.IsDefault ? [] : value;
    }

    /// <summary>Gets the entries, for a <see cref="HelpSectionKind.Definitions"/> section.</summary>
    public ImmutableArray<HelpEntry> Entries
    {
        get => _entries;
        init => _entries = value.IsDefault ? [] : value;
    }
}

/// <summary>
/// A command that lost a name collision, and the name it answers to instead.
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="CommandDescriptor"/> cannot express this, and that is the whole reason this type
/// exists: two subcommands with the same name cannot both sit in <c>Subcommands</c>, and the
/// qualified form is not a legal command name. So the loser of a collision is dispatchable —
/// <see cref="CommandRegistry"/> keeps it, and typing <c>source:name</c> reaches it — while being
/// absent from the descriptor projection that help and <c>--help --json</c> are built from.
/// </para>
/// <para>
/// Carrying it beside the descriptor rather than inside it keeps the model honest and still lets
/// both renderings list every command a user can actually invoke. A palette built from
/// <c>--help --json</c> that omitted these would offer strictly less than the command line
/// accepts, which is the one thing the shared model exists to prevent.
/// </para>
/// </remarks>
public sealed record ShadowedCommand
{
    private readonly ImmutableArray<string> _path = [];

    /// <summary>
    /// Gets the name this command answers to — <c>glow:scan</c>.
    /// </summary>
    /// <remarks>
    /// The <see cref="CommandContribution.SourceId"/> of whoever contributed it, then a colon,
    /// then the name it asked for. What a user types, and what the router matches.
    /// </remarks>
    public string QualifiedName => SourceId + ":" + Command.Name;

    /// <summary>
    /// Gets the path from the documented command down to this one's parent, exclusive of both.
    /// </summary>
    /// <remarks>
    /// Empty when this is a direct child of the documented command, which is also the only case
    /// the <c>COMMANDS</c> section of human help lists — for the same reason it lists only direct
    /// children generally. Relative rather than absolute so that it composes with the path the
    /// caller was invoked by: the full invocation is the document's path, then this, then
    /// <see cref="QualifiedName"/>.
    /// </remarks>
    public ImmutableArray<string> Path
    {
        get => _path;
        init => _path = value.IsDefault ? [] : value;
    }

    /// <summary>
    /// Gets the identifier of the shadowed command.
    /// </summary>
    public CommandId Id => Command.Id;

    /// <summary>
    /// Gets the source that contributed it.
    /// </summary>
    public required string SourceId { get; init; }

    /// <summary>
    /// Gets the shadowed command itself, with its own subtree inlined.
    /// </summary>
    /// <remarks>
    /// Its children collide with nothing: the collision was at this command's own level, so the
    /// subtree below it projects into a descriptor unchanged. A collision <i>among</i> those
    /// children, if a second source mounted one, comes back as its own entry in the same list.
    /// </remarks>
    public required CommandDescriptor Command { get; init; }

    /// <summary>
    /// Finds every shadowed command in a catalog, for the help of its root.
    /// </summary>
    /// <param name="catalog">The catalog.</param>
    /// <returns>One entry per shadowed command, in tree order. Empty when nothing collided.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="catalog"/> is <see langword="null"/>.</exception>
    public static ImmutableArray<ShadowedCommand> Within(CommandCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        return catalog.HasShadowed ? Collect(catalog.EnumerateAll(), depth: 0) : [];
    }

    /// <summary>
    /// Finds every shadowed command below one command, for that command's help.
    /// </summary>
    /// <param name="command">The command whose subtree to search.</param>
    /// <returns>
    /// One entry per shadowed descendant, in tree order, each path relative to
    /// <paramref name="command"/>. Empty when nothing collided.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is <see langword="null"/>.</exception>
    public static ImmutableArray<ShadowedCommand> Within(CatalogCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        return !command.IsShadowed && !command.HasChildren
            ? []
            : Collect(command.EnumerateSelfAndDescendants(), depth: command.Path.Length);
    }

    /// <summary>
    /// Picks the shadowed commands out of a pre-order walk, with paths relative to its root.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The route to each one is already settled: <see cref="CatalogCommand.Path"/> carries the
    /// qualified segment wherever shadowing made one necessary, decided once by the catalog
    /// builder while it had the whole contribution set in hand. Reading it here rather than
    /// re-deriving it from the same rule is what keeps this list agreeing with the router about
    /// what a user can type — including for a collision nested inside a shadowed command, whose
    /// path runs through <c>glow:scan</c> rather than through the <c>scan</c> that won.
    /// </para>
    /// <para>
    /// Dropping <paramref name="depth"/> leading segments makes an absolute route relative to the
    /// documented command; dropping the last leaves the route to the parent.
    /// </para>
    /// </remarks>
    private static ImmutableArray<ShadowedCommand> Collect(IEnumerable<CatalogCommand> walk, int depth)
    {
        // Left null until something collides, which is the common case: help that lists no
        // shadowed commands should not pay for a builder to say so.
        ImmutableArray<ShadowedCommand>.Builder? found = null;

        foreach (var command in walk)
        {
            // A subtree walk leads with the subtree's own root, whose path is exactly the prefix
            // being trimmed. That one is the document, not an entry inside it.
            if (!command.IsShadowed || command.Path.Length <= depth)
            {
                continue;
            }

            found ??= ImmutableArray.CreateBuilder<ShadowedCommand>();

            found.Add(new ShadowedCommand
            {
                Path = command.Path[depth..^1],
                SourceId = command.SourceId,
                Command = command.ToDescriptor(),
            });
        }

        return found?.ToImmutable() ?? [];
    }
}

/// <summary>
/// What to build help for.
/// </summary>
/// <remarks>
/// A record rather than a parameter list because help will grow inputs — a locale, a verbosity,
/// a hint about the terminal — and adding an <see langword="init"/> member is not a breaking
/// change while adding a parameter is.
/// </remarks>
public sealed record HelpRequest
{
    private readonly ImmutableArray<string> _invocationPath = [];
    private readonly ImmutableArray<ShadowedCommand> _shadowed = [];

    /// <summary>
    /// Gets the resolved syntax of the command being documented.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately a <see cref="CommandSyntax"/> and not a descriptor: it already knows which
    /// global options survived shadowing, and help must document what the parser will accept
    /// rather than a second opinion about it.
    /// </para>
    /// <para>
    /// For a command that lives in a catalog, pass
    /// <c>CommandSyntax.Create(catalogCommand.ToDescriptor(), parserOptions)</c>. The projection
    /// is what puts subcommands mounted by other plugins into <c>Subcommands</c>, so they are
    /// listed for a person exactly when they are listed for a machine.
    /// </para>
    /// </remarks>
    public required CommandSyntax Syntax { get; init; }

    /// <summary>
    /// Gets the words a user types to reach this command, program name first —
    /// <c>["respect", "build"]</c>.
    /// </summary>
    /// <remarks>
    /// Supplied rather than derived: the program's own name is not in the catalog, and on a
    /// system where the binary has been renamed or symlinked the help should say what the user
    /// actually typed.
    /// </remarks>
    public ImmutableArray<string> InvocationPath
    {
        get => _invocationPath;
        init => _invocationPath = value.IsDefault ? [] : value;
    }

    /// <summary>
    /// Gets a value indicating whether hidden options and hidden subcommands are documented.
    /// </summary>
    /// <remarks>
    /// For a host building its own reference documentation, where "hidden" means "not in the
    /// terse listing" rather than "secret".
    /// </remarks>
    public bool IncludeHidden { get; init; }

    /// <summary>
    /// Gets the commands inside the documented subtree that a name collision made unnameable,
    /// and the qualified names they answer to.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Supplied rather than derived, because <see cref="Syntax"/> is descriptors and a descriptor
    /// cannot represent one — see <see cref="ShadowedCommand"/>. A caller holding a
    /// <see cref="CommandCatalog"/> fills this from <see cref="CommandCatalog.EnumerateAll"/>;
    /// one holding only descriptors has nothing to fill it with and nothing to lose, since
    /// descriptors cannot collide in the first place.
    /// </para>
    /// <para>
    /// Empty is the ordinary case: it takes two sources claiming one name to populate this.
    /// </para>
    /// </remarks>
    public ImmutableArray<ShadowedCommand> Shadowed
    {
        get => _shadowed;
        init => _shadowed = value.IsDefault ? [] : value;
    }
}

/// <summary>
/// A command's help, as data.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="For(HelpRequest)"/> is a pure function of its request: no terminal probing, no
/// environment, no clock, no width. That is what makes help snapshot-testable, and it is also
/// what lets a graphical shell build a command palette from the same projection a terminal
/// renders.
/// </para>
/// <para>
/// The section set, the synopsis rules, the metavariable table and the annotation order are
/// specified in <c>docs/help-output.md</c>. A renderer implements that document; it does not
/// get to reopen it.
/// </para>
/// </remarks>
public sealed record HelpModel
{
    private const int MaxInlinedValues = 4;
    private const int MaxInlinedValueWidth = 20;
    private const int MaxRepeatedOperands = 3;

    private readonly ImmutableArray<string> _path = [];
    private readonly ImmutableArray<HelpSection> _sections = [];

    /// <summary>Gets the full invocation name, as a user would type it: <c>respect build</c>.</summary>
    public required string InvocationName { get; init; }

    /// <summary>Gets the invocation path this help was built for.</summary>
    public ImmutableArray<string> Path
    {
        get => _path;
        init => _path = value.IsDefault ? [] : value;
    }

    /// <summary>Gets the command's one-line summary, if it has one.</summary>
    public string? Summary { get; init; }

    /// <summary>Gets the sections, in the order they are to be rendered.</summary>
    /// <remarks>An empty section is not present at all: there is no heading without a body.</remarks>
    public ImmutableArray<HelpSection> Sections
    {
        get => _sections;
        init => _sections = value.IsDefault ? [] : value;
    }

    /// <summary>
    /// Projects a command into its help.
    /// </summary>
    /// <param name="request">What to document.</param>
    /// <returns>The help model.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    public static HelpModel For(HelpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var command = request.Syntax.Command;
        var name = InvocationNameFor(request);

        var sections = ImmutableArray.CreateBuilder<HelpSection>(11);

        sections.Add(Usage(name, request));
        AddIfAny(sections, Prose("DESCRIPTION", HelpSectionId.Description, Description(command)));
        AddIfAny(sections, Definitions("COMMANDS", HelpSectionId.Commands, Subcommands(request)));
        AddIfAny(sections, Definitions("ARGUMENTS", HelpSectionId.Arguments, Arguments(command)));
        AddIfAny(sections, Definitions("OPTIONS", HelpSectionId.Options, Options(command.Options, request.IncludeHidden, request.Syntax)));
        AddIfAny(sections, Definitions(
            "INHERITED OPTIONS", HelpSectionId.InheritedOptions, Options(request.Syntax.InheritedOptions, request.IncludeHidden, request.Syntax)));
        AddIfAny(sections, Definitions(
            "GLOBAL OPTIONS", HelpSectionId.GlobalOptions, Options(request.Syntax.GlobalOptions, request.IncludeHidden, request.Syntax)));
        AddIfAny(sections, Definitions("ENVIRONMENT", HelpSectionId.Environment, Environment(request)));
        AddIfAny(sections, Definitions("EXAMPLES", HelpSectionId.Examples, Examples(command)));
        sections.Add(Definitions("EXIT STATUS", HelpSectionId.ExitStatus, ExitStatus()));
        AddIfAny(sections, Prose("SEE ALSO", HelpSectionId.SeeAlso, SeeAlso(command)));

        return new HelpModel
        {
            InvocationName = name,
            Path = request.InvocationPath,
            Summary = command.Summary,
            Sections = sections.ToImmutable(),
        };
    }

    /// <summary>
    /// Builds only the synopsis needed for a usage error, without walking the command tree for a
    /// full help listing nobody asked for.
    /// </summary>
    internal static HelpModel ForUsage(HelpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var command = request.Syntax.Command;
        var name = InvocationNameFor(request);

        return new HelpModel
        {
            InvocationName = name,
            Path = request.InvocationPath,
            Summary = command.Summary,
            Sections = [Usage(name, request)],
        };
    }

    private static string InvocationNameFor(HelpRequest request)
        => request.InvocationPath.IsEmpty
            ? request.Syntax.Command.Name
            : string.Join(' ', request.InvocationPath);

    // ---- Sections ------------------------------------------------------------------------

    private static ImmutableArray<string> Description(CommandDescriptor command)
    {
        var paragraphs = ImmutableArray.CreateBuilder<string>();

        // First, and unmissable: a reader who stops after one paragraph has still been told.
        if (command.Visibility == CommandVisibility.Deprecated)
        {
            paragraphs.Add("Deprecated: " + (command.DeprecationMessage is { Length: > 0 } why
                ? why
                : "this command may be removed in a future release."));
        }

        var body = command.Description ?? command.Summary;

        if (body is { Length: > 0 })
        {
            foreach (var paragraph in body.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.None))
            {
                var trimmed = paragraph.Trim();

                if (trimmed.Length > 0)
                {
                    paragraphs.Add(trimmed);
                }
            }
        }

        return paragraphs.ToImmutable();
    }

    private static HelpSection Usage(string name, HelpRequest request)
    {
        var command = request.Syntax.Command;
        var line = new StringBuilder(name);
        var hasOptional = false;

        foreach (var option in request.Syntax.Options)
        {
            if (option is null || !IsVisible(option, request.IncludeHidden))
            {
                continue;
            }

            hasOptional |= !option.Required;
        }

        // Optional options collapse to one token. A command inherits an unbounded set of globals
        // from whichever host loaded it, so enumerating them would make every usage line a wall of
        // brackets that reshapes itself when an unrelated plugin loads. What the line owes a reader
        // is the shape of a valid invocation, and that shape is the required options and the
        // operands. See docs/help-output.md for the deviation from XBD 12.1 this records.
        if (hasOptional)
        {
            line.Append(" [OPTIONS]");
        }

        foreach (var option in request.Syntax.Options)
        {
            if (option is not null && option.Required && IsVisible(option, request.IncludeHidden))
            {
                line.Append(' ').Append(SynopsisOption(option));
            }
        }

        foreach (var argument in command.Arguments)
        {
            if (argument is not null)
            {
                line.Append(' ').Append(SynopsisArgument(argument));
            }
        }

        // A group takes a subcommand, never operands (the validator forbids both), so the whole
        // usage is one line: the required options this level owns, then the placeholder for the
        // command that follows.
        foreach (var child in command.Subcommands)
        {
            if (child is not null && IsVisible(child, request.IncludeHidden))
            {
                line.Append(" <COMMAND>");
                break;
            }
        }

        return new HelpSection
        {
            Heading = "USAGE",
            Id = HelpSectionId.Usage,
            Kind = HelpSectionKind.Synopsis,
            Paragraphs = [line.ToString()],
        };
    }

    private static ImmutableArray<HelpEntry> Subcommands(HelpRequest request)
    {
        var command = request.Syntax.Command;

        if (command.Subcommands.IsEmpty && request.Shadowed.IsEmpty)
        {
            return [];
        }

        var entries = ImmutableArray.CreateBuilder<HelpEntry>(
            command.Subcommands.Length + request.Shadowed.Length);

        var children = Ordered(command.Subcommands);

        foreach (var child in children)
        {
            if (child is null || !IsVisible(child, request.IncludeHidden))
            {
                continue;
            }

            ImmutableArray<string>.Builder? annotations = null;
            Alias(ref annotations, child.Aliases, string.Empty);
            Lifecycle(ref annotations, child);
            GroupAnnotation(ref annotations, child);

            entries.Add(new HelpEntry
            {
                Term = child.Name,
                Summary = child.Summary,
                Annotations = annotations is null ? [] : annotations.ToImmutable(),
            });
        }

        // Shadowed children last, under the qualified name that reaches them. Leaving them out
        // would put this list at odds with the parser about what can be invoked, which is the
        // disagreement a single shared model exists to rule out. Their aliases are omitted: a
        // collision is between names, and nothing here knows which aliases survived it.
        foreach (var shadowed in request.Shadowed)
        {
            // Direct children only, matching what this section lists for unshadowed commands.
            if (shadowed is null || !shadowed.Path.IsEmpty)
            {
                continue;
            }

            if (!IsVisible(shadowed.Command, request.IncludeHidden))
            {
                continue;
            }

            ImmutableArray<string>.Builder? annotations = null;
            Lifecycle(ref annotations, shadowed.Command);
            GroupAnnotation(ref annotations, shadowed.Command);
            (annotations ??= ImmutableArray.CreateBuilder<string>(3)).Add("shadowed");

            entries.Add(new HelpEntry
            {
                Term = shadowed.QualifiedName,
                Summary = shadowed.Command.Summary,
                Annotations = annotations.ToImmutable(),
            });
        }

        return entries.ToImmutable();
    }

    private static void Lifecycle(ref ImmutableArray<string>.Builder? annotations, CommandDescriptor command)
    {
        if (command.Since is { Length: > 0 } since)
        {
            (annotations ??= ImmutableArray.CreateBuilder<string>(5)).Add("since: " + since);
        }

        if (command.Visibility == CommandVisibility.Deprecated)
        {
            (annotations ??= ImmutableArray.CreateBuilder<string>(5)).Add("deprecated");
        }

        if (command.Execution == CommandExecutionMode.ReadOnly)
        {
            (annotations ??= ImmutableArray.CreateBuilder<string>(5)).Add("read-only");
        }

        if (command.Effects != CommandEffect.None)
        {
            (annotations ??= ImmutableArray.CreateBuilder<string>(5)).Add("effects: " + FormatEffects(command.Effects));
        }

        if (command.PayloadType is { Length: > 0 } payload)
        {
            (annotations ??= ImmutableArray.CreateBuilder<string>(5)).Add("payload: " + payload);
        }
    }

    private static void GroupAnnotation(ref ImmutableArray<string>.Builder? annotations, CommandDescriptor command)
    {
        if (command.Group is { Length: > 0 } group)
        {
            (annotations ??= ImmutableArray.CreateBuilder<string>(5)).Add("group: " + group);
        }
    }

    private static ImmutableArray<CommandDescriptor> Ordered(ImmutableArray<CommandDescriptor> commands)
    {
        var ordered = false;

        foreach (var command in commands)
        {
            if (command is not null && (command.Order != 0 || command.Group is { Length: > 0 }))
            {
                ordered = true;
                break;
            }
        }

        if (!ordered)
        {
            return commands;
        }

        var list = new List<(CommandDescriptor Command, int Index)>(commands.Length);

        for (var index = 0; index < commands.Length; index++)
        {
            if (commands[index] is { } command)
            {
                list.Add((command, index));
            }
        }

        list.Sort(static (left, right) =>
        {
            var group = string.CompareOrdinal(left.Command.Group ?? string.Empty, right.Command.Group ?? string.Empty);

            if (group != 0)
            {
                return group;
            }

            var order = left.Command.Order.CompareTo(right.Command.Order);
            return order != 0 ? order : left.Index.CompareTo(right.Index);
        });

        return [.. list.Select(item => item.Command)];
    }

    internal static string FormatEffects(CommandEffect effects)
    {
        if (effects == CommandEffect.None)
        {
            return "none";
        }

        var names = new List<string>(5);

        if ((effects & CommandEffect.Network) != 0)
        {
            names.Add("network");
        }

        if ((effects & CommandEffect.Process) != 0)
        {
            names.Add("process");
        }

        if ((effects & CommandEffect.FileRead) != 0)
        {
            names.Add("file-read");
        }

        if ((effects & CommandEffect.FileWrite) != 0)
        {
            names.Add("file-write");
        }

        if ((effects & CommandEffect.FileDelete) != 0)
        {
            names.Add("file-delete");
        }

        return string.Join(", ", names);
    }

    private static ImmutableArray<HelpEntry> Arguments(CommandDescriptor command)
    {
        if (command.Arguments.IsEmpty)
        {
            return [];
        }

        var entries = ImmutableArray.CreateBuilder<HelpEntry>(command.Arguments.Length);

        foreach (var argument in command.Arguments)
        {
            if (argument is null)
            {
                continue;
            }

            ImmutableArray<string>.Builder? annotations = null;

            // An operand's requiredness is notation in the synopsis and a word here; nothing in
            // the model marks it, because arity already says it.
            if (argument.Arity.MinValues == 0)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(5)).Add("optional");
            }

            if (argument.Arity.MaxValues > 1)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(5)).Add("repeatable");
            }

            if (!argument.AllowedValues.IsEmpty)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(5))
                    .Add("values: " + string.Join('|', argument.AllowedValues));
            }

            if (argument.DefaultValue is { Length: > 0 } @default)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(7))
                    .Add("default: " + (argument.Secret ? Redaction.Marker : @default));
            }

            if (argument.Since is { Length: > 0 } since)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(7)).Add("since: " + since);
            }

            if (argument.Secret)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(7)).Add("secret");
            }

            if (argument.Effects != CommandEffect.None)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(7))
                    .Add("effects: " + FormatEffects(argument.Effects));
            }

            entries.Add(new HelpEntry
            {
                Term = ArgumentMetavar(argument),
                Summary = argument.Summary,
                Annotations = annotations is null ? [] : annotations.ToImmutable(),
            });
        }

        return entries.ToImmutable();
    }

    private static ImmutableArray<HelpEntry> Options(
        ImmutableArray<OptionDescriptor> options,
        bool includeHidden,
        CommandSyntax syntax)
    {
        if (options.IsEmpty)
        {
            return [];
        }

        var entries = ImmutableArray.CreateBuilder<HelpEntry>(options.Length);

        foreach (var option in options)
        {
            if (option is null || !IsVisible(option, includeHidden))
            {
                continue;
            }

            ImmutableArray<string>.Builder? annotations = null;

            if (option.Required)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(7)).Add("required");
            }

            // In the synopsis repetition is an ellipsis outside the group; in a tag it would
            // compete with the metavariable's own ellipsis, so it becomes a word instead.
            if (option.Repeatable)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(7)).Add("repeatable");
            }

            if (option.Recursive)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(7)).Add("recursive");
            }

            Alias(ref annotations, option.Aliases, "--");

            // Suppressed when the values are already the metavariable: the same fact twice on
            // one line reads as two facts.
            if (!option.AllowedValues.IsEmpty && !ValuesAreInlined(option))
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(7))
                    .Add("values: " + string.Join('|', option.AllowedValues));
            }

            if (option.DefaultValue is { Length: > 0 } @default)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(9))
                    .Add("default: " + (option.Secret ? Redaction.Marker : @default));
            }

            if (option.EnvironmentVariable is { Length: > 0 } variable)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(9)).Add("env: " + variable);
            }

            if (option.Secret)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(9)).Add("secret");
            }

            if (option.Effects != CommandEffect.None)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(9))
                    .Add("effects: " + FormatEffects(option.Effects));
            }

            if (option.Since is { Length: > 0 } since)
            {
                (annotations ??= ImmutableArray.CreateBuilder<string>(9)).Add("since: " + since);
            }

            entries.Add(new HelpEntry
            {
                Term = OptionTerm(option, syntax),

                // A short form belongs in the table only if the parser actually resolves it to
                // this declaration. A host's earlier `-h` or a command-local generated negation
                // can own the spelling while the global that lost it is still in the effective
                // set; printing it would teach the user a spelling that runs something else.
                ShortForm = option.Short is { } shortName
                    && ReferenceEquals(syntax.ResolveShort(shortName), option)
                    ? "-" + shortName.ToString(CultureInfo.InvariantCulture)
                    : null,
                Summary = option.Summary,
                Annotations = annotations is null ? [] : annotations.ToImmutable(),
            });
        }

        return entries.ToImmutable();
    }

    private static ImmutableArray<HelpEntry> Environment(HelpRequest request)
    {
        ImmutableArray<HelpEntry>.Builder? entries = null;

        // Derived from the model rather than written by hand, so it cannot drift from what the
        // binder actually reads.
        foreach (var option in request.Syntax.Options)
        {
            if (option is not null && IsVisible(option, request.IncludeHidden) &&
                option.EnvironmentVariable is { Length: > 0 } variable)
            {
                (entries ??= ImmutableArray.CreateBuilder<HelpEntry>()).Add(new HelpEntry
                {
                    Term = variable,
                    Summary = "Supplies --" + option.Name + " when it is not given on the command line.",
                });
            }
        }

        return entries is null ? [] : entries.ToImmutable();
    }

    private static ImmutableArray<HelpEntry> Examples(CommandDescriptor command)
    {
        if (command.Examples.IsEmpty)
        {
            return [];
        }

        var entries = ImmutableArray.CreateBuilder<HelpEntry>(command.Examples.Length);

        foreach (var example in command.Examples)
        {
            if (example is not null)
            {
                entries.Add(new HelpEntry { Term = example.CommandLine ?? string.Empty, Summary = example.Description });
            }
        }

        return entries.ToImmutable();
    }

    private static readonly ImmutableArray<HelpEntry> ExitStatusEntries =
    [
        // Identical for every command, on purpose: someone writing a script must not have to
        // check what a given command means by 2.
        Status(ExitCodes.Success, "The command succeeded."),
        Status(ExitCodes.Failure, "The command ran and reported a failure."),
        Status(ExitCodes.UsageError, "The command line was not understood; nothing ran."),
        Status(ExitCodes.Cancelled, "Interrupted before finishing."),
    ];

    private static ImmutableArray<HelpEntry> ExitStatus() => ExitStatusEntries;

    private static ImmutableArray<string> SeeAlso(CommandDescriptor command)
    {
        // The model has no field for this. Metadata is the documented extension point, and using
        // it here is the demonstration that additions of this kind stay serializable.
        if (!command.Metadata.TryGetValue("seeAlso", out var related) || string.IsNullOrWhiteSpace(related))
        {
            return [];
        }

        var names = ImmutableArray.CreateBuilder<string>();

        foreach (var name in related.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            names.Add(name);
        }

        return names.Count == 0 ? [] : [string.Join(", ", names)];
    }

    // ---- Terms ---------------------------------------------------------------------------

    private static string OptionTerm(OptionDescriptor option, CommandSyntax syntax)
    {
        var negated = option.SupportsNegation
            ? syntax.ResolveLong(option.GetNegatedName(), allowAbbreviation: false)
            : default;
        var hasNegation = option.SupportsNegation
            && ReferenceEquals(negated.Option, option)
            && negated.Negated;
        var name = hasNegation ? "--[no-]" + option.Name : "--" + option.Name;

        return name + ValueSuffix(option, attached: true);
    }

    private static string SynopsisOption(OptionDescriptor option)
    {
        // The short form is preferred here and the long form in OPTIONS: a usage line is read for
        // shape and the short form is the shape people type.
        var core = option.Short is { } shortName
            ? "-" + shortName.ToString(CultureInfo.InvariantCulture) + ValueSuffix(option, attached: false, angled: true)
            : "--" + option.Name + ValueSuffix(option, attached: true, angled: true);

        if (option.Required)
        {
            return option.Repeatable ? core + "..." : core;
        }

        return option.Repeatable ? "[" + core + "]..." : "[" + core + "]";
    }

    private static string ValueSuffix(OptionDescriptor option, bool attached, bool angled = false)
    {
        var arity = option.Arity;

        if (arity.MaxValues == 0)
        {
            return string.Empty;
        }

        // In a usage line every value placeholder is angle-bracketed — <FILE>, <always|auto|never>
        // — to read as "put something here"; the OPTIONS section keeps the bare metavar.
        var metavar = OptionMetavar(option);

        if (angled)
        {
            metavar = "<" + metavar + ">";
        }

        var ellipsis = arity.MaxValues > 1 ? "..." : string.Empty;

        // An optional value is only ever taken when attached, so a spaced form would document a
        // syntax that does not work.
        if (arity.MinValues == 0)
        {
            return attached ? "[=" + metavar + ellipsis + "]" : "[" + metavar + ellipsis + "]";
        }

        return (attached ? "=" : " ") + metavar + ellipsis;
    }

    private static string SynopsisArgument(ArgumentDescriptor argument)
    {
        var metavar = "<" + ArgumentMetavar(argument) + ">";
        var arity = argument.Arity;

        if (arity.MinValues == 0)
        {
            return arity.MaxValues > 1 ? "[" + metavar + "...]" : "[" + metavar + "]";
        }

        // Past a few, repeating the metavariable stops informing and starts flooding; the
        // ellipsis says the same thing and fits.
        if (arity.MinValues > MaxRepeatedOperands)
        {
            return metavar + "...";
        }

        var repeated = string.Join(' ', Enumerable.Repeat(metavar, arity.MinValues));

        return arity.MaxValues > arity.MinValues ? repeated + "..." : repeated;
    }

    private static string OptionMetavar(OptionDescriptor option)
    {
        if (option.ValueName is { Length: > 0 } declared)
        {
            return declared;
        }

        // Showing the values beats naming them, while they fit on the line they share.
        return ValuesAreInlined(option)
            ? string.Join('|', option.AllowedValues)
            : DefaultMetavar(option.ValueType);
    }

    private static bool ValuesAreInlined(OptionDescriptor option)
    {
        if (!string.IsNullOrWhiteSpace(option.ValueName)
            || option.Arity.MaxValues == 0
            || option.AllowedValues.IsEmpty
            || option.AllowedValues.Length > MaxInlinedValues)
        {
            return false;
        }

        var width = option.AllowedValues.Length - 1;
        foreach (var value in option.AllowedValues)
        {
            if (value is null)
            {
                return false;
            }

            width += value.Length;
            if (width > MaxInlinedValueWidth)
            {
                return false;
            }
        }

        return true;
    }

    private static string ArgumentMetavar(ArgumentDescriptor argument)
        => argument.ValueName is { Length: > 0 } declared ? declared : Shout(argument.Name);

    private static string DefaultMetavar(ValueTypeRef valueType) => valueType.Name switch
    {
        ValueTypeNames.String => "VALUE",
        ValueTypeNames.Path => "FILE",
        ValueTypeNames.Int32 or ValueTypeNames.Int64 => "N",
        ValueTypeNames.Double or ValueTypeNames.Decimal => "NUM",
        ValueTypeNames.Boolean => "BOOL",
        ValueTypeNames.Guid => "UUID",
        ValueTypeNames.DateTimeOffset => "TIME",
        ValueTypeNames.DateOnly => "DATE",
        ValueTypeNames.TimeSpan => "DURATION",
        ValueTypeNames.Uri => "URL",

        // A host's own type name is better than VALUE: it is at least the word the descriptor
        // chose, and a plugin author reading their own help will recognise it.
        var other => Shout(other),
    };

    // Uppercase stands in for the italics man(1) would use and plain text cannot.
    private static string Shout(string name) => name.ToUpperInvariant().Replace('-', '_');

    // ---- Plumbing ------------------------------------------------------------------------

    private static void Alias(
        ref ImmutableArray<string>.Builder? annotations,
        ImmutableArray<string> aliases,
        string prefix)
    {
        if (aliases.IsEmpty)
        {
            return;
        }

        var forms = ImmutableArray.CreateBuilder<string>(aliases.Length);

        foreach (var alias in aliases)
        {
            if (alias is not null)
            {
                forms.Add(prefix + alias);
            }
        }

        (annotations ??= ImmutableArray.CreateBuilder<string>(3))
            .Add((aliases.Length == 1 ? "alias: " : "aliases: ") + string.Join(", ", forms));
    }

    private static bool IsVisible(OptionDescriptor option, bool includeHidden)
        => includeHidden || !option.Hidden;

    private static bool IsVisible(CommandDescriptor command, bool includeHidden)
        => includeHidden || command.Visibility != CommandVisibility.Hidden;

    private static HelpEntry Status(int code, string meaning) => new()
    {
        Term = code.ToString(CultureInfo.InvariantCulture),
        Summary = meaning,
    };

    private static HelpSection Prose(string heading, HelpSectionId id, ImmutableArray<string> paragraphs)
        => new() { Heading = heading, Id = id, Kind = HelpSectionKind.Prose, Paragraphs = paragraphs };

    private static HelpSection Definitions(string heading, HelpSectionId id, ImmutableArray<HelpEntry> entries)
        => new() { Heading = heading, Id = id, Kind = HelpSectionKind.Definitions, Entries = entries };

    private static void AddIfAny(ImmutableArray<HelpSection>.Builder sections, HelpSection section)
    {
        // No heading without a body: an empty OPTIONS is a lie about a command that takes none.
        if (!section.Paragraphs.IsEmpty || !section.Entries.IsEmpty)
        {
            sections.Add(section);
        }
    }
}
