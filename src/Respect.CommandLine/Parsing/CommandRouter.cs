using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Respect.CommandLine;

/// <summary>
/// Which command a command line named, and what is left of the line afterwards.
/// </summary>
public sealed class RouteResult
{
    internal RouteResult(
        CatalogCommand? command,
        ImmutableArray<string> path,
        ImmutableArray<InputToken> remaining,
        ImmutableArray<Diagnostic> diagnostics)
    {
        Command = command;
        Path = path;
        Remaining = remaining;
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

    /// <summary>
    /// Gets the command the line resolved to, or <see langword="null"/> if the first operand named
    /// nothing.
    /// </summary>
    /// <remarks>
    /// Set even when <see cref="HasErrors"/> is: <c>app build nonsense</c> resolves <c>build</c>
    /// and then fails, and the command is what help is rendered for. A <see langword="null"/>
    /// command means the top-level listing is what to show instead.
    /// </remarks>
    public CatalogCommand? Command { get; }

    /// <summary>
    /// Gets the tokens that were consumed as command names, exactly as they were typed.
    /// </summary>
    /// <remarks>
    /// This is what an error message or a help header echoes back, and it can differ from
    /// <see cref="CatalogCommand.Path"/>, which is canonical: a command reached by an alias or by
    /// its qualified name is the same command under a different spelling.
    /// </remarks>
    public ImmutableArray<string> Path { get; }

    /// <summary>
    /// Gets everything that was not a command name, in the order it was given, with the original
    /// argument indices intact.
    /// </summary>
    /// <remarks>What the parser reads. Options that preceded the command name are here too.</remarks>
    public ImmutableArray<InputToken> Remaining { get; }

    /// <summary>Gets what went wrong, and any deprecation warnings for the commands routed through.</summary>
    public ImmutableArray<Diagnostic> Diagnostics { get; }

    /// <summary>Gets a value indicating whether a command was found.</summary>
    [MemberNotNullWhen(true, nameof(Command))]
    public bool IsResolved => Command is not null;

    /// <summary>Gets a value indicating whether any diagnostic is an error.</summary>
    public bool HasErrors { get; }

    /// <inheritdoc/>
    public override string ToString() => Path.IsEmpty ? "<unresolved>" : string.Join(' ', Path);
}

/// <summary>
/// Walks a command line down the catalog tree to the command it names.
/// </summary>
/// <remarks>
/// <para>
/// Routing is separate from parsing because until the command is known, its options are not:
/// <c>app build --target wasm</c> cannot be read at all until <c>build</c> has been found. Keeping
/// them apart is also what lets a command line be routed against a snapshot taken once, so that a
/// plugin loading mid-invocation cannot change which command an invocation is already resolving.
/// </para>
/// <para>
/// Like parsing, this is a pure function of a catalog and an argument list.
/// </para>
/// </remarks>
public static class CommandRouter
{
    /// <summary>
    /// Stands in for the command that has not been resolved yet.
    /// </summary>
    /// <remarks>
    /// Before the first command name, the only options in effect are the global ones. A descriptor
    /// declaring nothing, resolved against them, is exactly that state — and it means the walk asks
    /// the same <see cref="CommandSyntax"/> the parser will, rather than a second implementation of
    /// the same question.
    /// </remarks>
    private static readonly CommandDescriptor Unrouted = new()
    {
        Id = new CommandId("respect.router.unrouted"),
        Name = "unrouted",
    };

    /// <summary>
    /// Finds the command an argument list names.
    /// </summary>
    /// <param name="catalog">The snapshot to resolve against.</param>
    /// <param name="arguments">The arguments, as the process received them.</param>
    /// <param name="options">How to parse, or <see langword="null"/> for the defaults.</param>
    /// <returns>The command, the route, and the rest of the line.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="catalog"/> or <paramref name="arguments"/> is <see langword="null"/>.
    /// </exception>
    public static RouteResult Route(
        CommandCatalog catalog,
        IReadOnlyList<string> arguments,
        ParserOptions? options)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        return Route(catalog, InputToken.From(arguments), options);
    }

    /// <summary>
    /// Finds the command an argument list names, with the default parser options.
    /// </summary>
    /// <param name="catalog">The snapshot to resolve against.</param>
    /// <param name="arguments">The arguments, as the process received them.</param>
    /// <returns>The command, the route, and the rest of the line.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="catalog"/> or <paramref name="arguments"/> is <see langword="null"/>.
    /// </exception>
    public static RouteResult Route(CommandCatalog catalog, IReadOnlyList<string> arguments)
        => Route(catalog, arguments, options: null);

    /// <summary>
    /// Finds the command a token list names.
    /// </summary>
    /// <param name="catalog">The snapshot to resolve against.</param>
    /// <param name="tokens">The tokens.</param>
    /// <param name="options">How to parse, or <see langword="null"/> for the defaults.</param>
    /// <returns>The command, the route, and the rest of the line.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="catalog"/> is <see langword="null"/>.</exception>
    public static RouteResult Route(
        CommandCatalog catalog,
        ImmutableArray<InputToken> tokens,
        ParserOptions? options)
    {
        ArgumentNullException.ThrowIfNull(catalog);

        var input = tokens.IsDefault ? [] : tokens;

        if (TryFastLeafRoute(catalog, input, out var fast))
        {
            return fast;
        }

        return RouteSlow(catalog, input, options);
    }

    private static bool TryFastLeafRoute(
        CommandCatalog catalog,
        ImmutableArray<InputToken> input,
        out RouteResult result)
    {
        result = null!;

        if (input.IsEmpty)
        {
            return false;
        }

        var text = input[0].Text;

        if (text.Length == 0
            || text[0] == '-'
            || !catalog.TryGetRoot(text, out var command)
            || command is null
            || command.HasChildren
            || command.Descriptor.Visibility == CommandVisibility.Deprecated
            || command.Descriptor.DeprecationMessage is { Length: > 0 })
        {
            return false;
        }

        var remaining = input.Length == 1 ? [] : input.Slice(1, input.Length - 1);
        result = new RouteResult(command, [text], remaining, []);
        return true;
    }

    private static RouteResult RouteSlow(
        CommandCatalog catalog,
        ImmutableArray<InputToken> input,
        ParserOptions? options)
    {
        var effective = options ?? ParserOptions.Default;
        string? singlePath = null;
        ImmutableArray<string>.Builder? pathBuilder = null;
        ImmutableArray<InputToken>.Builder? remainingBuilder = null;
        ImmutableArray<Diagnostic>.Builder? diagnostics = null;

        CatalogCommand? current = null;
        CommandSyntax? syntax = null;
        var index = 0;

        while (index < input.Length)
        {
            var token = input[index];
            var text = token.Text;

            // Nothing after `--` can be a command name, whatever it is spelled like.
            if (string.Equals(text, "--", StringComparison.Ordinal))
            {
                break;
            }

            if (text.Length >= 2 && text[0] == '-')
            {
                // A global option may come before the command it applies to, as in
                // `app --verbose build`, so options are stepped over rather than stopping the walk.
                (remainingBuilder ??= ImmutableArray.CreateBuilder<InputToken>(input.Length)).Add(token);
                index++;

                // Resolved lazily and once per level: a line with no options never builds a
                // table, and one with ten options at the same level builds it once.
                syntax ??= current is null
                    ? CommandSyntax.Create(Unrouted, effective)
                    : CommandSyntax.Create(
                        current.FullDescriptor,
                        effective,
                        catalog.GetRecursiveOptions(current));

                var pending = syntax.PendingValueOption(text, effective.AllowAbbreviations);

                if (pending is not null && index < input.Length)
                {
                    remainingBuilder.Add(input[index]);
                    index++;

                    // A multi-value option takes further non-option tokens exactly as the parser
                    // does. Stopping after one would make the next value look like a command name.
                    var count = 1;

                    while (count < pending.Arity.MaxValues
                        && index < input.Length
                        && !CommandSyntax.LooksLikeOption(input[index].Text))
                    {
                        remainingBuilder.Add(input[index]);
                        index++;
                        count++;
                    }
                }

                continue;
            }

            var match = current is null
                ? Root(catalog, text)
                : Child(current, text);

            if (match is null)
            {
                // A command that forwards unknown arguments deliberately keeps the rest of the
                // line for its parser instead of blaming it as a misspelled subcommand.
                if (current is not null && current.FullDescriptor.AllowUnmatchedTokens)
                {
                    break;
                }

                // The first operand that is not a command name either belongs to the command that
                // was resolved, or there is nothing it could belong to.
                if (current is null)
                {
                    (diagnostics ??= ImmutableArray.CreateBuilder<Diagnostic>()).Add(new Diagnostic
                    {
                        Code = DiagnosticCodes.UnknownCommand,
                        Severity = DiagnosticSeverity.Error,
                        Message = $"Unknown command '{text}'.",
                        Target = text,
                        TokenIndex = token.Index,
                        Suggestions = Near(text, RootNames(catalog), effective),
                    });
                }
                else if (current.FullDescriptor.Arguments.IsEmpty)
                {
                    var route = pathBuilder is not null
                        ? string.Join(' ', pathBuilder)
                        : singlePath ?? current.Descriptor.Name;

                    (diagnostics ??= ImmutableArray.CreateBuilder<Diagnostic>()).Add(new Diagnostic
                    {
                        Code = DiagnosticCodes.UnknownCommand,
                        Severity = DiagnosticSeverity.Error,
                        Message = $"'{text}' is not a {route} command.",
                        Target = text,
                        TokenIndex = token.Index,
                        Suggestions = Near(text, ChildNames(current), effective),
                    });
                }

                break;
            }

            current = match;
            syntax = null;

            if (pathBuilder is not null)
            {
                pathBuilder.Add(text);
            }
            else if (singlePath is null)
            {
                singlePath = text;
            }
            else
            {
                pathBuilder = ImmutableArray.CreateBuilder<string>(4);
                pathBuilder.Add(singlePath);
                pathBuilder.Add(text);
            }

            index++;

            // Both ways of saying it, because the two are one contract: RCL3004 is owed for a
            // command whose Visibility says so and for one that merely carries a message, as the
            // documentation promises. The router is the single source — it walks the whole route,
            // so it sees intermediate commands too, which the application cannot.
            var descriptor = current.Descriptor;
            if (descriptor.Visibility == CommandVisibility.Deprecated ||
                descriptor.DeprecationMessage is { Length: > 0 })
            {
                var route = pathBuilder is not null
                    ? string.Join(' ', pathBuilder)
                    : singlePath ?? descriptor.Name;

                (diagnostics ??= ImmutableArray.CreateBuilder<Diagnostic>()).Add(Diagnostic.Warning(
                    DiagnosticCodes.Deprecated,
                    descriptor.DeprecationMessage is { Length: > 0 } message
                        ? $"'{route}' is deprecated. {message}"
                        : $"'{route}' is deprecated.",
                    descriptor.Name));
            }

            // A leaf ends the walk: everything after it is that command's business, including
            // anything that happens to share a name with a command elsewhere in the tree.
            if (!current.HasChildren)
            {
                break;
            }
        }

        ImmutableArray<InputToken> remaining;

        if (remainingBuilder is null)
        {
            remaining = index >= input.Length ? [] : input.Slice(index, input.Length - index);
        }
        else
        {
            for (; index < input.Length; index++)
            {
                remainingBuilder.Add(input[index]);
            }

            remaining = remainingBuilder.Count == 0 ? [] : remainingBuilder.ToImmutable();
        }

        ImmutableArray<string> path;

        if (pathBuilder is not null)
        {
            path = pathBuilder.ToImmutable();
        }
        else if (singlePath is not null)
        {
            path = ImmutableArray.Create(singlePath);
        }
        else
        {
            path = [];
        }

        return new RouteResult(
            current,
            path,
            remaining,
            diagnostics is null ? [] : diagnostics.ToImmutable());
    }

    /// <summary>
    /// Finds the command a token list names, with the default parser options.
    /// </summary>
    /// <param name="catalog">The snapshot to resolve against.</param>
    /// <param name="tokens">The tokens.</param>
    /// <returns>The command, the route, and the rest of the line.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="catalog"/> is <see langword="null"/>.</exception>
    public static RouteResult Route(CommandCatalog catalog, ImmutableArray<InputToken> tokens)
        => Route(catalog, tokens, options: null);

    private static CatalogCommand? Root(CommandCatalog catalog, string name)
        => catalog.TryGetRoot(name, out var command) ? command : null;

    private static CatalogCommand? Child(CatalogCommand parent, string name)
        => parent.TryGetChild(name, out var command) ? command : null;

    private static ImmutableArray<string> Near(string typed, List<string> candidates, ParserOptions options)
        => options.EnableSuggestions ? Suggestions.For(typed, candidates, options.MaxSuggestions) : [];

    private static List<string> RootNames(CommandCatalog catalog) => Advertised(catalog.Roots);

    private static List<string> ChildNames(CatalogCommand parent) => Advertised(parent.Children);

    /// <summary>
    /// Collects the names worth suggesting.
    /// </summary>
    /// <param name="commands">The commands at one level.</param>
    /// <returns>The spelling each command is reached by, hidden ones left out.</returns>
    /// <remarks>
    /// A shadowed command is offered under its qualified name, because that is the only spelling
    /// that would work — suggesting the plain name would name the command that took it.
    /// </remarks>
    private static List<string> Advertised(ImmutableArray<CatalogCommand> commands)
    {
        var names = new List<string>(commands.Length);

        foreach (var command in commands)
        {
            if (command.Descriptor.Visibility == CommandVisibility.Hidden)
            {
                continue;
            }

            names.Add(command.AdvertisedName);
        }

        return names;
    }
}
