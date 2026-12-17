using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;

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

    // A descriptor is immutable data, so validating the same instance again cannot produce a
    // different answer. Registry registration validates, and every catalog build re-validates
    // the same contribution instances; the weak table keeps the common valid case a lookup
    // rather than a full walk of options, arguments and subcommands.
    private static readonly ConditionalWeakTable<CommandDescriptor, DescriptorValidationResult> Cache = new();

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

        return Cache.GetValue(descriptor, static value => ValidateUncached(value));
    }

    internal static DescriptorValidationResult ValidateUncached(CommandDescriptor descriptor)
    {
        var state = new State();
        ValidateCommand(descriptor, descriptor.Name, ref state, depth: 1);
        return state.ToResult();
    }

    private static void ValidateCommand(
        CommandDescriptor descriptor,
        string path,
        ref State state,
        int depth)
    {
        if (depth > MaxDepth)
        {
            state.Error(
                $"Command '{path}' nests subcommands more than {MaxDepth} deep. The rest of the " +
                "subtree was not validated.",
                path);

            return;
        }

        // Reported once, at the node that runs out: the tree that trips this has a diagnostic per
        // path to give, and a caller drowning in a million of them learns nothing the first one
        // did not already say.
        if (state.Exhausted)
        {
            return;
        }

        if (!state.Take())
        {
            state.Add(Diagnostic.Error(
                DiagnosticCodes.CommandTreeTooLarge,
                $"Command '{path}' belongs to a tree declaring more than {MaxCommands} commands. " +
                "The rest of it was not validated.",
                path));

            return;
        }

        ValidateIdentity(descriptor, path, ref state);
        ValidateOutputSchema(descriptor, path, ref state);
        ValidateOptions(descriptor, path, ref state);
        ValidateArguments(descriptor, path, ref state);
        ValidateValueNameCollisions(descriptor, path, ref state);
        ValidateExamples(descriptor, path, ref state);
        ValidateSubcommands(descriptor, path, ref state, depth);
    }

    private static void ValidateValueNameCollisions(
        CommandDescriptor descriptor,
        string path,
        ref State state)
    {
        if (descriptor.Options.IsEmpty || descriptor.Arguments.IsEmpty)
        {
            return;
        }

        HashSet<string>? optionNames = null;

        foreach (var option in descriptor.Options)
        {
            if (option is null)
            {
                continue;
            }

            (optionNames ??= new HashSet<string>(StringComparer.Ordinal)).Add(option.Name);
        }

        if (optionNames is null)
        {
            return;
        }

        foreach (var argument in descriptor.Arguments)
        {
            if (argument is not null && optionNames.Contains(argument.Name))
            {
                state.Error(
                    $"Command '{path}' declares option '--{argument.Name}' and argument '{argument.Name}' " +
                    "with the same name; bound values are resolved by name, so one would shadow the other.",
                    argument.Name);
            }
        }
    }

    private static void ValidateIdentity(
        CommandDescriptor descriptor,
        string path,
        ref State state)
    {
        if (descriptor.Id.IsEmpty)
        {
            state.Error($"Command '{path}' has no id. An id is required to resolve the handler.", path);
        }

        if (NameSyntax.Validate(descriptor.Name) is { } nameProblem)
        {
            state.Error($"Command name '{descriptor.Name}' {nameProblem}.", path);
        }

        if (!descriptor.Aliases.IsEmpty)
        {
            var seenNames = new HashSet<string>(StringComparer.Ordinal) { descriptor.Name };
            foreach (var alias in descriptor.Aliases)
            {
                if (NameSyntax.Validate(alias) is { } aliasProblem)
                {
                    state.Error($"Command '{path}' has alias '{alias}' that {aliasProblem}.", path);
                }
                else if (!seenNames.Add(alias))
                {
                    state.Error($"Command '{path}' declares '{alias}' more than once as a name or alias.", path);
                }
            }
        }

        if (descriptor.Visibility == CommandVisibility.Deprecated &&
            string.IsNullOrWhiteSpace(descriptor.DeprecationMessage))
        {
            // A deprecation that does not say what to use instead just tells the user they are
            // wrong without telling them how to be right.
            state.Warning(
                $"Command '{path}' is deprecated but has no DeprecationMessage saying what to use instead.",
                path);
        }
    }

    /// <summary>
    /// Validates parser-level global option declarations with the same shape rules as a command's
    /// own options, without the command-only reserved names (<c>help</c> and <c>version</c> are
    /// standard globals) and without cross-command option references.
    /// </summary>
    internal static ImmutableArray<Diagnostic> ValidateGlobalOptions(ImmutableArray<OptionDescriptor> options)
    {
        if (options.IsDefaultOrEmpty)
        {
            return [];
        }

        var state = new State();
        ValidateOptionDeclarations(options, "global options", validateReservedNames: false, ref state);
        return state.ToResult().Diagnostics;
    }

    private static void ValidateOptions(
        CommandDescriptor descriptor,
        string path,
        ref State state)
    {
        ValidateOptionDeclarations(descriptor.Options, path, validateReservedNames: true, ref state);

        // Cross-references are checked after every name is known, so that order of declaration
        // does not decide whether a reference resolves.
        foreach (var option in descriptor.Options)
        {
            if (option is not null && (!option.ConflictsWith.IsEmpty || !option.DependsOn.IsEmpty))
            {
                ValidateOptionReferences(descriptor, option, path, ref state);
            }
        }
    }

    private static void ValidateOptionDeclarations(
        ImmutableArray<OptionDescriptor> options,
        string path,
        bool validateReservedNames,
        ref State state)
    {
        if (options.IsEmpty)
        {
            return;
        }

        var linear = options.Length <= 8;
        Dictionary<string, (int Index, string Name)>? longNames = linear
            ? null
            : new Dictionary<string, (int Index, string Name)>(options.Length, StringComparer.Ordinal);
        Dictionary<char, string>? shortNames = linear ? null : new Dictionary<char, string>();

        for (var index = 0; index < options.Length; index++)
        {
            var option = options[index];
            var longNameCount = 0;

            if (option is null)
            {
                state.Error($"Command '{path}' contains a null option declaration.", path);
                continue;
            }

            ValidateStringEntries(option.AllowedValues, $"Option '{option.Name}' on '{path}'", "AllowedValues", option.Name, ref state);
            ValidateStringEntries(option.ConflictsWith, $"Option '{option.Name}' on '{path}'", "ConflictsWith", option.Name, ref state);
            ValidateStringEntries(option.DependsOn, $"Option '{option.Name}' on '{path}'", "DependsOn", option.Name, ref state);
            ValidateCompletionHint(option.Completion, $"Option '{option.Name}' on '{path}'", option.Name, ref state);

            if (NameSyntax.Validate(option.Name) is { } nameProblem)
            {
                state.Error($"Option '{option.Name}' on '{path}' {nameProblem}.", option.Name);
                continue;
            }

            if (validateReservedNames)
            {
                foreach (var reserved in ReservedOptionNames)
                {
                    if (string.Equals(option.Name, reserved, StringComparison.Ordinal))
                    {
                        state.Error(
                            $"Option '--{reserved}' on '{path}' is reserved by the engine and must not be redeclared.",
                            option.Name);
                    }
                }
            }

            if (longNames is not null)
            {
                RegisterLongName(option.Name, index, option.Name, path, longNames, ref state);
            }
            else
            {
                RegisterLongNameLinear(
                    options, index, longNameCount, option.Name, option.Name, path, ref state);
            }

            longNameCount++;

            foreach (var alias in option.Aliases)
            {
                if (NameSyntax.Validate(alias) is { } aliasProblem)
                {
                    state.Error($"Option '{option.Name}' on '{path}' has alias '{alias}' that {aliasProblem}.", option.Name);
                }
                else
                {
                    if (longNames is not null)
                    {
                        RegisterLongName(alias, index, option.Name, path, longNames, ref state);
                    }
                    else
                    {
                        RegisterLongNameLinear(
                            options, index, longNameCount, alias, option.Name, path, ref state);
                    }

                    longNameCount++;
                }
            }

            if (option.Short is { } shortName)
            {
                if (!NameSyntax.IsValidShortName(shortName))
                {
                    state.Error(
                        $"Option '{option.Name}' on '{path}' has short name '{shortName}', which is not an ASCII letter or digit. " +
                        "Short names must be alphanumeric so that bundled forms such as -abc stay unambiguous.",
                        option.Name);
                }
                else if (shortNames is not null)
                {
                    if (!shortNames.TryAdd(shortName, option.Name))
                    {
                        state.Error(
                            $"Options '{shortNames[shortName]}' and '{option.Name}' on '{path}' both use short name '-{shortName}'.",
                            option.Name);
                    }
                }
                else if (TryFindShortName(options, index, shortName, out var existingShortOwner))
                {
                    state.Error(
                        $"Options '{existingShortOwner}' and '{option.Name}' on '{path}' both use short name '-{shortName}'.",
                        option.Name);
                }
            }

            ValidateOptionShape(option, path, ref state);

            if (option.SupportsNegation)
            {
                if (longNames is not null)
                {
                    RegisterLongName(option.GetNegatedName(), index, option.Name, path, longNames, ref state);
                }
                else
                {
                    RegisterLongNameLinear(
                        options,
                        index,
                        longNameCount,
                        option.GetNegatedName(),
                        option.Name,
                        path,
                        ref state);
                }
            }
        }
    }

    private static void RegisterLongNameLinear(
        ImmutableArray<OptionDescriptor> options,
        int index,
        int registeredForCurrent,
        string name,
        string owner,
        string path,
        ref State state)
    {
        for (var previousIndex = 0; previousIndex < index; previousIndex++)
        {
            var previous = options[previousIndex];

            if (previous is null)
            {
                continue;
            }

            if (string.Equals(previous.Name, name, StringComparison.Ordinal)
                || (previous.SupportsNegation && IsNegatedName(previous.Name, name)))
            {
                ReportLongNameConflict(previousIndex, previous.Name, index, owner, name, path, ref state);
                return;
            }

            foreach (var alias in previous.Aliases)
            {
                if (string.Equals(alias, name, StringComparison.Ordinal))
                {
                    ReportLongNameConflict(previousIndex, previous.Name, index, owner, name, path, ref state);
                    return;
                }
            }
        }

        var current = options[index];

        if (registeredForCurrent > 0
            && string.Equals(current.Name, name, StringComparison.Ordinal))
        {
            ReportLongNameConflict(index, current.Name, index, owner, name, path, ref state);
            return;
        }

        var aliasesBefore = Math.Min(Math.Max(registeredForCurrent - 1, 0), current.Aliases.Length);

        for (var aliasIndex = 0; aliasIndex < aliasesBefore; aliasIndex++)
        {
            if (string.Equals(current.Aliases[aliasIndex], name, StringComparison.Ordinal))
            {
                ReportLongNameConflict(index, current.Name, index, owner, name, path, ref state);
                return;
            }
        }
    }

    private static bool TryFindShortName(
        ImmutableArray<OptionDescriptor> options,
        int index,
        char shortName,
        out string owner)
    {
        for (var previousIndex = 0; previousIndex < index; previousIndex++)
        {
            var previous = options[previousIndex];

            if (previous is null)
            {
                continue;
            }

            if (previous.Short == shortName && NameSyntax.IsValidShortName(previous.Short.Value))
            {
                owner = previous.Name;
                return true;
            }
        }

        owner = string.Empty;
        return false;
    }

    private static bool IsNegatedName(string name, string candidate)
        => candidate.Length == name.Length + 3
            && candidate.StartsWith("no-", StringComparison.Ordinal)
            && candidate.AsSpan(3).SequenceEqual(name);

    private static void ReportLongNameConflict(
        int existingIndex,
        string existingName,
        int index,
        string owner,
        string name,
        string path,
        ref State state)
    {
        state.Error(
            existingIndex == index
                ? $"Option '{owner}' on '{path}' declares the name '--{name}' more than once."
                : string.Equals(existingName, owner, StringComparison.Ordinal)
                    ? $"Command '{path}' declares more than one option answering to '--{name}'."
                    : $"Options '{existingName}' and '{owner}' on '{path}' both answer to '--{name}'.",
            owner);
    }

    private static void RegisterLongName(
        string name,
        int index,
        string owner,
        string path,
        Dictionary<string, (int Index, string Name)> longNames,
        ref State state)
    {
        if (longNames.TryAdd(name, (index, owner)))
        {
            return;
        }

        var existing = longNames[name];

        state.Error(
            existing.Index == index
                ? $"Option '{owner}' on '{path}' declares the name '--{name}' more than once."
                : existing.Name == owner
                    ? $"Command '{path}' declares more than one option answering to '--{name}'."
                    : $"Options '{existing.Name}' and '{owner}' on '{path}' both answer to '--{name}'.",
            owner);
    }

    private static void ValidateOptionShape(
        OptionDescriptor option,
        string path,
        ref State state)
    {
        var isBoolean = string.Equals(option.ValueType.Name, ValueTypeNames.Boolean, StringComparison.Ordinal);

        if (option.Arity.IsFlag && !isBoolean)
        {
            state.Error(
                $"Option '{option.Name}' on '{path}' consumes no values but declares type '{option.ValueType.Name}'. " +
                "A flag is boolean; give it an arity if it should take a value.",
                option.Name);
        }

        if (!option.Arity.IsFlag && isBoolean && option.AllowedValues.IsEmpty)
        {
            // Legal, but almost always a mistake: --flag=true is a worse spelling of --flag.
            state.Warning(
                $"Option '{option.Name}' on '{path}' is boolean but requires an explicit value. " +
                "Consider Arity.Zero with SupportsNegation instead, so users write --flag and --no-flag.",
                option.Name);
        }

        if (option.SupportsNegation && !option.Arity.IsFlag)
        {
            state.Error(
                $"Option '{option.Name}' on '{path}' declares SupportsNegation but takes a value. " +
                "Negation only has a meaning for a flag.",
                option.Name);
        }

        if (option.Required && option.DefaultValue is not null)
        {
            state.Error(
                $"Option '{option.Name}' on '{path}' is required and also has a default. " +
                "A default guarantees a value, so the requirement can never fail; drop one of the two.",
                option.Name);
        }

        if (option.Required && option.Arity.IsFlag)
        {
            state.Error(
                $"Option '{option.Name}' on '{path}' is a required flag, which forces the user to type something " +
                "that carries no information. Model the choice as a value instead.",
                option.Name);
        }

        if (!option.AllowedValues.IsEmpty)
        {
            if (option.Arity.IsFlag)
            {
                state.Error(
                    $"Option '{option.Name}' on '{path}' declares AllowedValues but consumes no value.",
                    option.Name);
            }

            // Ordinal-ignore-case because the binder matches a closed set that way: values differing
            // only in case are the same choice, so listing both is the same mistake as listing one twice.
            ReportDuplicateAllowedValues(option.AllowedValues, option.Name, path, "Option", ref state);

            if (option.DefaultValue is { } @default && !ContainsAllowedValue(option.AllowedValues, @default))
            {
                state.Error(
                    $"Option '{option.Name}' on '{path}' defaults to '{@default}', which is not among its allowed values.",
                    option.Name);
            }

            // A closed set is authoritative for completion, so a completion hint alongside it is
            // never consulted. Legal, but almost always a mistake, and silent until now: the author
            // meant one mechanism or the other.
            if (option.Completion is { Kind: not CompletionKind.None })
            {
                state.Warning(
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
        ref State state)
    {
        foreach (var other in option.ConflictsWith)
        {
            if (other is null)
            {
                continue;
            }

            if (string.Equals(other, option.Name, StringComparison.Ordinal))
            {
                state.Error($"Option '{option.Name}' on '{path}' lists itself in ConflictsWith.", option.Name);
            }
            else if (descriptor.FindOption(other) is null)
            {
                state.Error(
                    $"Option '{option.Name}' on '{path}' conflicts with '{other}', which '{path}' does not declare.",
                    option.Name);
            }
        }

        foreach (var other in option.DependsOn)
        {
            if (other is null)
            {
                continue;
            }

            if (string.Equals(other, option.Name, StringComparison.Ordinal))
            {
                state.Error($"Option '{option.Name}' on '{path}' lists itself in DependsOn.", option.Name);
            }
            else if (descriptor.FindOption(other) is null)
            {
                state.Error(
                    $"Option '{option.Name}' on '{path}' depends on '{other}', which '{path}' does not declare.",
                    option.Name);
            }
        }
    }

    private static void ValidateOutputSchema(
        CommandDescriptor descriptor,
        string path,
        ref State state)
    {
        if (descriptor.OutputSchema is not { } schemaJson)
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(schemaJson);

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                state.Error(
                    $"Command '{path}' declares OutputSchema that is not a JSON object.",
                    path);
            }
        }
        catch (JsonException exception)
        {
            state.Error(
                $"Command '{path}' declares OutputSchema that is not valid JSON: {exception.Message}",
                path);
        }
    }

    private static void ValidateArguments(
        CommandDescriptor descriptor,
        string path,
        ref State state)
    {
        var arguments = descriptor.Arguments;

        if (arguments.IsEmpty)
        {
            return;
        }

        HashSet<string>? names = arguments.Length > 1
            ? new HashSet<string>(StringComparer.Ordinal)
            : null;
        var sawOptional = false;

        for (var i = 0; i < arguments.Length; i++)
        {
            var argument = arguments[i];

            if (argument is null)
            {
                state.Error($"Command '{path}' contains a null argument declaration.", path);
                continue;
            }

            ValidateStringEntries(argument.AllowedValues, $"Argument '{argument.Name}' on '{path}'", "AllowedValues", argument.Name, ref state);
            ValidateCompletionHint(argument.Completion, $"Argument '{argument.Name}' on '{path}'", argument.Name, ref state);

            if (NameSyntax.Validate(argument.Name) is { } nameProblem)
            {
                state.Error($"Argument '{argument.Name}' on '{path}' {nameProblem}.", argument.Name);
            }
            else if (names is not null && !names.Add(argument.Name))
            {
                state.Error($"Command '{path}' declares argument '{argument.Name}' more than once.", argument.Name);
            }

            // Only a trailing argument may absorb an unbounded number of operands: if an earlier
            // one did, there would be no way to decide where it stops and the next begins.
            if (argument.Arity.IsVariadic && i != arguments.Length - 1)
            {
                state.Error(
                    $"Argument '{argument.Name}' on '{path}' accepts multiple values but is not last. " +
                    "Only the final argument may be variadic, otherwise operands cannot be assigned unambiguously.",
                    argument.Name);
            }

            // Same reasoning: once an argument may be omitted, a later required one could never be
            // distinguished from the optional one being supplied.
            if (argument.IsRequired && sawOptional)
            {
                state.Error(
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
                ReportDuplicateAllowedValues(argument.AllowedValues, argument.Name, path, "Argument", ref state);

                if (argument.DefaultValue is { } @default && !ContainsAllowedValue(argument.AllowedValues, @default))
                {
                    state.Error(
                        $"Argument '{argument.Name}' on '{path}' defaults to '{@default}', which is not among its allowed values.",
                        argument.Name);
                }

                // See the option-side note: a closed set is authoritative for completion, so a hint
                // on an operand that also fixes its values is never consulted.
                if (argument.Completion is { Kind: not CompletionKind.None })
                {
                    state.Warning(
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
            state.Error(
                $"Command '{path}' declares both subcommands and positional arguments. " +
                "The first token would be ambiguous between a subcommand name and an operand.",
                path);
        }
    }

    private static void ValidateSubcommands(
        CommandDescriptor descriptor,
        string path,
        ref State state,
        int depth)
    {
        var subcommands = descriptor.Subcommands;

        if (subcommands.IsEmpty)
        {
            return;
        }

        HashSet<string>? names = null;

        foreach (var subcommand in subcommands)
        {
            if (subcommand is null)
            {
                state.Error($"Command '{path}' contains a null subcommand declaration.", path);
                continue;
            }

            if (subcommands.Length > 1 || !subcommand.Aliases.IsEmpty)
            {
                names ??= new HashSet<string>(StringComparer.Ordinal);

                if (!names.Add(subcommand.Name))
                {
                    state.Error(
                        $"Command '{path}' has more than one subcommand answering to '{subcommand.Name}'.",
                        subcommand.Name);
                }

                foreach (var alias in subcommand.Aliases)
                {
                    if (!names.Add(alias))
                    {
                        state.Error(
                            $"Command '{path}' has more than one subcommand answering to '{alias}'.",
                            alias);
                    }
                }
            }

            ValidateCommand(subcommand, $"{path} {subcommand.Name}", ref state, depth + 1);

            if (state.Exhausted)
            {
                break;
            }
        }
    }

    private static void ValidateExamples(
        CommandDescriptor descriptor,
        string path,
        ref State state)
    {
        foreach (var example in descriptor.Examples)
        {
            if (example is null)
            {
                state.Error($"Command '{path}' contains a null example declaration.", path);
            }
            else if (string.IsNullOrWhiteSpace(example.CommandLine))
            {
                state.Error($"Command '{path}' has an example without a command line.", path);
            }
        }
    }

    private static void ValidateStringEntries(
        ImmutableArray<string> values,
        string owner,
        string member,
        string target,
        ref State state)
    {
        foreach (var value in values)
        {
            if (value is null)
            {
                state.Error($"{owner} {member} contains a null entry.", target);
            }
        }
    }

    private static void ValidateCompletionHint(
        CompletionHint? hint,
        string owner,
        string target,
        ref State state)
    {
        if (hint is null)
        {
            return;
        }

        if (!Enum.IsDefined(hint.Kind))
        {
            state.Error($"{owner} declares an unknown completion kind.", target);
        }

        ValidateStringEntries(hint.Values, $"{owner} completion hint", "Values", target, ref state);

        if (hint.FilePattern is { } pattern)
        {
            foreach (var character in pattern)
            {
                if (char.IsControl(character) || character is '(' or ')')
                {
                    state.Error(
                        $"{owner} completion file pattern contains a control character or parenthesis, " +
                        "which is not allowed in a shell-safe filename pattern.",
                        target);
                    break;
                }
            }
        }
    }

    private static void ReportDuplicateAllowedValues(
        ImmutableArray<string> allowedValues,
        string target,
        string path,
        string kind,
        ref State state)
    {
        if (allowedValues.Length <= 8)
        {
            for (var i = 1; i < allowedValues.Length; i++)
            {
                for (var j = 0; j < i; j++)
                {
                    if (string.Equals(allowedValues[i], allowedValues[j], StringComparison.OrdinalIgnoreCase))
                    {
                        state.Error(
                            $"{kind} '{target}' on '{path}' lists '{allowedValues[i]}' twice in AllowedValues.",
                            target);
                        break;
                    }
                }
            }

            return;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var allowed in allowedValues)
        {
            if (!seen.Add(allowed))
            {
                state.Error(
                    $"{kind} '{target}' on '{path}' lists '{allowed}' twice in AllowedValues.",
                    target);
            }
        }
    }

    private static bool ContainsAllowedValue(ImmutableArray<string> allowedValues, string value)
    {
        foreach (var allowed in allowedValues)
        {
            if (string.Equals(allowed, value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private struct State
    {
        private ImmutableArray<Diagnostic>.Builder? _diagnostics;
        private int _remaining;

        public bool Exhausted;

        public State()
        {
            _diagnostics = null;
            _remaining = MaxCommands;
            Exhausted = false;
        }

        public bool Take()
        {
            if (_remaining == 0)
            {
                Exhausted = true;
                return false;
            }

            _remaining--;
            return true;
        }

        public void Add(Diagnostic diagnostic)
            => (_diagnostics ??= ImmutableArray.CreateBuilder<Diagnostic>()).Add(diagnostic);

        public void Error(string message, string? target)
            => Add(Diagnostic.Error(DiagnosticCodes.InvalidDescriptor, message, target));

        public void Warning(string message, string? target)
            => Add(Diagnostic.Warning(DiagnosticCodes.InvalidDescriptor, message, target));

        public readonly DescriptorValidationResult ToResult()
            => _diagnostics is { Count: > 0 } diagnostics
                ? new DescriptorValidationResult { Diagnostics = diagnostics.ToImmutable() }
                : DescriptorValidationResult.Valid;
    }
}
