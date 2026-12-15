using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Reads an argument list against one command's syntax.
/// </summary>
/// <remarks>
/// <para>
/// A pure function: same descriptor and same arguments, same result, with no environment read and
/// nothing executed. Everything that needs the outside world — defaults from environment
/// variables, configuration, type conversion — happens afterwards, over the result.
/// </para>
/// <para>
/// The conventions implemented here are POSIX Utility Syntax Guidelines 1-13 plus the GNU long
/// option extensions, and the deviations are deliberate and documented rather than accidental.
/// The behaviour of every rule is pinned by the conformance test suite, because a CLI framework
/// that parses <em>almost</em> like every other tool is worse than one that says how it parses.
/// </para>
/// </remarks>
public static class ArgumentParser
{
    /// <summary>
    /// Parses arguments against a command.
    /// </summary>
    /// <param name="command">The command to parse against.</param>
    /// <param name="arguments">The arguments, with any command names already removed.</param>
    /// <param name="options">How to parse, or <see langword="null"/> for the defaults.</param>
    /// <returns>The result, including anything wrong with the line.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="command"/> or <paramref name="arguments"/> is <see langword="null"/>.
    /// </exception>
    public static ParseResult Parse(
        CommandDescriptor command,
        IReadOnlyList<string> arguments,
        ParserOptions? options)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(arguments);

        var effective = options ?? ParserOptions.Default;

        return Parse(CommandSyntax.Create(command, effective), InputToken.From(arguments), effective);
    }

    /// <summary>
    /// Parses arguments against a command, with the default parser options.
    /// </summary>
    /// <param name="command">The command to parse against.</param>
    /// <param name="arguments">The arguments, with any command names already removed.</param>
    /// <returns>The result, including anything wrong with the line.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="command"/> or <paramref name="arguments"/> is <see langword="null"/>.
    /// </exception>
    public static ParseResult Parse(CommandDescriptor command, IReadOnlyList<string> arguments)
        => Parse(command, arguments, options: null);

    /// <summary>
    /// Parses tokens against an already-resolved syntax.
    /// </summary>
    /// <param name="syntax">What the command accepts.</param>
    /// <param name="tokens">The tokens left after routing, carrying their original indices.</param>
    /// <param name="options">How to parse, or <see langword="null"/> for the defaults.</param>
    /// <returns>The result, including anything wrong with the line.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="syntax"/> is <see langword="null"/>.</exception>
    /// <remarks>
    /// The overload an application uses: the syntax is resolved once per command rather than per
    /// invocation, and the token indices survive routing so that diagnostics can still point at
    /// the argument the user typed.
    /// </remarks>
    public static ParseResult Parse(
        CommandSyntax syntax,
        ImmutableArray<InputToken> tokens,
        ParserOptions? options)
    {
        ArgumentNullException.ThrowIfNull(syntax);

        return new Reader(syntax, tokens.IsDefault ? [] : tokens, options ?? ParserOptions.Default).Run();
    }

    /// <summary>
    /// Parses tokens against an already-resolved syntax, with the default parser options.
    /// </summary>
    /// <param name="syntax">What the command accepts.</param>
    /// <param name="tokens">The tokens left after routing, carrying their original indices.</param>
    /// <returns>The result, including anything wrong with the line.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="syntax"/> is <see langword="null"/>.</exception>
    public static ParseResult Parse(CommandSyntax syntax, ImmutableArray<InputToken> tokens)
        => Parse(syntax, tokens, options: null);

    /// <summary>
    /// One left-to-right pass over the tokens.
    /// </summary>
    private ref struct Reader(CommandSyntax syntax, ImmutableArray<InputToken> tokens, ParserOptions options)
    {
        private List<OptionState>? _order;
        private List<ParsedValue>? _operands;
        private List<int>? _operandOrders;
        private List<(int Order, InputToken Token)>? _unparsed;
        private List<Diagnostic>? _diagnostics;

        private int _index;
        private int _tokenPosition;
        private bool _optionsEnded;
        private bool _separatorSeen;
        private int _operandsBeforeSeparator;

        private int OperandCount => _operands?.Count ?? 0;

        internal ParseResult Run()
        {
            for (_index = 0; _index < tokens.Length; _index++)
            {
                _tokenPosition = _index;
                var token = tokens[_index];
                var text = token.Text;

                if (_optionsEnded)
                {
                    Operand(token);
                    continue;
                }

                // Guideline 10: the first `--` is not an operand, and everything after it is.
                if (string.Equals(text, "--", StringComparison.Ordinal))
                {
                    _optionsEnded = true;
                    _separatorSeen = true;
                    _operandsBeforeSeparator = OperandCount;
                    continue;
                }

                if (text.Length >= 2 && text[0] == '-' && text[1] == '-')
                {
                    ReadLong(token);
                    continue;
                }

                // A lone `-` is an operand by long convention, naming standard input.
                if (text.Length >= 2 && text[0] == '-')
                {
                    ReadShort(token);
                    continue;
                }

                Operand(token);

                if (options.PosixlyCorrect)
                {
                    _optionsEnded = true;
                }
            }

            ImmutableArray<ParsedOption> parsedOptions;

            if (_order is null)
            {
                parsedOptions = [];
            }
            else
            {
                var builder = ImmutableArray.CreateBuilder<ParsedOption>(_order.Count);

                foreach (var state in _order)
                {
                    builder.Add(state.ToParsedOption());
                }

                parsedOptions = builder.ToImmutable();
            }

            var parsedArguments = BindOperands();
            var unparsed = BuildUnparsed();

            return new ParseResult(
                syntax,
                parsedOptions,
                parsedArguments,
                unparsed,
                _diagnostics is null ? [] : [.. _diagnostics]);
        }

        private void AddDiagnostic(Diagnostic diagnostic)
            => (_diagnostics ??= []).Add(diagnostic);

        private void AddUnparsed(int order, InputToken token)
            => (_unparsed ??= []).Add((order, token));

        private ImmutableArray<string> BuildUnparsed()
        {
            if (_unparsed is null || _unparsed.Count == 0)
            {
                return [];
            }

            if (_unparsed.Count == 1)
            {
                return ImmutableArray.Create(_unparsed[0].Token.Text);
            }

            var entries = _unparsed.ToArray();

            if (syntax.Command.AllowUnmatchedTokens)
            {
                // Unmatched operands are discovered after the scan while `--` tails are collected
                // during it; ordering by the token's position restores the line's original order.
                Array.Sort(entries, static (left, right) => left.Order.CompareTo(right.Order));
            }

            var result = ImmutableArray.CreateBuilder<string>(entries.Length);

            foreach (var entry in entries)
            {
                result.Add(entry.Token.Text);
            }

            return result.ToImmutable();
        }

        private void Operand(InputToken token)
        {
            (_operands ??= []).Add(new ParsedValue(token.Text, token.Index));
            (_operandOrders ??= []).Add(_tokenPosition);

            if (_separatorSeen)
            {
                AddUnparsed(_tokenPosition, token);
            }
        }

        private void ReadLong(InputToken token)
        {
            var body = token.Text[2..];
            string? inline = null;
            var separator = body.IndexOf('=', StringComparison.Ordinal);

            if (separator >= 0)
            {
                inline = body[(separator + 1)..];
                body = body[..separator];
            }

            var spelled = "--" + body;

            switch (syntax.ResolveLong(body, options.AllowAbbreviations, out var form, out var candidates))
            {
                case CommandSyntax.LongResolution.NotFound:
                    if (syntax.Command.AllowUnmatchedTokens)
                    {
                        AddUnparsed(_tokenPosition, token);
                        return;
                    }

                    AddDiagnostic(new Diagnostic
                    {
                        Code = DiagnosticCodes.UnknownOption,
                        Severity = DiagnosticSeverity.Error,
                        Message = $"Unknown option '{spelled}'.",
                        Target = body,
                        TokenIndex = token.Index,
                        Suggestions = LongSuggestions(body),
                    });

                    return;

                case CommandSyntax.LongResolution.Ambiguous:
                    AddDiagnostic(new Diagnostic
                    {
                        Code = DiagnosticCodes.AmbiguousOption,
                        Severity = DiagnosticSeverity.Error,
                        Message = $"Option '{spelled}' is ambiguous.",
                        Target = body,
                        TokenIndex = token.Index,
                        Suggestions = Dashed(candidates),
                    });

                    return;

                default:
                    break;
            }

            var option = form.Option;

            if (form.Negated || option.Arity.IsFlag)
            {
                if (inline is not null)
                {
                    AddDiagnostic(Diagnostic.Error(
                        DiagnosticCodes.UnexpectedOptionValue,
                        $"Option '{spelled}' does not take a value.",
                        option.Name,
                        token.Index));

                    return;
                }

                Record(option, spelled, token.Index, form.Negated, []);

                return;
            }

            if (inline is not null)
            {
                // `--jobs=` gives an empty value rather than no value: the user said something, and
                // silently reading the next argument instead would be a surprising way to help.
                RequireMinimum(option, 1, spelled, token.Index);
                Record(option, spelled, token.Index, negated: false,
                    ImmutableArray.Create(new ParsedValue(inline, token.Index)));
                return;
            }

            if (option.Arity.IsValueRequired)
            {
                if (!TryTakeNext(out var value))
                {
                    AddDiagnostic(Diagnostic.Error(
                        DiagnosticCodes.MissingOptionValue,
                        $"Option '{spelled}' requires a value.",
                        option.Name,
                        token.Index));

                    Record(option, spelled, token.Index, negated: false, []);

                    return;
                }

                if (option.Arity.MaxValues == 1)
                {
                    Record(option, spelled, token.Index, negated: false, ImmutableArray.Create(value));
                    return;
                }

                var values = ImmutableArray.CreateBuilder<ParsedValue>();
                values.Add(value);
                TakeAdditionalValues(option, values);

                RequireMinimum(option, values.Count, spelled, token.Index);
                Record(option, spelled, token.Index, negated: false, values.ToImmutable());
                return;
            }

            // An optional value must be attached (`--pager=always`), never taken from the next
            // argument: `--pager build` has to keep meaning the build command.
            Record(option, spelled, token.Index, negated: false, []);
        }

        private void ReadShort(InputToken token)
        {
            var body = token.Text[1..];

            for (var position = 0; position < body.Length; position++)
            {
                var letter = body[position];

                if (!syntax.TryResolveShort(letter, out var option))
                {
                    if (syntax.Command.AllowUnmatchedTokens)
                    {
                        // Known flags earlier in the bundle have already been recorded; carry the
                        // unread remainder as the unmatched token the user actually typed.
                        AddUnparsed(_tokenPosition, new InputToken(token.Index, "-" + body[position..]));
                        return;
                    }

                    // A short option is ASCII, but the user can type any scalar. Reporting half of
                    // a surrogate pair produces a string that is not valid UTF-16: it reaches the
                    // terminal as a replacement character and can make a JSON envelope lie about
                    // what was typed. Report the whole scalar, or escape an unpaired surrogate.
                    var display = char.IsHighSurrogate(letter)
                        && position + 1 < body.Length
                        && char.IsLowSurrogate(body[position + 1])
                            ? body.Substring(position, 2)
                            : char.IsSurrogate(letter)
                                ? $"\\u{(int)letter:X4}"
                                : letter.ToString();

                    AddDiagnostic(Diagnostic.Error(
                        DiagnosticCodes.UnknownOption,
                        $"Unknown option '-{display}'.",
                        display,
                        token.Index));

                    // The rest of the cluster is abandoned: without knowing whether the unknown
                    // letter took a value, whatever follows it cannot be read honestly.
                    return;
                }

                var spelled = "-" + letter;

                if (option.Arity.IsFlag)
                {
                    Record(option, spelled, token.Index, negated: false, []);
                    continue;
                }

                var rest = body[(position + 1)..];

                if (rest.Length > 0)
                {
                    // The exception to Guideline 6, as getopt() implements it: an option-argument
                    // may be adjacent to its option character, which is why `-ovalue` works and
                    // `-o=value` yields `=value`.
                    RequireMinimum(option, 1, spelled, token.Index);
                    Record(option, spelled, token.Index, negated: false,
                        ImmutableArray.Create(new ParsedValue(rest, token.Index)));
                    return;
                }

                if (option.Arity.IsValueRequired)
                {
                    if (!TryTakeNext(out var value))
                    {
                        AddDiagnostic(Diagnostic.Error(
                            DiagnosticCodes.MissingOptionValue,
                            $"Option '{spelled}' requires a value.",
                            option.Name,
                            token.Index));

                        Record(option, spelled, token.Index, negated: false, []);

                        return;
                    }

                    if (option.Arity.MaxValues == 1)
                    {
                        Record(option, spelled, token.Index, negated: false, ImmutableArray.Create(value));
                        return;
                    }

                    var values = ImmutableArray.CreateBuilder<ParsedValue>();
                    values.Add(value);
                    TakeAdditionalValues(option, values);

                    RequireMinimum(option, values.Count, spelled, token.Index);
                    Record(option, spelled, token.Index, negated: false, values.ToImmutable());
                    return;
                }

                Record(option, spelled, token.Index, negated: false, []);
                return;
            }
        }

        /// <summary>
        /// Reports an occurrence that supplied fewer values than its arity requires.
        /// </summary>
        /// <remarks>
        /// The parser collects values from an attached form, a following token, and the additional
        /// tokens a variadic option may take. Each path can leave the occurrence short; checking
        /// the final count once means every spelling gets the same answer.
        /// </remarks>
        private void RequireMinimum(
            OptionDescriptor option,
            int count,
            string spelled,
            int tokenIndex)
        {
            var minimum = option.Arity.MinValues;

            if (count >= minimum)
            {
                return;
            }

            AddDiagnostic(Diagnostic.Error(
                DiagnosticCodes.MissingOptionValue,
                minimum == 1
                    ? $"Option '{spelled}' requires a value."
                    : $"Option '{spelled}' requires at least {minimum} values; only {count} were given.",
                option.Name,
                tokenIndex));
        }

        /// <summary>
        /// Consumes the next argument as a value, whatever it looks like.
        /// </summary>
        /// <param name="value">The value.</param>
        /// <returns><see langword="false"/> when the line has run out.</returns>
        /// <remarks>
        /// A required value swallows the next argument even when it starts with a dash, as
        /// <c>getopt</c> does. It means <c>--output --json</c> sets the output to <c>--json</c>
        /// rather than silently losing the option, and a shell script that produced an empty
        /// variable gets a type error about a value it can see instead of a mystery.
        /// </remarks>
        private bool TryTakeNext(out ParsedValue value)
        {
            if (_index + 1 >= tokens.Length)
            {
                value = default;
                return false;
            }

            _index++;
            var token = tokens[_index];
            value = new ParsedValue(token.Text, token.Index);

            return true;
        }

        /// <summary>
        /// Takes further values for an option that accepts more than one.
        /// </summary>
        /// <param name="option">The option.</param>
        /// <param name="values">The values collected so far.</param>
        /// <remarks>
        /// Only ever from following arguments, and only while they do not look like options, so
        /// that <c>--tag a b --verbose</c> assigns two tags and still sees the flag. An option
        /// accepting several values competes with the operands for them, which is why the
        /// single-value arities are the default and this stops at the first dash.
        /// </remarks>
        private void TakeAdditionalValues(OptionDescriptor option, ImmutableArray<ParsedValue>.Builder values)
        {
            while (values.Count < option.Arity.MaxValues && _index + 1 < tokens.Length)
            {
                var next = tokens[_index + 1];

                if (CommandSyntax.LooksLikeOption(next.Text))
                {
                    return;
                }

                _index++;
                values.Add(new ParsedValue(next.Text, next.Index));
            }
        }

        private void Record(
            OptionDescriptor option,
            string spelled,
            int tokenIndex,
            bool negated,
            ImmutableArray<ParsedValue> values)
        {
            var order = _order ??= [];
            OptionState? state = null;

            foreach (var candidate in order)
            {
                if (string.Equals(candidate.Descriptor.Name, option.Name, StringComparison.Ordinal))
                {
                    state = candidate;
                    break;
                }
            }

            if (state is null)
            {
                state = new OptionState(option);
                order.Add(state);
            }
            else if (!option.Repeatable && options.StrictRepeats)
            {
                AddDiagnostic(Diagnostic.Error(
                    DiagnosticCodes.RepeatedOption,
                    $"Option '{spelled}' may be given only once.",
                    option.Name,
                    tokenIndex));
            }

            state.Add(new OptionOccurrence(spelled, tokenIndex, negated, values));
        }

        /// <summary>
        /// Hands the operands to the positional arguments, in order.
        /// </summary>
        /// <returns>The arguments that received something.</returns>
        /// <remarks>
        /// Two passes in one loop: every argument first takes what it requires, and only what is
        /// left over is handed out greedily. That is what makes <c>move a b dest</c> give
        /// <c>dest</c> to the last argument instead of to the variadic one, and what makes a short
        /// line blame the argument that went without rather than the one before it.
        /// </remarks>
        private ImmutableArray<ParsedArgument> BindOperands()
        {
            var arguments = syntax.Arguments;
            var operands = _operands;
            var count = operands?.Count ?? 0;

            if (arguments.IsEmpty)
            {
                if (count > 0)
                {
                    ReportExcess(0);
                }

                return [];
            }

            ImmutableArray<ParsedArgument>.Builder? bound = null;
            ParsedArgument? singleBound = null;
            long required = 0;

            foreach (var argument in arguments)
            {
                required += argument.Arity.MinValues;
            }

            var surplus = Math.Max(0, count - required);
            var position = 0;

            foreach (var argument in arguments)
            {
                var remaining = count - position;
                var take = Math.Min(argument.Arity.MinValues, remaining);
                var extra = (int)Math.Min(Math.Min(argument.Arity.MaxValues - take, surplus), remaining - take);

                take += extra;
                surplus -= extra;

                if (take > 0)
                {
                    ImmutableArray<ParsedValue> values;

                    if (take == 1)
                    {
                        values = ImmutableArray.Create(operands![position]);
                    }
                    else
                    {
                        var builder = ImmutableArray.CreateBuilder<ParsedValue>(take);

                        for (var offset = 0; offset < take; offset++)
                        {
                            builder.Add(operands![position + offset]);
                        }

                        values = builder.ToImmutable();
                    }

                    var parsedArgument = new ParsedArgument(argument, values);

                    if (bound is not null)
                    {
                        bound.Add(parsedArgument);
                    }
                    else if (singleBound is null)
                    {
                        singleBound = parsedArgument;
                    }
                    else
                    {
                        bound = ImmutableArray.CreateBuilder<ParsedArgument>(arguments.Length);
                        bound.Add(singleBound);
                        bound.Add(parsedArgument);
                    }

                    position += take;
                }

                if (take < argument.Arity.MinValues)
                {
                    AddDiagnostic(Diagnostic.Error(
                        DiagnosticCodes.MissingRequiredArgument,
                        $"Missing required argument <{argument.GetValueName()}>.",
                        argument.Name));
                }
            }

            if (position < count)
            {
                ReportExcess(position);
            }

            if (bound is not null)
            {
                return bound.ToImmutable();
            }

            return singleBound is null ? [] : ImmutableArray.Create(singleBound);
        }

        private void ReportExcess(int position)
        {
            var operands = _operands;

            if (operands is null)
            {
                return;
            }

            // Operands after `--` are carried in UnparsedTokens instead of being rejected: the
            // separator is the user saying the tail is not this command's business, and a command
            // that forwards it needs it intact. Excess before the separator is a mistake.
            var limit = _separatorSeen ? _operandsBeforeSeparator : operands.Count;

            if (position >= limit)
            {
                return;
            }

            if (syntax.Command.AllowUnmatchedTokens)
            {
                var orders = _operandOrders!;

                for (var index = position; index < limit; index++)
                {
                    AddUnparsed(orders[index], new InputToken(operands[index].TokenIndex, operands[index].Text));
                }

                return;
            }

            var first = operands[position];

            // A command that dispatches to subcommands and declares no operands of its own has
            // nowhere to put a bare token, so the user was naming a subcommand and misspelled it.
            // "Unexpected argument" blames the token for existing; naming the miss lets the
            // did-you-mean list answer the question actually being asked. The operands guard is
            // what keeps this from stealing a mounted child's parent's operand: a command that
            // declares both is reading the token as a value, and the router agreed when it stopped
            // walking. Only the first token is reported — the rest are consequences of one mistake,
            // not separate ones.
            if (syntax.Command.HasSubcommands && syntax.Arguments.IsEmpty)
            {
                AddDiagnostic(new Diagnostic
                {
                    Code = DiagnosticCodes.UnknownCommand,
                    Severity = DiagnosticSeverity.Error,
                    Message = $"'{first.Text}' is not a {syntax.Command.Name} command.",
                    Target = first.Text,
                    TokenIndex = first.TokenIndex,
                    Suggestions = SubcommandSuggestions(first.Text),
                });

                return;
            }

            var excess = limit - position;

            AddDiagnostic(Diagnostic.Error(
                DiagnosticCodes.TooManyArguments,
                excess == 1
                    ? $"Unexpected argument '{first.Text}'."
                    : $"Unexpected argument '{first.Text}' and {excess - 1} more.",
                null,
                first.TokenIndex));
        }

        private ImmutableArray<string> LongSuggestions(string typed)
            => options.EnableSuggestions
                ? Dashed(Suggestions.For(typed, syntax.AdvertisedLongForms(), options.MaxSuggestions))
                : [];

        private ImmutableArray<string> SubcommandSuggestions(string typed)
            => options.EnableSuggestions
                ? Suggestions.For(typed, syntax.AdvertisedSubcommands(), options.MaxSuggestions)
                : [];

        private static ImmutableArray<string> Dashed(ImmutableArray<string> names)
        {
            if (names.IsDefaultOrEmpty)
            {
                return [];
            }

            var dashed = ImmutableArray.CreateBuilder<string>(names.Length);

            foreach (var name in names)
            {
                dashed.Add("--" + name);
            }

            return dashed.ToImmutable();
        }

        /// <summary>
        /// The occurrences of one option, accumulated while reading.
        /// </summary>
        private sealed class OptionState(OptionDescriptor descriptor)
        {
            private OptionOccurrence? _first;
            private List<OptionOccurrence>? _rest;

            internal OptionDescriptor Descriptor { get; } = descriptor;

            internal void Add(OptionOccurrence occurrence)
            {
                if (_first is null)
                {
                    _first = occurrence;
                    return;
                }

                (_rest ??= []).Add(occurrence);
            }

            internal ParsedOption ToParsedOption()
            {
                if (_rest is null)
                {
                    var only = _first!;
                    return new ParsedOption(Descriptor, ImmutableArray.Create(only), only.Values);
                }

                var values = ImmutableArray.CreateBuilder<ParsedValue>();
                values.AddRange(_first!.Values);

                foreach (var occurrence in _rest)
                {
                    values.AddRange(occurrence.Values);
                }

                var occurrences = ImmutableArray.CreateBuilder<OptionOccurrence>(_rest.Count + 1);
                occurrences.Add(_first!);

                foreach (var occurrence in _rest)
                {
                    occurrences.Add(occurrence);
                }

                return new ParsedOption(
                    Descriptor,
                    occurrences.ToImmutable(),
                    values.Count == 0 ? [] : values.ToImmutable());
            }
        }
    }
}
