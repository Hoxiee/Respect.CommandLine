using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Respect.CommandLine;

/// <summary>
/// What one command accepts, resolved once so that parsing is a lookup rather than a search.
/// </summary>
/// <remarks>
/// <para>
/// A descriptor says what a command declares; a syntax says what the command will actually answer
/// to. The difference is the host's global options, the <c>no-</c> forms of negatable flags, and
/// aliases — all of which have to be folded into one lookup before an argument list can be read
/// left to right.
/// </para>
/// <para>
/// Resolving never throws. A command whose own option collides with a global one keeps its own and
/// the collision is reported in <see cref="Diagnostics"/>, for the same reason catalog conflicts
/// are reported rather than thrown: the two declarations come from parties who never met, and one
/// of them must not be able to make the other unusable.
/// </para>
/// </remarks>
public sealed class CommandSyntax
{
    private static readonly Dictionary<string, LongForm> EmptyLongForms = new(StringComparer.Ordinal);
    private static readonly Dictionary<char, OptionDescriptor> EmptyShortForms = new();

    private readonly Dictionary<string, LongForm> _longForms;
    private readonly Dictionary<char, OptionDescriptor> _shortForms;

    private CommandSyntax(
        CommandDescriptor command,
        ImmutableArray<OptionDescriptor> options,
        ImmutableArray<OptionDescriptor> inheritedOptions,
        ImmutableArray<OptionDescriptor> globalOptions,
        ImmutableArray<ArgumentDescriptor> arguments,
        Dictionary<string, LongForm> longForms,
        Dictionary<char, OptionDescriptor> shortForms,
        ImmutableArray<Diagnostic> diagnostics)
    {
        Command = command;
        Options = options;
        InheritedOptions = inheritedOptions;
        GlobalOptions = globalOptions;
        Arguments = arguments;
        Diagnostics = diagnostics;
        _longForms = longForms;
        _shortForms = shortForms;
    }

    /// <summary>Gets the command this syntax belongs to.</summary>
    public CommandDescriptor Command { get; }

    /// <summary>
    /// Gets every option in effect: the command's own first, then inherited recursive options, then
    /// the global ones it did not shadow.
    /// </summary>
    public ImmutableArray<OptionDescriptor> Options { get; }

    /// <summary>
    /// Gets the recursive options inherited from ancestors that survived into this command's set.
    /// </summary>
    /// <remarks>Help rendering annotates these apart from the command's own; parsing does not care.</remarks>
    public ImmutableArray<OptionDescriptor> InheritedOptions { get; }

    /// <summary>Gets the global options that survived into this command's set.</summary>
    /// <remarks>Help rendering lists these apart from the command's own; parsing does not care.</remarks>
    public ImmutableArray<OptionDescriptor> GlobalOptions { get; }

    /// <summary>Gets the positional arguments, in the order they are consumed.</summary>
    public ImmutableArray<ArgumentDescriptor> Arguments { get; }

    /// <summary>
    /// Gets the problems found while resolving, such as a command option shadowing a global one.
    /// </summary>
    /// <remarks>
    /// These concern the declarations rather than anything the user typed, so an application
    /// reports them once at start-up instead of per invocation.
    /// </remarks>
    public ImmutableArray<Diagnostic> Diagnostics { get; }

    /// <summary>
    /// Resolves what a command accepts, with no global options.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <returns>The syntax.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is <see langword="null"/>.</exception>
    public static CommandSyntax Create(CommandDescriptor command) => Create(command, null);

    /// <summary>
    /// Resolves what a command accepts, including the global options.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="options">The parser options carrying <see cref="ParserOptions.GlobalOptions"/>.</param>
    /// <returns>The syntax.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is <see langword="null"/>.</exception>
    public static CommandSyntax Create(CommandDescriptor command, ParserOptions? options)
        => Create(command, options, inheritedOptions: []);

    /// <summary>
    /// Resolves what a command accepts, including recursive options inherited from its ancestors
    /// and the host's global options.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <param name="options">The parser options carrying <see cref="ParserOptions.GlobalOptions"/>.</param>
    /// <param name="inheritedOptions">
    /// Recursive options inherited from ancestors, nearest ancestor first. A local or nearer
    /// declaration wins over a farther one.
    /// </param>
    /// <returns>The syntax.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is <see langword="null"/>.</exception>
    public static CommandSyntax Create(
        CommandDescriptor command,
        ParserOptions? options,
        ImmutableArray<OptionDescriptor> inheritedOptions)
    {
        ArgumentNullException.ThrowIfNull(command);

        var globals = (options ?? ParserOptions.Default).GlobalOptions;
        var inherited = inheritedOptions.IsDefault ? [] : inheritedOptions;
        ImmutableArray<Diagnostic>.Builder? diagnostics = null;
        var arguments = FilterArguments(command.Arguments, ref diagnostics);

        if (command.Options.IsEmpty && inherited.IsEmpty && globals.IsEmpty)
        {
            return new CommandSyntax(
                command,
                ImmutableArray<OptionDescriptor>.Empty,
                ImmutableArray<OptionDescriptor>.Empty,
                ImmutableArray<OptionDescriptor>.Empty,
                arguments,
                EmptyLongForms,
                EmptyShortForms,
                diagnostics?.ToImmutable() ?? []);
        }

        var longForms = new Dictionary<string, LongForm>(
            command.Options.Length + inherited.Length + globals.Length, StringComparer.Ordinal);
        Dictionary<char, OptionDescriptor>? shortForms = null;
        var effective = ImmutableArray.CreateBuilder<OptionDescriptor>(
            command.Options.Length + inherited.Length + globals.Length);
        ImmutableArray<OptionDescriptor>.Builder? acceptedInherited = null;
        ImmutableArray<OptionDescriptor>.Builder? acceptedGlobals = null;

        foreach (var option in command.Options)
        {
            if (option is null)
            {
                AddInvalid(ref diagnostics, "A command contains a null option declaration; it was ignored.");
                continue;
            }

            // A command declaring the same option twice was rejected at registration; if one gets
            // here anyway, the first wins silently rather than the parse becoming unpredictable.
            if (Add(option, longForms, ref shortForms, ref diagnostics, isGlobal: false, isInherited: false))
            {
                effective.Add(option);
            }
        }

        foreach (var inheritedOption in inherited)
        {
            if (inheritedOption is null)
            {
                AddInvalid(ref diagnostics, "An inherited recursive option declaration was null; it was ignored.");
                continue;
            }

            if (Add(inheritedOption, longForms, ref shortForms, ref diagnostics, isGlobal: false, isInherited: true))
            {
                effective.Add(inheritedOption);
                (acceptedInherited ??= ImmutableArray.CreateBuilder<OptionDescriptor>(inherited.Length))
                    .Add(inheritedOption);
            }
        }

        foreach (var global in globals)
        {
            if (global is null)
            {
                AddInvalid(ref diagnostics, "A global option declaration was null; it was ignored.");
                continue;
            }

            if (Add(global, longForms, ref shortForms, ref diagnostics, isGlobal: true, isInherited: false))
            {
                effective.Add(global);
                (acceptedGlobals ??= ImmutableArray.CreateBuilder<OptionDescriptor>(globals.Length)).Add(global);
            }
        }

        return new CommandSyntax(
            command,
            effective.ToImmutable(),
            acceptedInherited?.ToImmutable() ?? [],
            acceptedGlobals?.ToImmutable() ?? [],
            arguments,
            longForms,
            shortForms ?? EmptyShortForms,
            diagnostics?.ToImmutable() ?? []);
    }

    /// <summary>
    /// Finds the option a long form names.
    /// </summary>
    /// <param name="typed">The name as typed, without the leading dashes and without a value.</param>
    /// <param name="allowAbbreviation">Whether an unambiguous prefix counts.</param>
    /// <param name="form">The resolved form.</param>
    /// <param name="candidates">The competing spellings when the result is ambiguous.</param>
    /// <returns>What the lookup found.</returns>
    internal LongResolution ResolveLong(
        string typed,
        bool allowAbbreviation,
        out LongForm form,
        out ImmutableArray<string> candidates)
    {
        candidates = [];

        if (_longForms.TryGetValue(typed, out form))
        {
            return LongResolution.Matched;
        }

        if (!allowAbbreviation || typed.Length == 0)
        {
            return LongResolution.NotFound;
        }

        var matches = new List<string>();

        foreach (var (name, _) in _longForms)
        {
            if (name.StartsWith(typed, StringComparison.Ordinal))
            {
                matches.Add(name);
            }
        }

        if (matches.Count == 0)
        {
            return LongResolution.NotFound;
        }

        if (matches.Count > 1)
        {
            // Several spellings of one option are not an ambiguity: --colour aliasing --color
            // leaves --col meaning exactly one thing, and refusing it would be pedantry.
            var first = _longForms[matches[0]];

            foreach (var name in matches)
            {
                var other = _longForms[name];

                if (!ReferenceEquals(other.Option, first.Option) || other.Negated != first.Negated)
                {
                    matches.Sort(StringComparer.Ordinal);
                    candidates = [.. matches];

                    return LongResolution.Ambiguous;
                }
            }
        }

        form = _longForms[matches[0]];

        return LongResolution.Matched;
    }

    /// <summary>
    /// Finds the option a short letter names.
    /// </summary>
    /// <param name="letter">The letter, without the leading dash.</param>
    /// <param name="option">The option.</param>
    /// <returns><see langword="true"/> if the letter is declared.</returns>
    internal bool TryResolveShort(char letter, [NotNullWhen(true)] out OptionDescriptor? option)
        => _shortForms.TryGetValue(letter, out option);

    /// <summary>
    /// Finds the option a long spelling names, as the parser would.
    /// </summary>
    /// <param name="typed">The name as typed, without the leading dashes and without a value.</param>
    /// <param name="allowAbbreviation">Whether an unambiguous prefix counts, as GNU allows.</param>
    /// <returns>What the lookup found.</returns>
    /// <remarks>
    /// The public face of the resolution the parser performs, for a caller that has to answer the
    /// same question outside a parse: completion asking what <c>--ou</c> would mean here, a shell
    /// tool explaining a command line, a GUI labelling a field. It is the parser's own table, so
    /// an answer here and the parser's answer cannot drift apart.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="typed"/> is <see langword="null"/>.</exception>
    public OptionLookup ResolveLong(string typed, bool allowAbbreviation = true)
    {
        ArgumentNullException.ThrowIfNull(typed);

        return ResolveLong(typed, allowAbbreviation, out var form, out var candidates) switch
        {
            LongResolution.Matched => new OptionLookup(form.Option, form.Negated, []),
            LongResolution.Ambiguous => new OptionLookup(null, Negated: false, candidates),
            _ => default,
        };
    }

    /// <summary>
    /// Finds the option a short letter names.
    /// </summary>
    /// <param name="letter">The letter, without the leading dash.</param>
    /// <returns>The option, or <see langword="null"/> when the letter is not declared.</returns>
    public OptionDescriptor? ResolveShort(char letter)
        => _shortForms.TryGetValue(letter, out var option) ? option : null;

    /// <summary>
    /// Determines whether an option token leaves the following argument to be its value, and if so
    /// which option is waiting for it.
    /// </summary>
    /// <param name="token">The token, dashes included.</param>
    /// <param name="allowAbbreviation">Whether an unambiguous long-option prefix counts.</param>
    /// <returns>
    /// The option the next argument belongs to, or <see langword="null"/> when the next argument
    /// stands on its own.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The one question that has to be answered before an argument list can be understood at all:
    /// in <c>--output out build</c>, whether <c>build</c> is a command or the value of
    /// <c>--output</c>. Routing asks it to know what to step over, completion asks it to know
    /// whether to offer values or option names, and the parser answers it by doing it. All three
    /// ask here, against the one resolved table, because an answer that differs between them is a
    /// command line that means one thing while it is being routed and another while it is being
    /// read.
    /// </para>
    /// <para>
    /// Only a <em>required</em> value is taken from the following argument: an optional one must be
    /// attached with <c>=</c>, so <c>--pager build</c> keeps naming the build command. A negated
    /// form takes nothing, an ambiguous abbreviation takes nothing rather than guessing which
    /// option it was, and neither does a spelling nobody declares — leaving the token where it is
    /// lets it be reported as what it is.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="token"/> is <see langword="null"/>.</exception>
    public OptionDescriptor? PendingValueOption(string token, bool allowAbbreviation = true)
    {
        ArgumentNullException.ThrowIfNull(token);

        if (token.Length < 2 || token[0] != '-')
        {
            return null;
        }

        if (token[1] == '-')
        {
            var body = token[2..];

            // `--name=value` carries its own value, and a bare `--` ends the options.
            if (body.Length == 0 || body.Contains('=', StringComparison.Ordinal))
            {
                return null;
            }

            return ResolveLong(body, allowAbbreviation, out var form, out _) == LongResolution.Matched
                && !form.Negated
                && form.Option.Arity.IsValueRequired
                    ? form.Option
                    : null;
        }

        for (var position = 1; position < token.Length; position++)
        {
            if (!_shortForms.TryGetValue(token[position], out var option))
            {
                // The parser abandons the rest of the cluster here, because without knowing whether
                // the unknown letter took a value nothing after it can be read honestly. It does
                // not reach for the next argument either, so neither does this.
                return null;
            }

            if (option.Arity.IsFlag)
            {
                continue;
            }

            // Only the last letter of a cluster can reach forward: anything following a
            // value-taking letter is already the value, as in `-ovalue`.
            return position == token.Length - 1 && option.Arity.IsValueRequired ? option : null;
        }

        return null;
    }

    /// <summary>
    /// Determines whether a token has the shape of an option rather than an operand.
    /// </summary>
    /// <remarks>
    /// Shared by the argument parser and the router so a multi-value option consumes the same
    /// number of following tokens while routing and while parsing.
    /// </remarks>
    internal static bool LooksLikeOption(string text) => text.Length >= 2 && text[0] == '-';

    /// <summary>
    /// Gets the long forms an unknown option could be compared against, hidden ones excluded.
    /// </summary>
    /// <returns>The advertised long forms.</returns>
    internal List<string> AdvertisedLongForms()
    {
        var names = new List<string>(_longForms.Count);

        foreach (var (name, form) in _longForms)
        {
            if (!form.Option.Hidden)
            {
                names.Add(name);
            }
        }

        return names;
    }

    /// <summary>
    /// Collects the subcommand names worth suggesting when a token was meant to be one.
    /// </summary>
    /// <returns>The children's names, hidden ones left out.</returns>
    /// <remarks>
    /// Aliases are omitted for the same reason short options are: a suggestion is read as the
    /// spelling to learn, and the canonical name is the one worth learning. Shadowed children are
    /// missing entirely rather than offered under their qualified name, because a descriptor cannot
    /// carry two subcommands of the same name and so never sees them — the router, which walks the
    /// catalog instead, does better.
    /// </remarks>
    internal List<string> AdvertisedSubcommands()
    {
        var subcommands = Command.Subcommands;
        var names = new List<string>(subcommands.Length);

        foreach (var subcommand in subcommands)
        {
            if (subcommand is not null && subcommand.Visibility != CommandVisibility.Hidden)
            {
                names.Add(subcommand.Name);
            }
        }

        return names;
    }

    private static ImmutableArray<ArgumentDescriptor> FilterArguments(
        ImmutableArray<ArgumentDescriptor> arguments,
        ref ImmutableArray<Diagnostic>.Builder? diagnostics)
    {
        if (arguments.IsEmpty)
        {
            return [];
        }

        var sawNull = false;

        foreach (var argument in arguments)
        {
            if (argument is null)
            {
                sawNull = true;
                break;
            }
        }

        if (!sawNull)
        {
            return arguments;
        }

        AddInvalid(ref diagnostics, "A command contains a null argument declaration; it was ignored.");

        var filtered = ImmutableArray.CreateBuilder<ArgumentDescriptor>(arguments.Length);

        foreach (var argument in arguments)
        {
            if (argument is not null)
            {
                filtered.Add(argument);
            }
        }

        return filtered.ToImmutable();
    }

    private static void AddInvalid(
        ref ImmutableArray<Diagnostic>.Builder? diagnostics,
        string message)
        => (diagnostics ??= ImmutableArray.CreateBuilder<Diagnostic>()).Add(
            Diagnostic.Error(DiagnosticCodes.InvalidDescriptor, message));

    private static bool Add(
        OptionDescriptor option,
        Dictionary<string, LongForm> longForms,
        ref Dictionary<char, OptionDescriptor>? shortForms,
        ref ImmutableArray<Diagnostic>.Builder? diagnostics,
        bool isGlobal,
        bool isInherited)
    {
        if (string.IsNullOrEmpty(option.Name))
        {
            AddInvalid(ref diagnostics, "An option without a name was ignored.");
            return false;
        }

        if (longForms.ContainsKey(option.Name))
        {
            if (isGlobal)
            {
                (diagnostics ??= ImmutableArray.CreateBuilder<Diagnostic>()).Add(Diagnostic.Warning(
                    DiagnosticCodes.ShadowedGlobalOption,
                    $"'--{option.Name}' is declared globally as well as by the command or an inherited " +
                    "recursive option. The more specific declaration is used and the global one is not " +
                    "available here.",
                    option.Name));
            }
            // An inherited recursive option that a descendant redeclares is an intentional
            // override of the ancestor's default, not a conflict between independent parties:
            // the nearest declaration simply wins.
            return false;
        }

        longForms[option.Name] = new LongForm(option, Negated: false);

        foreach (var alias in option.Aliases)
        {
            // An alias never displaces a name: a plugin adding one must not be able to redirect an
            // option somebody else declared.
            if (!string.IsNullOrEmpty(alias))
            {
                _ = longForms.TryAdd(alias, new LongForm(option, Negated: false));
            }
        }

        if (option.SupportsNegation)
        {
            _ = longForms.TryAdd(option.GetNegatedName(), new LongForm(option, Negated: true));
        }

        if (option.Short is { } letter)
        {
            shortForms ??= new Dictionary<char, OptionDescriptor>();
            _ = shortForms.TryAdd(letter, option);
        }

        return true;
    }

    /// <summary>
    /// One spelling an option answers to.
    /// </summary>
    /// <param name="Option">The option.</param>
    /// <param name="Negated">Whether this spelling is the <c>no-</c> form, which clears the flag.</param>
    internal readonly record struct LongForm(OptionDescriptor Option, bool Negated);

    /// <summary>What a long-form lookup found.</summary>
    internal enum LongResolution
    {
        /// <summary>Nothing is spelled that way.</summary>
        NotFound = 0,

        /// <summary>Exactly one option is.</summary>
        Matched = 1,

        /// <summary>An abbreviation that more than one option answers to.</summary>
        Ambiguous = 2,
    }
}

/// <summary>
/// What resolving a long option spelling found.
/// </summary>
/// <param name="Option">The option, or <see langword="null"/> when nothing matched.</param>
/// <param name="Negated">Whether the spelling was the <c>no-</c> form, which clears the flag.</param>
/// <param name="Candidates">
/// The competing spellings when an abbreviation was ambiguous; empty otherwise.
/// </param>
/// <remarks>
/// Three outcomes in one value rather than a bool and two out parameters: not found, matched, and
/// ambiguous are genuinely different answers, and the third carries data the caller needs in order
/// to say which spellings collided.
/// </remarks>
public readonly record struct OptionLookup(
    OptionDescriptor? Option,
    bool Negated,
    ImmutableArray<string> Candidates)
{
    /// <summary>Gets a value indicating whether exactly one option answers to the spelling.</summary>
    public bool IsMatch => Option is not null;

    /// <summary>Gets a value indicating whether more than one option answers to the abbreviation.</summary>
    public bool IsAmbiguous => !Candidates.IsDefaultOrEmpty;
}
