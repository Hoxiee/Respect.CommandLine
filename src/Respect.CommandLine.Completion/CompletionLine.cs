using System.Collections.Immutable;
using System.Text;

namespace Respect.CommandLine;

/// <summary>
/// A command line split the way a shell would split it, up to the cursor.
/// </summary>
/// <remarks>
/// <para>
/// Completion is asked about a line and a cursor, not about an argument array: three of the four
/// shells hand over the raw line natively (fish's <c>commandline -cp</c>, PowerShell's
/// <c>$commandAst</c>, zsh's <c>$BUFFER</c>), and bash's <c>COMP_LINE</c> is more trustworthy than
/// its <c>COMP_WORDS</c> — the default value of <c>COMP_WORDBREAKS</c> contains <c>=</c> and
/// <c>:</c>, so bash splits <c>--output=dir</c> into three words and <c>host:port</c> into three
/// more. Splitting here instead means that breakage cannot reach the engine.
/// </para>
/// <para>
/// The splitting is deliberately approximate about everything a shell does *after* word
/// splitting — no variable expansion, no globbing, no command substitution — because a word being
/// typed is usually not expandable yet, and guessing what <c>$(…)</c> would produce is not a
/// service anybody asked for. It is exact about the part that matters: where words begin and end.
/// </para>
/// </remarks>
public sealed record CompletionLine
{
    /// <summary>The longest line the completion handlers will process in one keypress.</summary>
    /// <remarks>
    /// A shell line is bounded by the terminal and history in practice; an API caller is not.
    /// Capping keeps a hostile or accidental multi-megabyte line from driving the parser and the
    /// candidate builder on every Tab press.
    /// </remarks>
    internal const int MaxLineLength = 64 * 1024;

    private CompletionLine(ImmutableArray<string> words, char quote)
    {
        Words = words;
        QuoteCharacter = quote;
    }

    /// <summary>
    /// Gets the words, starting with the program name, the last being the word under the cursor.
    /// </summary>
    /// <remarks>
    /// The last element is empty when the cursor sits after a space, which is the difference
    /// between "complete what I have typed" and "list what could come next".
    /// </remarks>
    public ImmutableArray<string> Words { get; }

    /// <summary>
    /// Gets the quote the word under the cursor is inside, or <c>'\0'</c> when it is unquoted.
    /// </summary>
    /// <remarks>
    /// An unterminated quote is the normal state of a half-typed path with a space in it, so it is
    /// reported rather than treated as a syntax error. A caller re-quoting its candidates needs to
    /// know which quote is already open.
    /// </remarks>
    public char QuoteCharacter { get; }

    /// <summary>Gets a value indicating whether the word under the cursor is inside a quote.</summary>
    public bool IsQuoted => QuoteCharacter != '\0';

    /// <summary>
    /// Splits a command line at a cursor position.
    /// </summary>
    /// <param name="line">The line, starting with the program name as the shell has it.</param>
    /// <param name="position">
    /// The cursor, as an offset in characters; <see langword="null"/> means the end of the line.
    /// </param>
    /// <returns>The words up to the cursor.</returns>
    /// <remarks>
    /// Text to the right of the cursor is discarded, including the remainder of the word the
    /// cursor is inside: what is being completed is the prefix, and the shell puts the rest back.
    /// A position outside the line is clamped rather than rejected — an off-by-one from a shell is
    /// not worth failing a keystroke over.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="line"/> is <see langword="null"/>.</exception>
    public static CompletionLine Split(string line, int? position = null)
    {
        ArgumentNullException.ThrowIfNull(line);

        var end = Math.Clamp(position ?? line.Length, 0, line.Length);
        var words = ImmutableArray.CreateBuilder<string>();
        var word = new StringBuilder();
        var started = false;
        var quote = '\0';

        for (var i = 0; i < end; i++)
        {
            var c = line[i];

            if (quote == '\'')
            {
                // Single quotes take everything literally, backslash included. This is the one
                // place where POSIX shells and PowerShell agree.
                if (c == '\'') { quote = '\0'; }
                else { _ = word.Append(c); }

                continue;
            }

            if (quote == '"')
            {
                if (c == '"') { quote = '\0'; }
                else if (c == '\\' && i + 1 < end) { _ = word.Append(line[++i]); }
                else { _ = word.Append(c); }

                continue;
            }

            switch (c)
            {
                case ' ' or '\t':
                    if (started)
                    {
                        words.Add(word.ToString());
                        _ = word.Clear();
                        started = false;
                    }

                    break;

                case '\'' or '"':
                    quote = c;
                    started = true;
                    break;

                case '\\' when i + 1 < end:
                    _ = word.Append(line[++i]);
                    started = true;
                    break;

                default:
                    _ = word.Append(c);
                    started = true;
                    break;
            }
        }

        // The trailing word is added whether or not anything was typed into it: an empty last word
        // is what "the cursor is after a space" looks like, and it is a meaningful state, not a
        // blank to be trimmed away.
        words.Add(word.ToString());

        return new CompletionLine(words.ToImmutable(), quote);
    }
}
