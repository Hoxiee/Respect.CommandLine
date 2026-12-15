using System.Collections.Immutable;
using System.Text;

namespace Respect.CommandLine;

/// <summary>
/// The tokens and diagnostics produced by splitting a command-line string.
/// </summary>
public sealed record TokenizationResult
{
    private readonly ImmutableArray<string> _tokens = [];
    private readonly ImmutableArray<Diagnostic> _diagnostics = [];

    /// <summary>Gets the arguments that were read successfully, in order.</summary>
    public ImmutableArray<string> Tokens
    {
        get => _tokens;
        init => _tokens = value.OrEmpty();
    }

    /// <summary>Gets the syntax problems found while splitting the line.</summary>
    public ImmutableArray<Diagnostic> Diagnostics
    {
        get => _diagnostics;
        init => _diagnostics = value.OrEmpty();
    }

    /// <summary>Gets a value indicating whether any diagnostic is an error.</summary>
    public bool HasErrors
    {
        get
        {
            foreach (var diagnostic in _diagnostics)
            {
                if (diagnostic.Severity == DiagnosticSeverity.Error)
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>
/// Splits one command-line string into arguments without starting a shell.
/// </summary>
/// <remarks>
/// <para>
/// The grammar is deliberately small and cross-platform: whitespace separates arguments, single
/// quotes preserve everything literally, double quotes preserve whitespace and support
/// <c>\"</c> / <c>\\</c> escapes, and outside quotes a backslash escapes whitespace, a quote,
/// another backslash, or a line break. A backslash before any other character is kept, so a
/// Windows path such as <c>C:\temp\file</c> survives unchanged. No variable expansion, globbing,
/// command substitution, or shell operators are performed.
/// </para>
/// <para>
/// The same lexer reads response files; <see cref="Tokenize"/> also reports an unterminated quote
/// as <see cref="DiagnosticCodes.MalformedCommandLine"/> instead of silently dropping the tail.
/// </para>
/// </remarks>
public static class CommandLineTokenizer
{
    /// <summary>The greatest number of tokens one command-line string or response file may produce.</summary>
    internal const int DefaultMaxTokens = 65_536;

    /// <summary>
    /// The greatest number of characters <see cref="Tokenize"/> accepts, guarding a host that
    /// hands a programmatically built line to <see cref="CommandLineApplication.RunAsync(string)"/>.
    /// </summary>
    internal const int MaxCommandLineLength = 4 * 1024 * 1024;

    /// <summary>
    /// Splits a command-line string, returning every diagnostic instead of throwing.
    /// </summary>
    /// <param name="commandLine">The line to split.</param>
    /// <returns>The tokens read before any error and the diagnostics.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="commandLine"/> is <see langword="null"/>.</exception>
    public static TokenizationResult Tokenize(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);

        if (commandLine.Length > MaxCommandLineLength)
        {
            return new TokenizationResult
            {
                Diagnostics =
                [
                    Diagnostic.Error(
                        DiagnosticCodes.MalformedCommandLine,
                        $"The command line exceeds the limit of {MaxCommandLineLength} characters."),
                ],
            };
        }

        var tokens = new List<string>();
        var ok = TryTokenize(
            commandLine.AsSpan(),
            allowComments: false,
            DefaultMaxTokens,
            tokens,
            out var error,
            out _);

        return new TokenizationResult
        {
            Tokens = [.. tokens],
            Diagnostics = ok
                ? []
                : [Diagnostic.Error(DiagnosticCodes.MalformedCommandLine, error ?? "The command line is malformed.")],
        };
    }

    /// <summary>
    /// Splits a command-line string into arguments.
    /// </summary>
    /// <param name="commandLine">The line to split.</param>
    /// <returns>The arguments, in order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="commandLine"/> is <see langword="null"/>.</exception>
    /// <exception cref="FormatException">The line has an unterminated quote or too many tokens.</exception>
    public static ImmutableArray<string> Split(string commandLine)
    {
        var result = Tokenize(commandLine);

        if (result.HasErrors)
        {
            throw new FormatException(result.Diagnostics[0].Message);
        }

        return result.Tokens;
    }

    /// <summary>
    /// Lexes text into tokens, stopping at the first lexical error.
    /// </summary>
    /// <param name="text">The text to lex.</param>
    /// <param name="allowComments">Whether <c>#</c> at the start of a token begins a line comment.</param>
    /// <param name="maxTokens">The maximum number of tokens to add.</param>
    /// <param name="tokens">The destination list; tokens completed before an error remain.</param>
    /// <param name="error">A message describing the failure, or <see langword="null"/> on success.</param>
    /// <param name="line">The one-based line number where an error was found.</param>
    /// <returns><see langword="true"/> when the whole text was read.</returns>
    internal static bool TryTokenize(
        ReadOnlySpan<char> text,
        bool allowComments,
        int maxTokens,
        List<string> tokens,
        out string? error,
        out int line)
    {
        error = null;
        line = 1;

        var token = new StringBuilder();
        var started = false;
        var quote = '\0';
        var quoteLine = 1;
        var position = text.Length > 0 && text[0] == '\uFEFF' ? 1 : 0;

        for (var index = position; index < text.Length; index++)
        {
            var c = text[index];

            if (quote == '\'')
            {
                if (c == '\'')
                {
                    quote = '\0';
                }
                else
                {
                    if (c == '\n')
                    {
                        line++;
                    }

                    _ = token.Append(c);
                }

                continue;
            }

            if (quote == '"')
            {
                if (c == '"')
                {
                    quote = '\0';
                    continue;
                }

                if (c == '\\' && index + 1 < text.Length)
                {
                    var next = text[index + 1];

                    if (next is '"' or '\\')
                    {
                        _ = token.Append(next);
                        index++;
                        continue;
                    }

                    if (next is '\r' or '\n')
                    {
                        if (next == '\r' && index + 2 < text.Length && text[index + 2] == '\n')
                        {
                            index++;
                        }

                        index++;
                        line++;
                        continue;
                    }
                }

                if (c == '\n')
                {
                    line++;
                }

                _ = token.Append(c);
                continue;
            }

            switch (c)
            {
                case ' ' or '\t' or '\r' or '\n':
                    if (started)
                    {
                        if (!Emit(token, tokens, maxTokens, line, out error))
                        {
                            return false;
                        }

                        started = false;
                    }

                    if (c == '\n')
                    {
                        line++;
                    }

                    break;

                case '#' when allowComments && !started:
                    while (index + 1 < text.Length && text[index + 1] is not ('\r' or '\n'))
                    {
                        index++;
                    }

                    break;

                case '\'' or '"':
                    quote = c;
                    quoteLine = line;
                    started = true;
                    break;

                case '\\' when index + 1 < text.Length:
                    var escaped = text[index + 1];

                    if (escaped is '\r' or '\n')
                    {
                        if (escaped == '\r' && index + 2 < text.Length && text[index + 2] == '\n')
                        {
                            index++;
                        }

                        index++;
                        line++;
                        break;
                    }

                    if (escaped is ' ' or '\t' or '"' or '\'' or '\\' or '#')
                    {
                        _ = token.Append(escaped);
                        index++;
                        started = true;
                        break;
                    }

                    // A backslash before an ordinary character is data, not an escape. This keeps
                    // Windows paths such as C:\temp\file intact in response files.
                    _ = token.Append('\\');
                    started = true;
                    break;

                default:
                    _ = token.Append(c);
                    started = true;
                    break;
            }
        }

        if (quote != '\0')
        {
            error = quote == '\''
                ? $"Unterminated single quote on line {quoteLine}."
                : $"Unterminated double quote on line {quoteLine}.";
            return false;
        }

        if (started && !Emit(token, tokens, maxTokens, line, out error))
        {
            return false;
        }

        return true;
    }

    private static bool Emit(
        StringBuilder token,
        List<string> tokens,
        int maxTokens,
        int line,
        out string? error)
    {
        if (tokens.Count >= maxTokens)
        {
            error = $"The command line contains more than {maxTokens} arguments (line {line}).";
            return false;
        }

        tokens.Add(token.ToString());
        _ = token.Clear();
        error = null;
        return true;
    }
}
