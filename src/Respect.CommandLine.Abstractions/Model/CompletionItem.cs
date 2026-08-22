namespace Respect.CommandLine;

/// <summary>
/// What a completion candidate is, for a consumer that wants to present it differently.
/// </summary>
/// <remarks>
/// A shell needs none of this — it inserts text. A GUI palette rendering the same items wants
/// to know which of them are commands, and that is the whole reason the distinction is carried.
/// </remarks>
public enum CompletionItemKind
{
    /// <summary>A value for an option or an operand.</summary>
    Value = 0,

    /// <summary>A subcommand name.</summary>
    Command = 1,

    /// <summary>An option, dashes included.</summary>
    Option = 2,
}

/// <summary>
/// One completion candidate.
/// </summary>
/// <remarks>
/// Data, like everything else in this model: a candidate produced in another process
/// serializes to the same three fields.
/// </remarks>
public sealed record CompletionItem
{
    /// <summary>Gets the text to insert, exactly as it should appear on the command line.</summary>
    public required string Value { get; init; }

    /// <summary>Gets the one-line description shells with descriptions display beside it.</summary>
    /// <remarks>
    /// The same <c>Summary</c> help renders, so the two cannot disagree. Tabs and newlines are
    /// not allowed to reach the wire — the protocol is line-oriented — and are folded to spaces
    /// by the writer rather than rejected here, because a summary is prose and prose is the
    /// author's business.
    /// </remarks>
    public string? Summary { get; init; }

    /// <summary>Gets what kind of thing this candidate is.</summary>
    public CompletionItemKind Kind { get; init; } = CompletionItemKind.Value;

    /// <summary>
    /// Creates an item.
    /// </summary>
    /// <param name="value">The text to insert.</param>
    /// <param name="summary">The description, if any.</param>
    /// <param name="kind">What the candidate is.</param>
    /// <returns>The item.</returns>
    public static CompletionItem For(
        string value, string? summary = null, CompletionItemKind kind = CompletionItemKind.Value)
        => new() { Value = value, Summary = summary, Kind = kind };
}
