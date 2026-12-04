using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Instructions to the shell that no list of candidates can express.
/// </summary>
/// <remarks>
/// <para>
/// They are opt-in, which inverts the usual arrangement. Bash falls back to filenames whenever a
/// completion function returns nothing, and that default is the single biggest reason completions
/// feel broken: <c>app --jsn</c><i>Tab</i> offering the files in the current directory is worse
/// than offering nothing, because it looks like an answer. The generated scripts turn the fallback
/// off and add it back only when <see cref="Files"/> says to.
/// </para>
/// <para>
/// The numbers are part of the wire protocol — they travel as a decimal on the trailer line — so
/// they are fixed and may only be added to.
/// </para>
/// </remarks>
[Flags]
public enum CompletionDirectives
{
    /// <summary>Nothing beyond the candidates themselves.</summary>
    None = 0,

    /// <summary>Add filename completion, filtered by <see cref="CompletionResult.FilePattern"/>.</summary>
    Files = 1,

    /// <summary>Add directory completion.</summary>
    Directories = 2,

    /// <summary>Add the executables on <c>PATH</c>.</summary>
    Commands = 4,

    /// <summary>
    /// The order of the candidates is meaningful; do not sort them.
    /// </summary>
    /// <remarks>
    /// Always set. Items come out in declaration order — subcommands as help lists them, then
    /// options as declared — because that order is the author's grouping and alphabetical order is
    /// a lossy sort of it. zsh, fish, and PowerShell honour this; bash sorts regardless.
    /// </remarks>
    KeepOrder = 8,

    /// <summary>
    /// Do not append a space after inserting: the candidate is a prefix, not a finished word.
    /// </summary>
    /// <remarks>
    /// Reserved: the engine never sets it in 0.1, because every candidate it produces is a whole
    /// word. The scripts honour it, so a host that grows a case for it — a short bundle such as
    /// <c>-j</c>, where the value follows with no separator — needs no change to the shell side.
    /// </remarks>
    NoSpace = 16,

    /// <summary>Completion failed; the shell should do nothing at all.</summary>
    Error = 32,
}

/// <summary>
/// A question about what could come next on a command line.
/// </summary>
/// <remarks>
/// <see cref="Words"/> is the canonical form and <see cref="ForLine"/> is the bridge from a raw
/// line, because a line can always be reduced to words and words can never be raised back to a
/// line. A caller that already holds words — a GUI palette, a test — states them directly.
/// </remarks>
public sealed record CompletionRequest
{
    private readonly ImmutableArray<string> _words = [];

    /// <summary>Gets the catalog snapshot to complete against.</summary>
    public required CommandCatalog Catalog { get; init; }

    /// <summary>
    /// Gets the words after the program name, the last being the word under the cursor.
    /// </summary>
    /// <remarks>
    /// An empty array and an array holding one empty string mean the same thing — nothing typed
    /// yet — and both list the root commands.
    /// </remarks>
    public ImmutableArray<string> Words
    {
        get => _words;
        init => _words = value.IsDefault ? [] : value;
    }

    /// <summary>Gets the parsing rules, or <see langword="null"/> for the defaults.</summary>
    /// <remarks>
    /// The same options the application parses with, so that an abbreviation the parser accepts is
    /// an abbreviation completion resolves.
    /// </remarks>
    public ParserOptions? Parser { get; init; }

    /// <summary>Gets a value indicating whether hidden commands and options are offered.</summary>
    /// <remarks>For a diagnostic caller. A shell never sets it.</remarks>
    public bool IncludeHidden { get; init; }

    /// <summary>
    /// Builds a request from a raw command line and a cursor position.
    /// </summary>
    /// <param name="catalog">The catalog snapshot.</param>
    /// <param name="line">The line, starting with the program name.</param>
    /// <param name="position">The cursor offset in characters, or <see langword="null"/> for the end.</param>
    /// <returns>The request, with the program name dropped.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="line"/> is <see langword="null"/>.</exception>
    public static CompletionRequest ForLine(CommandCatalog catalog, string line, int? position = null)
    {
        var split = CompletionLine.Split(line, position);

        return new CompletionRequest
        {
            Catalog = catalog,

            // The program name is not a candidate for anything and the catalog does not contain
            // it, so it is dropped here rather than being special-cased in every rule.
            Words = split.Words.Length > 0 ? split.Words.RemoveAt(0) : [],
        };
    }
}

/// <summary>
/// What could come next.
/// </summary>
public sealed record CompletionResult
{
    private readonly ImmutableArray<CompletionItem> _items = [];

    /// <summary>Gets the candidates, in the order they should be offered.</summary>
    public ImmutableArray<CompletionItem> Items
    {
        get => _items;
        init => _items = value.IsDefault ? [] : value;
    }

    /// <summary>Gets the instructions to the shell.</summary>
    public CompletionDirectives Directives { get; init; } = CompletionDirectives.KeepOrder;

    /// <summary>Gets the glob filenames should be filtered by, when <see cref="CompletionDirectives.Files"/> is set.</summary>
    public string? FilePattern { get; init; }

    /// <summary>
    /// Gets the provider that has to be asked before this result is complete.
    /// </summary>
    /// <remarks>
    /// The engine is a pure function and running a provider is not: rather than reach for one, it
    /// returns the question. <see cref="CompletionService"/> answers it. Non-<see langword="null"/>
    /// only for <see cref="CompletionKind.Custom"/>.
    /// </remarks>
    public CompletionContext? PendingProvider { get; init; }

    /// <summary>
    /// Gets what a candidate from <see cref="PendingProvider"/> has to be spelled with to be
    /// insertable; empty when the word being completed is the whole token.
    /// </summary>
    /// <remarks>
    /// <c>--branch=ma</c> and <c>-bma</c> complete a value, but the token the shell replaces is the
    /// whole of what was typed, so inserting a bare <c>main</c> would overwrite the option along
    /// with its value. The engine spells its own candidates this way already; a host that resolves
    /// <see cref="PendingProvider"/> itself rather than through <see cref="CompletionService"/> has
    /// to do the same, and this is where it learns what to prepend.
    /// </remarks>
    public string PendingPrefix { get; init; } = string.Empty;

    /// <summary>
    /// Gets the literal prefix a shell has to put in front of a directive-produced candidate,
    /// such as the <c>-o</c> in <c>-osrc</c> or the <c>--output=</c> in <c>--output=src</c>.
    /// </summary>
    /// <remarks>
    /// Directives such as <see cref="CompletionDirectives.Files"/> ask the shell for candidates
    /// rather than receiving them from the engine, so the shell must know which part of the
    /// current word is the option head. Empty when the current word is the whole value.
    /// </remarks>
    public string InsertionPrefix { get; init; } = string.Empty;

    /// <summary>Gets the command the word belongs to, as a path from the root.</summary>
    public ImmutableArray<string> CommandPath { get; init; } = [];

    /// <summary>Gets a result that tells the shell to do nothing.</summary>
    public static CompletionResult Failed { get; } = new() { Directives = CompletionDirectives.Error };

    /// <summary>Gets an empty result: no candidates, no instructions beyond the order.</summary>
    public static CompletionResult Empty { get; } = new();
}
