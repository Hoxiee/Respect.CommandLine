using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Respect.CommandLine;

/// <summary>
/// One option or operand already present on the line, as handed to an <see cref="ICompletionProvider"/>.
/// </summary>
/// <remarks>
/// <para>
/// Text rather than a converted value, deliberately. The line is half-typed, so a conversion could
/// fail, and completion has no channel to report a failure through — the honest thing is to hand
/// over what was typed and let a provider that needs a number parse it and decide for itself.
/// </para>
/// <para>
/// Text is also what survives the trip to a provider outside this process, which the rest of the
/// model is shaped for.
/// </para>
/// </remarks>
public sealed record CompletionValue
{
    private readonly ImmutableArray<string> _values = [];

    /// <summary>Gets the declared name, without dashes.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// Gets a value indicating whether this is an option rather than an operand.
    /// </summary>
    /// <remarks>
    /// Options and operands are named in separate namespaces, so one command may declare an option
    /// and an operand that share a name. Without this, a lookup could not tell them apart.
    /// </remarks>
    public bool IsOption { get; init; }

    /// <summary>Gets every value given, across every occurrence, in the order they were given.</summary>
    /// <remarks>Empty for a flag, whose presence is the whole of what it says.</remarks>
    public ImmutableArray<string> Values
    {
        get => _values;
        init => _values = value.OrEmpty();
    }

    /// <summary>
    /// Gets a value indicating whether the winning occurrence was a <c>no-</c> form.
    /// </summary>
    /// <remarks>
    /// Presence alone would read <c>--no-cache</c> as "the cache was asked for". A provider whose
    /// candidates depend on a negatable flag has to be able to tell the two apart.
    /// </remarks>
    public bool Negated { get; init; }

    /// <summary>
    /// Gets the last value, or <see langword="null"/> when there is none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The last one, because that is the one that wins when an option is not repeatable — the same
    /// rule binding applies, rather than a second one that could disagree with it.
    /// </para>
    /// <para>
    /// Off the wire deliberately: it is a reading of <see cref="Values"/>, and a serialized copy of
    /// a derived value is a second source of truth that a hand-edited document could contradict.
    /// </para>
    /// </remarks>
    [JsonIgnore]
    public string? Value => _values.IsEmpty ? null : _values[^1];

    /// <inheritdoc/>
    /// <remarks>Compares <see cref="Values"/> element by element; see <see cref="StructuralEquality"/>.</remarks>
    public bool Equals(CompletionValue? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
            && string.Equals(Name, other.Name, StringComparison.Ordinal)
            && IsOption == other.IsOption
            && Negated == other.Negated
            && StructuralEquality.SequenceEqual(Values, other.Values);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(Name, IsOption, Negated, StructuralEquality.Combine(Values));
}

/// <summary>
/// What is being completed, as handed to an <see cref="ICompletionProvider"/>.
/// </summary>
/// <remarks>
/// Data-only and serializable, like everything else in this model, so that a provider living
/// outside this process is asked the same question an in-process one is.
/// </remarks>
public sealed record CompletionContext
{
    private readonly ImmutableArray<string> _commandPath = [];
    private readonly ImmutableArray<CompletionValue> _values = [];

    /// <summary>Gets the partial word being completed; empty when the cursor sits after a space.</summary>
    public required string Word { get; init; }

    /// <summary>Gets the name the hint carried, which is the provider being asked.</summary>
    public required string Provider { get; init; }

    /// <summary>Gets the command the word belongs to, as a path from the root.</summary>
    public ImmutableArray<string> CommandPath
    {
        get => _commandPath;
        init => _commandPath = value.OrEmpty();
    }

    /// <summary>Gets the option whose value is being completed, when it is an option's value.</summary>
    public string? OptionName { get; init; }

    /// <summary>Gets the operand whose value is being completed, when it is an operand's value.</summary>
    public string? ArgumentName { get; init; }

    /// <summary>
    /// Gets everything else already on the line for this command, in the order the parser found it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What lets a provider answer a question that depends on the rest of the line. Completing
    /// <c>mods enable --category performance so</c> is a different question from completing
    /// <c>mods enable so</c>, and a provider that could not see <c>--category</c> would have to
    /// offer the whole catalog and let the user find the right entry in it.
    /// </para>
    /// <para>
    /// It is what was <em>typed</em>, and only that: no environment variable, no configuration
    /// source, no declared default. Binding applies those, and applying them here would make the
    /// same keystroke on the same line answer differently on two machines — which is the one thing
    /// a completion must never do, because nobody can debug it.
    /// </para>
    /// <para>
    /// What is being completed is not in here: the word is <see cref="Word"/>, and what it belongs
    /// to is <see cref="OptionName"/> or <see cref="ArgumentName"/>. An <em>earlier</em> value of
    /// the same repeatable option or variadic operand is, so a provider can decline to offer again
    /// what has already been chosen.
    /// </para>
    /// </remarks>
    public ImmutableArray<CompletionValue> Values
    {
        get => _values;
        init => _values = value.OrEmpty();
    }

    /// <summary>
    /// Finds what an option already on the line carried.
    /// </summary>
    /// <param name="name">The declared name, without dashes.</param>
    /// <returns>The value, or <see langword="null"/> when the option is not on the line.</returns>
    /// <remarks>
    /// A flag returns a <see cref="CompletionValue"/> whose <see cref="CompletionValue.Value"/> is
    /// <see langword="null"/>: it is present, and presence is all it says. Distinguishing "absent"
    /// from "given without a value" is the reason this returns the value rather than a string.
    /// </remarks>
    public CompletionValue? GetOption(string name) => Find(name, isOption: true);

    /// <summary>
    /// Finds what an operand already on the line carried.
    /// </summary>
    /// <param name="name">The declared name.</param>
    /// <returns>The value, or <see langword="null"/> when the operand has not been given.</returns>
    public CompletionValue? GetArgument(string name) => Find(name, isOption: false);

    /// <inheritdoc/>
    /// <remarks>
    /// Compares <see cref="CommandPath"/> and <see cref="Values"/> element by element. See
    /// <see cref="StructuralEquality"/> for why the generated comparison is not good enough: a
    /// context that arrived as JSON has to equal one built in code, or a provider cannot cache an
    /// answer across processes.
    /// </remarks>
    public bool Equals(CompletionContext? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
            && string.Equals(Word, other.Word, StringComparison.Ordinal)
            && string.Equals(Provider, other.Provider, StringComparison.Ordinal)
            && string.Equals(OptionName, other.OptionName, StringComparison.Ordinal)
            && string.Equals(ArgumentName, other.ArgumentName, StringComparison.Ordinal)
            && StructuralEquality.SequenceEqual(CommandPath, other.CommandPath)
            && StructuralEquality.SequenceEqual(Values, other.Values);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Word);
        hash.Add(Provider);
        hash.Add(OptionName);
        hash.Add(ArgumentName);
        hash.Add(StructuralEquality.Combine(CommandPath));
        hash.Add(StructuralEquality.Combine(Values));
        return hash.ToHashCode();
    }

    private CompletionValue? Find(string name, bool isOption)
    {
        if (name is null)
        {
            return null;
        }

        // A linear scan over a handful of entries. A dictionary would cost more to build than it
        // could save, and building one would be work done on every keypress rather than on the
        // rare one where a provider asks.
        foreach (var value in _values)
        {
            if (value.IsOption == isOption && string.Equals(value.Name, name, StringComparison.Ordinal))
            {
                return value;
            }
        }

        return null;
    }
}

/// <summary>
/// Produces completion candidates that cannot be stated declaratively.
/// </summary>
/// <remarks>
/// <para>
/// The escape hatch for values only the host can know: branch names, container identifiers, the
/// contents of a workspace. Everything a descriptor can state — a fixed list, a file, a
/// directory — is completed from the descriptor and needs no provider.
/// </para>
/// <para>
/// This is the one impure edge in completion, and it is the host's own code, reached by name
/// through a table the host built. A <see cref="CompletionHint.Provider"/> is therefore a key
/// and never a command line: a descriptor can arrive from outside this process, and a hint that
/// spawned what it named would turn "a plugin declared a command" into "pressing Tab runs a
/// string that came over a socket."
/// </para>
/// </remarks>
public interface ICompletionProvider
{
    /// <summary>Gets the name a <see cref="CompletionHint.Provider"/> refers to.</summary>
    string Name { get; }

    /// <summary>
    /// Produces the candidates for one partial word.
    /// </summary>
    /// <param name="context">What is being completed.</param>
    /// <param name="cancellationToken">
    /// Cancels the lookup. Completion runs while a person waits with a key pressed, so a
    /// provider is expected to honour it promptly; the caller sets a deadline.
    /// </param>
    /// <returns>The candidates, in the order they should be offered.</returns>
    ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
        CompletionContext context, CancellationToken cancellationToken);
}
