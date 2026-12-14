namespace Respect.CommandLine.Process.Tests;

/// <summary>An in-memory <see cref="IParsedValues"/> for codec and worker tests.</summary>
internal sealed class TestValues : IParsedValues
{
    private readonly List<Entry> _entries = [];
    private readonly List<string> _unparsed = [];

    public TestValues Add(string name, ValueSource source, int occurrences, params object?[] values)
    {
        _entries.Add(new Entry(name, source, occurrences, values));
        return this;
    }

    public TestValues WithUnparsed(params string[] tokens)
    {
        _unparsed.AddRange(tokens);
        return this;
    }

    public IReadOnlyList<string> Names => _entries.Select(entry => entry.Name).ToArray();

    public IReadOnlyList<string> UnparsedTokens => _unparsed;

    public bool WasSpecified(string name) => GetSource(name) == ValueSource.CommandLine;

    public ValueSource GetSource(string name)
    {
        var entry = _entries.Find(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));
        return entry?.Source ?? ValueSource.None;
    }

    public int GetOccurrenceCount(string name)
    {
        var entry = _entries.Find(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));
        return entry?.Occurrences ?? 0;
    }

    public bool TryGetRawValue(string name, out object? value)
    {
        var entry = _entries.Find(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));

        if (entry is { Values.Length: > 0 })
        {
            value = entry.Values[0];
            return true;
        }

        value = null;
        return false;
    }

    public IReadOnlyList<object?> GetRawValues(string name)
    {
        var entry = _entries.Find(candidate => string.Equals(candidate.Name, name, StringComparison.Ordinal));
        return entry?.Values ?? [];
    }

    private sealed record Entry(string Name, ValueSource Source, int Occurrences, object?[] Values);
}
