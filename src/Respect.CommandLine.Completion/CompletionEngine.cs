using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Works out what could come next on a command line.
/// </summary>
/// <remarks>
/// <para>
/// A pure function of the words typed and a catalog snapshot, and of nothing else: it opens no
/// files, reads no environment, and starts no process. What it returns is data, so the same
/// function serves a shell, a GUI palette, and a test.
/// </para>
/// <para>
/// Which command is being completed, which options are already present, and which operand the
/// cursor has reached are all answered by <see cref="CommandRouter"/> and
/// <see cref="ArgumentParser"/> rather than by a second implementation of the same rules. That is
/// the point: a completion that disagrees with the parser is worse than no completion, and the only
/// reliable way to agree with a parser is to be one.
/// </para>
/// </remarks>
public static class CompletionEngine
{
    // A command line that has not named a command yet still has global options, and those come
    // from ParserOptions rather than from a descriptor. A synthetic empty command is the cheapest
    // way to make the root a normal case instead of a branch in every rule.
    private static readonly CommandDescriptor Root = new()
    {
        Id = new CommandId("respect.completion.root"),
        Name = "root",
    };

    /// <summary>
    /// Completes a command line.
    /// </summary>
    /// <param name="request">The words typed and the catalog to complete against.</param>
    /// <returns>
    /// The candidates and the directives. <see cref="CompletionResult.PendingProvider"/> is set
    /// when a host-registered provider still has to be asked; <see cref="CompletionService"/> does
    /// that part.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    public static CompletionResult Complete(CompletionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var words = request.Words.IsEmpty ? [""] : request.Words;
        var current = words[^1];
        var typed = words.RemoveAt(words.Length - 1);
        var parserOptions = request.Parser ?? ParserOptions.Default;

        var route = CommandRouter.Route(request.Catalog, typed, parserOptions);

        if (route.HasErrors)
        {
            // Something already on the line does not name anything. Guessing past it would offer
            // candidates for a command the user is not running.
            return CompletionResult.Failed;
        }

        var descriptor = route.Command?.FullDescriptor ?? Root;
        var inherited = route.Command is null
            ? ImmutableArray<OptionDescriptor>.Empty
            : request.Catalog.GetRecursiveOptions(route.Command);
        var syntax = CommandSyntax.Create(descriptor, parserOptions, inherited);
        var parse = ArgumentParser.Parse(syntax, route.Remaining, parserOptions);
        var scope = new Scope(request, route, syntax, parse, current);

        // Rule 1. Everything after `--` is an operand, whatever it is spelled like.
        if (typed.IndexOf("--", StringComparer.Ordinal) >= 0)
        {
            return scope.Result(OperandItems(scope), OperandSpec(scope));
        }

        // Rule 6, ahead of the rules about dashes rather than after them. When the previous word is
        // an option that requires a value, the parser will read this word as that value even if it
        // is spelled like an option — GNU behaviour, and the parser here follows it. Offering
        // option names would contradict what is about to happen; offering the option's values is
        // right, and yields nothing when none of them starts with a dash. Nothing is the honest
        // answer to "what value of --jobs looks like --output". The question is asked of the
        // syntax, which is the same table the parser reads, so a completion cannot promise
        // something the parse will not honour.
        if (typed.Length > 0 &&
            syntax.PendingValueOption(typed[^1], parserOptions.AllowAbbreviations) is { } pending &&
            scope.Parse.TryGetOption(pending.Name, out _))
        {
            return scope.Result(ValueItems(scope, Spec.For(pending), current), Spec.For(pending));
        }

        // Rule 2. `--name=partial`: the option is settled, only its value is in question.
        if (current.StartsWith("--", StringComparison.Ordinal) && current.IndexOf('=') > 2)
        {
            var split = current.IndexOf('=');
            var lookup = syntax.ResolveLong(current[2..split], parserOptions.AllowAbbreviations);

            if (lookup.Option is not { } option || lookup.Negated)
            {
                return CompletionResult.Empty;
            }

            var valuePrefix = current[(split + 1)..];
            var spec = Spec.For(option);
            var items = ValueItems(scope, spec, valuePrefix);
            var canonicalHead = "--" + option.Name + "=";
            var typedHead = current[..(split + 1)];

            // Respelled with the canonical name, so that completing a value also finishes an
            // abbreviation: `--outp=de` becomes `--output=debug` in one keystroke. A provider is
            // asked about the value alone, and its answer is respelled the same way — see
            // CompletionResult.PendingPrefix. A directive instead tells the shell the literal
            // typed head, because the shell, not the engine, produces its candidates.
            return scope.Result(Requalify(items, canonicalHead), spec, valuePrefix, canonicalHead, typedHead);
        }

        // POSIX mode stops option parsing at the first operand. The parser has already read the
        // typed words, so its bound operands are the authority; offering an option here would
        // teach the user a line the parser reads as an operand.
        if (parserOptions.PosixlyCorrect
            && current.Length > 0 && current[0] == '-'
            && scope.Parse.Arguments.Any(argument => !argument.Values.IsEmpty))
        {
            return scope.Result(OperandItems(scope), OperandSpec(scope));
        }

        // Rule 3. A long option is being typed.
        if (current.StartsWith("--", StringComparison.Ordinal))
        {
            return scope.Result(LongItems(scope, current), null);
        }

        // Rule 4. A lone dash: everything an option could be spelled as.
        if (current == "-")
        {
            return scope.Result([.. ShortItems(scope), .. LongItems(scope, "--")], null);
        }

        // Rule 5. A short bundle.
        if (current.Length > 1 && current[0] == '-')
        {
            return BundleResult(scope, current);
        }

        // Rule 7. A subcommand, or the operand the cursor has reached. Deliberately not options:
        // `app <Tab>` should show what the program does, not a wall of dashes. Options appear as
        // soon as the user types the dash that asks for them.
        if (scope.Route.Command is null
            && scope.Request.Catalog.TryListRootCompletion(
                scope.Current, scope.Request.IncludeHidden, out var listedRoots))
        {
            return scope.Result(listedRoots, null);
        }

        var subcommands = SubcommandItems(scope);
        var operandSpec = OperandSpec(scope);

        return scope.Result([.. subcommands, .. OperandItems(scope)], operandSpec);
    }

    private static CompletionResult BundleResult(Scope scope, string current)
    {
        // `-vj4`: the letters before the value-taking one must all be flags, and everything after
        // it is already its value. The bundle is preserved as the prefix of every candidate so that
        // inserting one does not throw away the flags the user typed.
        for (var i = 1; i < current.Length; i++)
        {
            if (scope.Syntax.ResolveShort(current[i]) is not { } option)
            {
                return CompletionResult.Empty;
            }

            if (option.Arity.IsFlag)
            {
                continue;
            }

            var spec = Spec.For(option);
            var head = current[..(i + 1)];
            var word = current[(i + 1)..];
            var items = ValueItems(scope, spec, word);

            return scope.Result(Requalify(items, head), spec, word, head);
        }

        // All flags, which is a valid bundle with nothing to complete: offering more letters to
        // append would be noise, and the user can type them.
        return CompletionResult.Empty;
    }

    private static ImmutableArray<CompletionItem> LongItems(Scope scope, string prefix)
    {
        var items = ImmutableArray.CreateBuilder<CompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var option in scope.Syntax.Options)
        {
            AddLong(option);
        }

        foreach (var option in scope.Syntax.GlobalOptions)
        {
            // A global shadowed by a local declaration is not reachable here, and the shadowing is
            // already reported as a diagnostic when the syntax is built.
            AddLong(option);
        }

        return items.ToImmutable();

        void AddLong(OptionDescriptor option)
        {
            if (!scope.IsVisible(option) || !seen.Add(option.Name))
            {
                return;
            }

            // An option that cannot be given twice and has already been given is not a candidate.
            // The value of a completion is partly in what it declines to offer.
            if (!option.Repeatable && scope.Parse.TryGetOption(option.Name, out _))
            {
                return;
            }

            Offer("--" + option.Name, option.Summary);

            if (option.SupportsNegation)
            {
                Offer("--" + option.GetNegatedName(), Negation(option));
            }
        }

        void Offer(string text, string? summary)
        {
            if (text.StartsWith(prefix, StringComparison.Ordinal))
            {
                items.Add(CompletionItem.For(text, summary, CompletionItemKind.Option));
            }
        }
    }

    private static ImmutableArray<CompletionItem> ShortItems(Scope scope)
    {
        var items = ImmutableArray.CreateBuilder<CompletionItem>();
        var seen = new HashSet<char>();

        foreach (var option in scope.Syntax.Options)
        {
            AddShort(option);
        }

        foreach (var option in scope.Syntax.GlobalOptions)
        {
            AddShort(option);
        }

        return items.ToImmutable();

        void AddShort(OptionDescriptor option)
        {
            if (option.Short is not { } letter || !scope.IsVisible(option) || !seen.Add(letter))
            {
                return;
            }

            if (!option.Repeatable && scope.Parse.TryGetOption(option.Name, out _))
            {
                return;
            }

            items.Add(CompletionItem.For("-" + letter, option.Summary, CompletionItemKind.Option));
        }
    }

    private static ImmutableArray<CompletionItem> SubcommandItems(Scope scope)
    {
        var children = scope.Route.Command?.Children ?? scope.Request.Catalog.Roots;
        var items = ImmutableArray.CreateBuilder<CompletionItem>();

        foreach (var child in children)
        {
            var descriptor = child.Descriptor;

            if (descriptor.Visibility == CommandVisibility.Hidden && !scope.Request.IncludeHidden)
            {
                continue;
            }

            // Offering a shadowed command nothing at all — the older reading of the fact that its
            // bare name belongs to whoever won it — left a command a user can dispatch with no way
            // to find out it exists, since help did not list it either. It is offered under the
            // name that reaches it instead, matched against what was typed like every other
            // candidate. The colon in that name is a word-break character in bash; the generated
            // script already strips the kept fragment off every candidate, so it inserts cleanly.
            var name = child.AdvertisedName;

            if (!name.StartsWith(scope.Current, StringComparison.Ordinal))
            {
                continue;
            }

            // Aliases are not offered: a second spelling of something already in the list is noise
            // in a menu whose whole purpose is to be scanned quickly. A qualified name is not a
            // second spelling — nothing else in the list reaches that command.
            items.Add(CompletionItem.For(
                name,
                Describe(descriptor, child.IsShadowed),
                CompletionItemKind.Command));
        }

        return items.ToImmutable();
    }

    internal static CompletionItem CommandItem(
        string name,
        string? summary,
        string? deprecationMessage,
        CommandVisibility visibility,
        bool shadowed)
        => CompletionItem.For(
            name,
            DescribeListing(summary, deprecationMessage, visibility, shadowed),
            CompletionItemKind.Command);

    /// <summary>
    /// Finds the operand the cursor has reached, by asking the parser how much of the line has
    /// already been consumed.
    /// </summary>
    private static Spec? OperandSpec(Scope scope)
    {
        foreach (var argument in scope.Syntax.Arguments)
        {
            var taken = scope.Parse.TryGetArgument(argument.Name, out var parsed) ? parsed.Values.Length : 0;

            if (taken < argument.Arity.MaxValues)
            {
                return Spec.For(argument);
            }
        }

        return null;
    }

    private static ImmutableArray<CompletionItem> OperandItems(Scope scope)
        => OperandSpec(scope) is { } spec ? ValueItems(scope, spec, scope.Current) : [];

    /// <summary>
    /// Produces the candidates for one value, from the first source that has anything to say.
    /// </summary>
    private static ImmutableArray<CompletionItem> ValueItems(Scope scope, Spec spec, string prefix)
    {
        // A closed set wins over a hint: AllowedValues is the whole truth about what is accepted,
        // and a hint that disagreed with it could only mislead.
        if (!spec.AllowedValues.IsEmpty)
        {
            return Matching(spec.AllowedValues, prefix);
        }

        if (spec.Completion is { } hint)
        {
            switch (hint.Kind)
            {
                case CompletionKind.Values:
                    return Matching(hint.Values, prefix);

                // The remaining kinds are answered by somebody else — the shell, or a provider —
                // and carry no items of their own. Scope.Result turns them into directives.
                case CompletionKind.File:
                case CompletionKind.Directory:
                case CompletionKind.Command:
                case CompletionKind.Custom:
                    return [];

                default:
                    break;
            }
        }

        if (spec.ValueType.Name == ValueTypeNames.Boolean)
        {
            return Matching(["true", "false"], prefix);
        }

        _ = scope;

        return [];
    }

    private static ImmutableArray<CompletionItem> Matching(ImmutableArray<string> values, string prefix)
    {
        var items = ImmutableArray.CreateBuilder<CompletionItem>();

        foreach (var value in values)
        {
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                items.Add(CompletionItem.For(value));
            }
        }

        return items.ToImmutable();
    }

    /// <summary>Re-spells candidates so that inserting one preserves what is already typed.</summary>
    /// <summary>
    /// Respells candidates as the whole token the shell will replace.
    /// </summary>
    /// <remarks>
    /// Internal rather than private because <see cref="CompletionService"/> has to apply the same
    /// spelling to what a provider returns, and two implementations of one rule is one too many.
    /// </remarks>
    internal static ImmutableArray<CompletionItem> Requalify(ImmutableArray<CompletionItem> items, string head)
    {
        if (items.IsEmpty || head.Length == 0)
        {
            return items;
        }

        var respelled = ImmutableArray.CreateBuilder<CompletionItem>(items.Length);

        foreach (var item in items)
        {
            respelled.Add(item with { Value = head + item.Value });
        }

        return respelled.ToImmutable();
    }

    /// <summary>Describes <c>--no-x</c> in terms of what <c>--x</c> does.</summary>
    /// <remarks>
    /// A summary is an imperative phrase by convention ("Colorize output."), which negates by
    /// prefixing "Do not " and uncapitalising the first word. A first word that is not an ordinary
    /// capitalised one — an acronym, a product name — is left alone: lowercasing "SSL" would read
    /// worse than the slightly stiff sentence it saves.
    /// </remarks>
    private static string Negation(OptionDescriptor option)
    {
        if (option.Summary is not { Length: > 0 } summary)
        {
            return "The opposite of --" + option.Name + ".";
        }

        var body = summary.Length > 1 && char.IsUpper(summary[0]) && char.IsLower(summary[1])
            ? char.ToLowerInvariant(summary[0]) + summary[1..]
            : summary;

        return "Do not " + body;
    }

    /// <summary>
    /// Builds the one line a menu has room for.
    /// </summary>
    /// <remarks>
    /// Two commands with the same name usually have similar summaries — that is why they collided.
    /// Without the marker the pair reads as a duplicate entry rather than as two commands, and a
    /// menu has no second column to put it in.
    /// </remarks>
    private static string? Describe(CommandDescriptor descriptor, bool shadowed)
    {
        var text = descriptor.Visibility == CommandVisibility.Deprecated
            ? Deprecation(descriptor)
            : descriptor.Summary;

        if (!shadowed)
        {
            return text;
        }

        return text is { Length: > 0 } ? text + " (shadowed)" : "(shadowed)";
    }

    internal static string? DescribeListing(
        string? summary,
        string? deprecationMessage,
        CommandVisibility visibility,
        bool shadowed)
    {
        var text = visibility == CommandVisibility.Deprecated
            ? summary is { Length: > 0 }
                ? summary + " (deprecated)"
                : deprecationMessage ?? "(deprecated)"
            : summary;

        if (!shadowed)
        {
            return text;
        }

        return text is { Length: > 0 } ? text + " (shadowed)" : "(shadowed)";
    }

    private static string Deprecation(CommandDescriptor descriptor)
        => descriptor.Summary is { Length: > 0 } summary
            ? summary + " (deprecated)"
            : descriptor.DeprecationMessage ?? "(deprecated)";

    /// <summary>
    /// One value's completion sources, whether it belongs to an option or to an operand.
    /// </summary>
    /// <remarks>
    /// Options and operands answer the same three questions about their values and differ in
    /// nothing that matters here, so the rules are written once against this rather than twice
    /// against both.
    /// </remarks>
    private readonly record struct Spec(
        string Name,
        bool IsOption,
        ImmutableArray<string> AllowedValues,
        CompletionHint? Completion,
        ValueTypeRef ValueType,
        bool Secret)
    {
        internal static Spec For(OptionDescriptor option)
            => new(option.Name, IsOption: true, option.AllowedValues, option.Completion, option.ValueType, option.Secret);

        internal static Spec For(ArgumentDescriptor argument)
            => new(argument.Name, IsOption: false, argument.AllowedValues, argument.Completion, argument.ValueType, argument.Secret);
    }

    /// <summary>Everything the rules share, so that no rule has to be handed six parameters.</summary>
    private sealed class Scope(
        CompletionRequest request, RouteResult route, CommandSyntax syntax, ParseResult parse, string current)
    {
        internal CompletionRequest Request { get; } = request;

        internal RouteResult Route { get; } = route;

        internal CommandSyntax Syntax { get; } = syntax;

        internal ParseResult Parse { get; } = parse;

        internal string Current { get; } = current;

        internal bool IsVisible(OptionDescriptor option) => !option.Hidden || Request.IncludeHidden;

        /// <summary>
        /// Packages items and whatever the value's source asks of the shell.
        /// </summary>
        /// <param name="items">The candidates, already spelled as whole tokens.</param>
        /// <param name="spec">The value whose sources decide the directives, when a value is being completed.</param>
        /// <param name="word">
        /// The part of the current token that is the value, when the token carries more than the
        /// value — <c>--branch=ma</c> completes <c>ma</c>. Defaults to the whole token.
        /// </param>
        /// <param name="prefix">What such a token carries before the value, for a provider's answer.</param>
        /// <param name="insertionPrefix">
        /// What the user actually typed before the value, for a shell-directed completion. It can
        /// differ from <paramref name="prefix"/> when an abbreviated option is respelled to its
        /// canonical name for the provider but the shell still has to replace the literal word.
        /// </param>
        internal CompletionResult Result(
            ImmutableArray<CompletionItem> items,
            Spec? spec,
            string? word = null,
            string prefix = "",
            string insertionPrefix = "")
        {
            var directives = CompletionDirectives.KeepOrder;
            string? pattern = null;
            CompletionContext? provider = null;

            if (spec is { } value && value.AllowedValues.IsEmpty)
            {
                switch (value.Completion?.Kind)
                {
                    case CompletionKind.File:
                        directives |= CompletionDirectives.Files;
                        pattern = value.Completion.FilePattern;
                        break;

                    case CompletionKind.Directory:
                        directives |= CompletionDirectives.Directories;
                        break;

                    case CompletionKind.Command:
                        directives |= CompletionDirectives.Commands;
                        break;

                    case CompletionKind.Custom when value.Completion.Provider is { Length: > 0 } name:
                        provider = new CompletionContext
                        {
                            Word = value.Secret ? string.Empty : word ?? Current,
                            Provider = name,
                            CommandPath = Route.Path,
                            OptionName = value.IsOption ? value.Name : null,
                            ArgumentName = value.IsOption ? null : value.Name,
                            Values = TypedValues(value.Name, value.IsOption),
                        };

                        break;

                    default:
                        // A declared path is a file without anybody having to say so twice.
                        if (value.ValueType.Name == ValueTypeNames.Path)
                        {
                            directives |= CompletionDirectives.Files;
                        }

                        break;
                }
            }

            return new CompletionResult
            {
                Items = items,
                Directives = directives,
                FilePattern = pattern,
                PendingProvider = provider,

                // Empty unless a provider is pending: it exists to respell that provider's answer,
                // and the engine's own candidates were respelled before they got here.
                PendingPrefix = provider is null ? string.Empty : prefix,

                // A directive has no candidate values of its own, so the shell needs the head of
                // the current token to put in front of whatever it finds. For provider answers
                // the prefix is applied here; for directives it travels to the script.
                InsertionPrefix = provider is null ? (insertionPrefix.Length > 0 ? insertionPrefix : prefix) : string.Empty,
                CommandPath = Route.Path,
            };
        }

        /// <summary>
        /// Restates what the parser already found, as the data half of a provider's question.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Built from the same <see cref="ParseResult"/> the rules above consult, so a provider is
        /// told exactly what the parser read — not a second reading of the line that could differ
        /// from it. Which option the cursor is on is only half of what is being completed; the
        /// other half is the rest of the line, and a provider filtering a catalog by a sibling
        /// option needs it.
        /// </para>
        /// <para>
        /// Values only, no diagnostics and no token indices: a provider decides what to offer, and
        /// nothing it decides depends on where on the line a word was. Passing the parse result
        /// itself would also tie a provider to this assembly, and providers have to be able to live
        /// outside the process.
        /// </para>
        /// </remarks>
        private ImmutableArray<CompletionValue> TypedValues(string target, bool targetIsOption)
        {
            var values = ImmutableArray.CreateBuilder<CompletionValue>(
                Parse.Options.Length + Parse.Arguments.Length);

            foreach (var option in Parse.Options)
            {
                if (!IsBeingCompleted(option.Name, isOption: true, option.Values.IsEmpty))
                {
                    values.Add(new CompletionValue
                    {
                        Name = option.Name,
                        IsOption = true,
                        Values = Texts(option.Values, option.Descriptor.Secret),
                        Negated = option.IsNegated,
                    });
                }
            }

            foreach (var argument in Parse.Arguments)
            {
                if (!IsBeingCompleted(argument.Name, isOption: false, argument.Values.IsEmpty))
                {
                    values.Add(new CompletionValue
                    {
                        Name = argument.Name,
                        Values = Texts(argument.Values, argument.Descriptor.Secret),
                    });
                }
            }

            return values.ToImmutable();

            // `--branch ' leaves the parser holding `--branch' with no value and a missing-value
            // diagnostic, because the value is the thing being typed. Reporting that as something
            // already on the line would be false, and would make `--branch ' and `--branch=' —
            // the same question — arrive differently. An earlier value of the same repeatable
            // option is not empty, so it survives this and stays visible.
            bool IsBeingCompleted(string name, bool isOption, bool empty)
                => empty && isOption == targetIsOption && string.Equals(name, target, StringComparison.Ordinal);

            static ImmutableArray<string> Texts(ImmutableArray<ParsedValue> parsed, bool secret)
            {
                if (parsed.IsEmpty)
                {
                    return [];
                }

                var texts = ImmutableArray.CreateBuilder<string>(parsed.Length);

                foreach (var value in parsed)
                {
                    texts.Add(secret ? Redaction.Marker : value.Text);
                }

                return texts.ToImmutable();
            }
        }
    }
}
