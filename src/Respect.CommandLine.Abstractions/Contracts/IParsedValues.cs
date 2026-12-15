namespace Respect.CommandLine;

/// <summary>
/// Where a bound value came from.
/// </summary>
/// <remarks>
/// Exposed because the source is often as important as the value. A tool that re-serializes
/// its own configuration needs to know which settings the user actually asked for, and
/// <c>--json</c> output is far easier to debug when it can say a value was inherited from the
/// environment rather than typed.
/// </remarks>
public enum ValueSource
{
    /// <summary>No value was found and none was defaulted.</summary>
    None = 0,

    /// <summary>Supplied explicitly on the command line.</summary>
    CommandLine = 1,

    /// <summary>Taken from <see cref="OptionDescriptor.EnvironmentVariable"/>.</summary>
    EnvironmentVariable = 2,

    /// <summary>Taken from an <see cref="IConfigurationSource"/>.</summary>
    Configuration = 3,

    /// <summary>Taken from the descriptor's declared default.</summary>
    Default = 4,
}

/// <summary>
/// The values bound for one invocation, keyed by option and argument name.
/// </summary>
/// <remarks>
/// <para>
/// Keys are the bare declared names — <c>output-dir</c>, not <c>--output-dir</c>.
/// </para>
/// <para>
/// The distinction between "absent" and "present but equal to the default" is preserved
/// through <see cref="WasSpecified"/> and <see cref="GetSource"/>. Without it, the precedence
/// chain that the Command Line Interface Guidelines describe cannot be implemented: a tool
/// layering configuration over defaults has no way to tell which values it is allowed to
/// override.
/// </para>
/// </remarks>
public interface IParsedValues
{
    /// <summary>Gets the names that have a bound value, in declaration order.</summary>
    IReadOnlyList<string> Names { get; }

    /// <summary>
    /// Gets the tokens left unparsed: either everything after a <c>--</c> separator, or every
    /// token a command with <see cref="CommandDescriptor.AllowUnmatchedTokens"/> did not
    /// recognize.
    /// </summary>
    /// <remarks>
    /// The pass-through channel for a command that forwards a tail of arguments to another
    /// tool, as in <c>run -- --flag-for-the-other-thing</c>. When the command declares
    /// <see cref="CommandDescriptor.AllowUnmatchedTokens"/>, unknown options and excess operands
    /// before <c>--</c> join the same list in source order instead of becoming usage errors.
    /// </remarks>
    IReadOnlyList<string> UnparsedTokens { get; }

    /// <summary>
    /// Determines whether the value was supplied explicitly on the command line.
    /// </summary>
    /// <param name="name">The declared option or argument name.</param>
    /// <returns>
    /// <see langword="true"/> only for <see cref="ValueSource.CommandLine"/>. An environment
    /// variable, a configuration source, or a default all return <see langword="false"/>.
    /// </returns>
    bool WasSpecified(string name);

    /// <summary>
    /// Gets where the bound value came from.
    /// </summary>
    /// <param name="name">The declared option or argument name.</param>
    /// <returns>The source, or <see cref="ValueSource.None"/> when nothing is bound.</returns>
    ValueSource GetSource(string name);

    /// <summary>
    /// Gets how many times an option occurred on the command line.
    /// </summary>
    /// <param name="name">The declared option name.</param>
    /// <returns>
    /// The occurrence count, which is what a countable flag such as <c>-vvv</c> is read
    /// through. Zero when the option was absent.
    /// </returns>
    int GetOccurrenceCount(string name);

    /// <summary>
    /// Attempts to get the single bound value without converting its type.
    /// </summary>
    /// <param name="name">The declared option or argument name.</param>
    /// <param name="value">The bound value, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if a value is bound.</returns>
    bool TryGetRawValue(string name, out object? value);

    /// <summary>
    /// Gets every bound value for a repeatable or variadic declaration.
    /// </summary>
    /// <param name="name">The declared option or argument name.</param>
    /// <returns>The values in the order supplied, or an empty list.</returns>
    IReadOnlyList<object?> GetRawValues(string name);

    /// <summary>
    /// Determines whether a flag is set.
    /// </summary>
    /// <param name="name">The declared option name.</param>
    /// <returns><see langword="true"/> if the bound value is boolean <see langword="true"/>.</returns>
    bool HasFlag(string name)
        => TryGetRawValue(name, out var value) && value is true;

    /// <summary>
    /// Attempts to get the single bound value as <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">The expected type, matching the declared value type.</typeparam>
    /// <param name="name">The declared option or argument name.</param>
    /// <param name="value">The value, or the default of <typeparamref name="T"/>.</param>
    /// <returns><see langword="true"/> if a value is bound and is a <typeparamref name="T"/>.</returns>
    bool TryGetValue<T>(string name, out T? value)
    {
        if (TryGetRawValue(name, out var raw) && raw is T typed)
        {
            value = typed;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Gets the single bound value as <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">The expected type, matching the declared value type.</typeparam>
    /// <param name="name">The declared option or argument name.</param>
    /// <returns>The value.</returns>
    /// <exception cref="InvalidOperationException">
    /// Nothing is bound under <paramref name="name"/>, or the bound value is not a
    /// <typeparamref name="T"/>. Both indicate a mismatch between the descriptor and the code
    /// reading it, so this is a programming error rather than bad user input.
    /// </exception>
    T GetValue<T>(string name)
    {
        if (!TryGetRawValue(name, out var raw))
        {
            throw new InvalidOperationException(
                $"No value is bound for '{name}'. Declare a default, mark it required, or use GetValueOrDefault.");
        }

        if (raw is not T typed)
        {
            throw new InvalidOperationException(
                $"Value for '{name}' is {raw?.GetType().Name ?? "null"}, not {typeof(T).Name}. " +
                "Check that the declared value type matches the type being read.");
        }

        return typed;
    }

    /// <summary>
    /// Gets the single bound value, or a fallback when nothing is bound.
    /// </summary>
    /// <typeparam name="T">The expected type.</typeparam>
    /// <param name="name">The declared option or argument name.</param>
    /// <param name="fallback">The value to return when nothing is bound.</param>
    /// <returns>The bound value, or <paramref name="fallback"/>.</returns>
    T? GetValueOrDefault<T>(string name, T? fallback = default)
        => TryGetValue<T>(name, out var value) ? value : fallback;

    /// <summary>
    /// Gets every bound value as <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T">The expected element type.</typeparam>
    /// <param name="name">The declared option or argument name.</param>
    /// <returns>The values in the order supplied, skipping any that are not a <typeparamref name="T"/>.</returns>
    IReadOnlyList<T> GetValues<T>(string name)
    {
        var raw = GetRawValues(name);
        if (raw.Count == 0)
        {
            return [];
        }

        var result = new List<T>(raw.Count);
        foreach (var item in raw)
        {
            if (item is T typed)
            {
                result.Add(typed);
            }
        }

        return result;
    }
}
