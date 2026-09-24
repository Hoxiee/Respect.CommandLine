using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// The outcome of validating a descriptor.
/// </summary>
public sealed record DescriptorValidationResult
{
    private readonly ImmutableArray<Diagnostic> _diagnostics = [];

    /// <summary>Gets the problems found, in the order they were discovered.</summary>
    public ImmutableArray<Diagnostic> Diagnostics
    {
        get => _diagnostics;
        init => _diagnostics = value.OrEmpty();
    }

    /// <summary>Gets a value indicating whether the descriptor is free of errors.</summary>
    /// <remarks>Warnings do not make a descriptor invalid.</remarks>
    public bool IsValid
    {
        get
        {
            foreach (var diagnostic in Diagnostics)
            {
                if (diagnostic.Severity == DiagnosticSeverity.Error)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>Gets a result with no problems.</summary>
    public static DescriptorValidationResult Valid { get; } = new();

    /// <summary>
    /// Builds a single message describing every problem found.
    /// </summary>
    /// <returns>The combined message, or the empty string when there are none.</returns>
    public string ToMessage()
    {
        if (Diagnostics.IsEmpty)
        {
            return string.Empty;
        }

        return string.Join(Environment.NewLine, Diagnostics.Select(d => $"  {d.Code}: {d.Message}"));
    }

    /// <inheritdoc/>
    /// <remarks>Compares <see cref="Diagnostics"/> element by element; see <see cref="StructuralEquality"/>.</remarks>
    public bool Equals(DescriptorValidationResult? other)
        => ReferenceEquals(this, other)
            || (other is not null && StructuralEquality.SequenceEqual(Diagnostics, other.Diagnostics));

    /// <inheritdoc/>
    public override int GetHashCode() => StructuralEquality.Combine(Diagnostics);
}

/// <summary>
/// Checks that a descriptor describes something the parser can actually resolve.
/// </summary>
/// <remarks>
/// <para>
/// Run when a command is contributed, not when one is invoked. A descriptor that declares two
/// options with the same short name, or a required operand behind an optional one, is not
/// merely unusual — it has no unambiguous reading. Rejecting it at registration turns a class
/// of bug that would otherwise surface as a baffling parse failure, possibly only for one
/// unlucky combination of arguments, into an error at the moment the mistake was made.
/// </para>
/// <para>
/// This lives in the abstractions package so that a plugin author can validate a descriptor in
/// their own tests, without referencing the engine.
/// </para>
/// <para>
/// Value type names are deliberately <em>not</em> checked here: whether <c>acme.duration</c>
/// resolves depends on the converter registry, which is the engine's concern.
/// </para>
/// </remarks>
public static class DescriptorValidator
{
    private static readonly string[] ReservedOptionNames = ["help", "version"];

    /// <summary>
    /// How deep a subcommand tree may go before it is treated as malformed.
    /// </summary>
    /// <remarks>
    /// The same bound the catalog builder enforces when it places a tree. It cannot be shared —
    /// that one is internal to the engine package, this one lives in abstractions — so the two
    /// literals must move together. Without it here, a hand-built descriptor whose subcommands
    /// cycle would overflow the stack in validation, before the builder's bound was ever
    /// reached. A tree that is deep but honest is still legal at validation time: rejecting it
    /// here would keep a descriptor from ever reaching the builder, which drops the subtree and
    /// says so, and this check's job is only to stop the walk.
    /// </remarks>
    private const int MaxDepth = 32;

    /// <summary>
    /// How many commands one descriptor tree may declare before it is treated as malformed.
    /// </summary>
    /// <remarks>
    /// A depth bound alone does not bound the work: a descriptor is a value, so a tree assembled
    /// with <c>with</c> expressions can share one subtree between every branch and describe
    /// millions of commands in a few dozen objects, none of them nested deeper than the limit.
    /// Whoever walks it pays for every path. The bound is on the walk, not on the objects, which
    /// is the only count a consumer can act on. It sits far above any real CLI — git ships a few
    /// hundred commands — so a tree that reaches it is a mistake or an attack, not an ambitious
    /// program. This literal is paired with the catalog builder's, the same way
    /// <see cref="MaxDepth"/> is, and the two must move together.
    /// </remarks>
    private const int MaxCommands = 10_000;

    /// <summary>
    /// Validates a descriptor and, recursively, its inline subcommands.
    /// </summary>
    /// <param name="descriptor">The descriptor to validate.</param>
    /// <returns>The problems found.</returns>
    public static DescriptorValidationResult Validate(CommandDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
        ValidateCommand(descriptor, descriptor.Name, diagnostics, depth: 1, new Budget());

        return diagnostics.Count == 0
            ? DescriptorValidationResult.Valid
            : new DescriptorValidationResult { Diagnostics = diagnostics.ToImmutable() };
    }

    private static void ValidateCommand(
        CommandDescriptor descriptor,
        string path,
        ImmutableArray<Diagnostic>.Builder diagnostics,
        int depth,
        Budget budget)
    {
        if (depth > MaxDepth)
        {
            Error(
                diagnostics,
                $"Command '{path}' nests subcommands more than {MaxDepth} deep. The rest of the " +
                "subtree was not validated.",
                path);

            return;
        }

        // Reported once, at the node that runs out: the tree that trips this has a diagnostic per
        // path to give, and a caller drowning in a million of them learns nothing the first one
        // did not already say.
        if (budget.Exhausted)
        {
            return;
        }

        if (!budget.Take())
        {
            diagnostics.Add(Diagnostic.Error(
                DiagnosticCodes.CommandTreeTooLarge,
                $"Command '{path}' belongs to a tree declaring more than {MaxCommands} commands. " +
                "The rest of it was not validated.",
                path));

            return;
        }

        ValidateIdentity(descriptor, path, diagnostics);
        ValidateOptions(descriptor, path, diagnostics);
        ValidateArguments(descriptor, path, diagnostics);
        ValidateSubcommands(descriptor, path, diagnostics, depth, budget);
    }

    /// <summary>
    /// How many more commands the walk may visit.
    /// </summary>
    /// <remarks>
    /// Carried as an object rather than threaded as a <see langword="ref"/> parameter because the
    /// count belongs to the whole walk, not to one branch of it: two sibling subtrees that are each
    /// half the budget are together over it.
    /// </remarks>
    private sealed class Budget
    {
        private int _remaining = MaxCommands;

        internal bool Exhausted { get; private set; }

        internal bool Take()
        {
            if (_remaining == 0)
            {
                Exhausted = true;
                return false;
            }

            _remaining--;
            return true;
        }
    }

    private static void ValidateIdentity(
        CommandDescriptor descriptor,
        string path,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        if (descriptor.Id.IsEmpty)
        {
            Error(diagnostics, $"Command '{path}' has no id. An id is required to resolve the handler.", path);
        }

        if (NameSyntax.Validate(descriptor.Name) is { } nameProblem)
        {
            Error(diagnostics, $"Command name '{descriptor.Name}' {nameProblem}.", path);
        }

        var seenNames = new HashSet<string>(StringComparer.Ordinal) { descriptor.Name };
        foreach (var alias in descriptor.Aliases)
        {
            if (NameSyntax.Validate(alias) is { } aliasProblem)
            {
                Error(diagnostics, $"Command '{path}' has alias '{alias}' that {aliasProblem}.", path);
            }
            else if (!seenNames.Add(alias))
            {
                Error(diagnostics, $"Command '{path}' declares '{alias}' more than once as a name or alias.", path);
            }
        }

        if (descriptor.Visibility == CommandVisibility.Deprecated &&
            string.IsNullOrWhiteSpace(descriptor.DeprecationMessage))
        {
            // A deprecation that does not say what to use instead just tells the user they are
            // wrong without telling them how to be right.
            Warning(
                diagnostics,
                $"Command '{path}' is deprecated but has no DeprecationMessage saying what to use instead.",
                path);
        }
    }

    private static void ValidateOptions(
        CommandDescriptor descriptor,
        string path,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        var longNames = new Dictionary<string, (int Index, string Name)>(StringComparer.Ordinal);
        var shortNames = new Dictionary<char, string>();
        var options = descriptor.Options;

        for (var index = 0; index < options.Length; index++)
        {
            var option = options[index];

            if (NameSyntax.Validate(option.Name) is { } nameProblem)
            {
                Error(diagnostics, $"Option '{option.Name}' on '{path}' {nameProblem}.", option.Name);
                continue;
            }

            foreach (var reserved in ReservedOptionNames)
            {
                if (string.Equals(option.Name, reserved, StringComparison.Ordinal))
                {
                    Error(
                        diagnostics,
                        $"Option '--{reserved}' on '{path}' is reserved by the engine and must not be redeclared.",
                        option.Name);
                }
            }

            RegisterLongName(option.Name, index, option.Name);

            foreach (var alias in option.Aliases)
            {
                if (NameSyntax.Validate(alias) is { } aliasProblem)
                {
                    Error(diagnostics, $"Option '{option.Name}' on '{path}' has alias '{alias}' that {aliasProblem}.", option.Name);
                }
                else
                {
                    RegisterLongName(alias, index, option.Name);
                }
            }

            if (option.Short is { } shortName)
            {
                if (!NameSyntax.IsValidShortName(shortName))
                {
                    Error(
                        diagnostics,
                        $"Option '{option.Name}' on '{path}' has short name '{shortName}', which is not an ASCII letter or digit. " +
                        "Short names must be alphanumeric so that bundled forms such as -abc stay unambiguous.",
                        option.Name);
                }
                else if (!shortNames.TryAdd(shortName, option.Name))
                {
                    Error(
                        diagnostics,
                        $"Options '{shortNames[shortName]}' and '{option.Name}' on '{path}' both use short name '-{shortName}'.",
                        option.Name);
                }
            }

            ValidateOptionShape(option, path, diagnostics);

            if (option.SupportsNegation)
            {
                RegisterLongName(option.GetNegatedName(), index, option.Name);
            }
        }

        // Cross-references are checked after every name is known, so that order of declaration
        // does not decide whether a reference resolves.
        foreach (var option in descriptor.Options)
        {
            ValidateOptionReferences(descriptor, option, path, diagnostics);
        }

        // Owners are compared by position, not by name: two options that are both called 'force'
        // are a different mistake from one option listing 'force' twice, and saying so is the
        // difference between a message that points at the fix and one that reads as nonsense.
        void RegisterLongName(string name, int index, string owner)
        {
            if (longNames.TryAdd(name, (index, owner)))
            {
                return;
            }

            var existing = longNames[name];

            Error(
                diagnostics,
                existing.Index == index
                    ? $"Option '{owner}' on '{path}' declares the name '--{name}' more than once."
                    : existing.Name == owner
                        ? $"Command '{path}' declares more than one option answering to '--{name}'."
                        : $"Options '{existing.Name}' and '{owner}' on '{path}' both answer to '--{name}'.",
                owner);
        }
    }

    private static void ValidateOptionShape(
        OptionDescriptor option,
        string path,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        var isBoolean = string.Equals(option.ValueType.Name, ValueTypeNames.Boolean, StringComparison.Ordinal);

        if (option.Arity.IsFlag && !isBoolean)
        {
            Error(
                diagnostics,
                $"Option '{option.Name}' on '{path}' consumes no values but declares type '{option.ValueType.Name}'. " +
                "A flag is boolean; give it an arity if it should take a value.",
                option.Name);
        }

        if (!option.Arity.IsFlag && isBoolean && option.AllowedValues.IsEmpty)
        {
            // Legal, but almost always a mistake: --flag=true is a worse spelling of --flag.
            Warning(
                diagnostics,
                $"Option '{option.Name}' on '{path}' is boolean but requires an explicit value. " +
                "Consider Arity.Zero with SupportsNegation instead, so users write --flag and --no-flag.",
                option.Name);
        }

        if (option.SupportsNegation && !option.Arity.IsFlag)
        {
            Error(
                diagnostics,
                $"Option '{option.Name}' on '{path}' declares SupportsNegation but takes a value. " +
                "Negation only has a meaning for a flag.",
                option.Name);
        }

        if (option.Required && option.DefaultValue is not null)
        {
            Error(
                diagnostics,
                $"Option '{option.Name}' on '{path}' is required and also has a default. " +
                "A default guarantees a value, so the requirement can never fail; drop one of the two.",
                option.Name);
        }

        if (option.Required && option.Arity.IsFlag)
        {
            Error(
                diagnostics,
                $"Option '{option.Name}' on '{path}' is a required flag, which forces the user to type something " +
                "that carries no information. Model the choice as a value instead.",
                option.Name);
        }

        if (!option.AllowedValues.IsEmpty)
        {
            if (option.Arity.IsFlag)
            {
                Error(
                    diagnostics,
                    $"Option '{option.Name}' on '{path}' declares AllowedValues but consumes no value.",
                    option.Name);
            }

            // Ordinal-ignore-case because the binder matches a closed set that way: values differing
            // only in case are the same choice, so listing both is the same mistake as listing one twice.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var allowed in option.AllowedValues)
            {
                if (!seen.Add(allowed))
                {
                    Error(
                        diagnostics,
                        $"Option '{option.Name}' on '{path}' lists '{allowed}' twice in AllowedValues.",
                        option.Name);
                }
            }

            if (option.DefaultValue is { } @default && !seen.Contains(@default))
            {
                Error(
                    diagnostics,
                    $"Option '{option.Name}' on '{path}' defaults to '{@default}', which is not among its allowed values.",
                    option.Name);
            }

            // A closed set is authoritative for completion, so a completion hint alongside it is
            // never consulted. Legal, but almost always a mistake, and silent until now: the author
            // meant one mechanism or the other.
            if (option.Completion is { Kind: not CompletionKind.None })
            {
                Warning(
                    diagnostics,
                    $"Option '{option.Name}' on '{path}' declares both AllowedValues and a completion hint. " +
                    "A closed set is authoritative for completion, so the hint is never consulted; drop one of the two.",
                    option.Name);
            }
        }
    }

    private static void ValidateOptionReferences(
        CommandDescriptor descriptor,
        OptionDescriptor option,
        string path,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        foreach (var other in option.ConflictsWith)
        {
            if (string.Equals(other, option.Name, StringComparison.Ordinal))
            {
                Error(diagnostics, $"Option '{option.Name}' on '{path}' lists itself in ConflictsWith.", option.Name);
            }
            else if (descriptor.FindOption(other) is null)
            {
                Error(
                    diagnostics,
                    $"Option '{option.Name}' on '{path}' conflicts with '{other}', which '{path}' does not declare.",
                    option.Name);
            }
        }

        foreach (var other in option.DependsOn)
        {
            if (string.Equals(other, option.Name, StringComparison.Ordinal))
            {
                Error(diagnostics, $"Option '{option.Name}' on '{path}' lists itself in DependsOn.", option.Name);
            }
            else if (descriptor.FindOption(other) is null)
            {
                Error(
                    diagnostics,
                    $"Option '{option.Name}' on '{path}' depends on '{other}', which '{path}' does not declare.",
                    option.Name);
            }
        }
    }

    private static void ValidateArguments(
        CommandDescriptor descriptor,
        string path,
        ImmutableArray<Diagnostic>.Builder diagnostics)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var arguments = descriptor.Arguments;
        var sawOptional = false;

        for (var i = 0; i < arguments.Length; i++)
        {
            var argument = arguments[i];

            if (NameSyntax.Validate(argument.Name) is { } nameProblem)
            {
                Error(diagnostics, $"Argument '{argument.Name}' on '{path}' {nameProblem}.", argument.Name);
            }
            else if (!names.Add(argument.Name))
            {
                Error(diagnostics, $"Command '{path}' declares argument '{argument.Name}' more than once.", argument.Name);
            }

            // Only a trailing argument may absorb an unbounded number of operands: if an earlier
            // one did, there would be no way to decide where it stops and the next begins.
            if (argument.Arity.IsVariadic && i != arguments.Length - 1)
            {
                Error(
                    diagnostics,
                    $"Argument '{argument.Name}' on '{path}' accepts multiple values but is not last. " +
                    "Only the final argument may be variadic, otherwise operands cannot be assigned unambiguously.",
                    argument.Name);
            }

            // Same reasoning: once an argument may be omitted, a later required one could never be
            // distinguished from the optional one being supplied.
            if (argument.IsRequired && sawOptional)
            {
                Error(
                    diagnostics,
                    $"Argument '{argument.Name}' on '{path}' is required but follows an optional argument. " +
                    "Required operands must come first.",
                    argument.Name);
            }

            if (!argument.IsRequired)
            {
                sawOptional = true;
            }

            if (!argument.AllowedValues.IsEmpty)
            {
                // Same as the option side: under the binder's ordinal-ignore-case match, values
                // differing only in case are the same choice, so listing both is one duplicate.
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var allowed in argument.AllowedValues)
                {
                    if (!seen.Add(allowed))
                    {
                        Error(
                            diagnostics,
                            $"Argument '{argument.Name}' on '{path}' lists '{allowed}' twice in AllowedValues.",
                            argument.Name);
                    }
                }

                if (argument.DefaultValue is { } @default && !seen.Contains(@default))
                {
                    Error(
                        diagnostics,
                        $"Argument '{argument.Name}' on '{path}' defaults to '{@default}', which is not among its allowed values.",
                        argument.Name);
                }

                // See the option-side note: a closed set is authoritative for completion, so a hint
                // on an operand that also fixes its values is never consulted.
                if (argument.Completion is { Kind: not CompletionKind.None })
                {
                    Warning(
                        diagnostics,
                        $"Argument '{argument.Name}' on '{path}' declares both AllowedValues and a completion hint. " +
                        "A closed set is authoritative for completion, so the hint is never consulted; drop one of the two.",
                        argument.Name);
                }
            }
        }

        // A command that both dispatches to subcommands and takes its own operands cannot tell
        // whether the first token is a subcommand name or an operand.
        if (descriptor.HasSubcommands && !arguments.IsEmpty)
        {
            Error(
                diagnostics,
                $"Command '{path}' declares both subcommands and positional arguments. " +
                "The first token would be ambiguous between a subcommand name and an operand.",
                path);
        }
    }

    private static void ValidateSubcommands(
        CommandDescriptor descriptor,
        string path,
        ImmutableArray<Diagnostic>.Builder diagnostics,
        int depth,
        Budget budget)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var subcommand in descriptor.Subcommands)
        {
            foreach (var name in Enumerable.Repeat(subcommand.Name, 1).Concat(subcommand.Aliases))
            {
                if (!names.Add(name))
                {
                    Error(
                        diagnostics,
                        $"Command '{path}' has more than one subcommand answering to '{name}'.",
                        name);
                }
            }

            ValidateCommand(subcommand, $"{path} {subcommand.Name}", diagnostics, depth + 1, budget);

            if (budget.Exhausted)
            {
                break;
            }
        }
    }

    private static void Error(ImmutableArray<Diagnostic>.Builder diagnostics, string message, string? target)
        => diagnostics.Add(Diagnostic.Error(DiagnosticCodes.InvalidDescriptor, message, target));

    private static void Warning(ImmutableArray<Diagnostic>.Builder diagnostics, string message, string? target)
        => diagnostics.Add(Diagnostic.Warning(DiagnosticCodes.InvalidDescriptor, message, target));
}
