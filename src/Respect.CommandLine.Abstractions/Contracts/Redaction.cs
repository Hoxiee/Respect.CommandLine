using System.Collections.Immutable;
using System.Text;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// Well-known values used by the redaction pipeline.
/// </summary>
public static class Redaction
{
    /// <summary>
    /// The default replacement written in place of a secret. A redactor may select a different
    /// marker when a secret literally contains this text.
    /// </summary>
    public const string Marker = "[REDACTED]";
}

/// <summary>
/// Remembers values that must never appear in rendered output and replaces them in text,
/// diagnostics, structured data, and completion questions.
/// </summary>
/// <remarks>
/// <para>
/// A command declares secret values with <see cref="OptionDescriptor.Secret"/> and
/// <see cref="ArgumentDescriptor.Secret"/>; a host can add values discovered at run time (an
/// access token obtained during the invocation, for example) through
/// <see cref="CommandContext.Redaction"/>. Redaction is deliberately applied at the rendering
/// and export boundary rather than to the bound values a handler reads: the command still needs
/// the real value to do its work.
/// </para>
/// <para>
/// Matching is ordinal and merges overlaps by taking the earliest occurrence and, among secrets
/// that start at the same position, the longest one. The replacement marker is chosen so that it
/// cannot itself contain a secret, which keeps a replacement from recreating a secret across the
/// boundary with the surrounding text. A single redactor is safe to share between threads.
/// </para>
/// </remarks>
public sealed class SecretRedactor
{
    private const int MaxSecretLength = 64 * 1024;
    private readonly object _gate = new();
    private Snapshot _snapshot = Snapshot.Empty;

    /// <summary>Creates an empty redactor.</summary>
    public SecretRedactor()
    {
    }

    /// <summary>Creates a redactor seeded with the given secrets.</summary>
    /// <param name="secrets">The values to redact; null and empty entries are ignored.</param>
    public SecretRedactor(IEnumerable<string?>? secrets)
    {
        if (secrets is null)
        {
            return;
        }

        foreach (var secret in secrets)
        {
            AddSecret(secret);
        }
    }

    /// <summary>Gets a value indicating whether any secret is registered.</summary>
    public bool HasSecrets => Volatile.Read(ref _snapshot).Secrets.Length != 0;

    /// <summary>Gets the number of registered secrets.</summary>
    public int Count => Volatile.Read(ref _snapshot).Secrets.Length;

    /// <summary>Gets the replacement marker this redactor currently writes for a secret.</summary>
    public string Marker => Volatile.Read(ref _snapshot).Marker;

    /// <summary>
    /// Registers a secret. Empty values and values longer than 64 KiB are ignored.
    /// </summary>
    /// <param name="secret">The secret value.</param>
    public void AddSecret(string? secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length > MaxSecretLength)
        {
            return;
        }

        lock (_gate)
        {
            var current = _snapshot;

            if (Array.IndexOf(current.Secrets, secret) >= 0)
            {
                return;
            }

            _snapshot = Snapshot.Create([.. current.Secrets, secret]);
        }
    }

    /// <summary>Removes a previously registered secret.</summary>
    /// <param name="secret">The secret value.</param>
    /// <returns><see langword="true"/> if the secret was present.</returns>
    public bool RemoveSecret(string? secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            return false;
        }

        lock (_gate)
        {
            var current = _snapshot;
            var index = Array.IndexOf(current.Secrets, secret);

            if (index < 0)
            {
                return false;
            }

            var remaining = new string[current.Secrets.Length - 1];
            Array.Copy(current.Secrets, 0, remaining, 0, index);
            Array.Copy(current.Secrets, index + 1, remaining, index, current.Secrets.Length - index - 1);
            _snapshot = Snapshot.Create(remaining);
            return true;
        }
    }

    /// <summary>Removes every registered secret.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _snapshot = Snapshot.Empty;
        }
    }

    /// <summary>Returns an independent copy of this redactor at its current state.</summary>
    /// <returns>The copy.</returns>
    public SecretRedactor Clone() => new(Volatile.Read(ref _snapshot).Secrets);

    /// <summary>Replaces every secret occurrence in a string.</summary>
    /// <param name="text">The text to redact.</param>
    /// <returns>The redacted text, or the original instance when nothing matched.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="text"/> is <see langword="null"/>.</exception>
    public string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var snapshot = Volatile.Read(ref _snapshot);

        return snapshot.Secrets.Length == 0 || text.Length == 0
            ? text
            : snapshot.Redact(text);
    }

    /// <summary>Replaces every secret occurrence in a JSON value tree.</summary>
    /// <param name="node">The node to copy and redact, or <see langword="null"/>.</param>
    /// <returns>A redacted copy, or the original node when no secrets are registered.</returns>
    public JsonNode? Redact(JsonNode? node)
    {
        var snapshot = Volatile.Read(ref _snapshot);

        if (node is null || snapshot.Secrets.Length == 0)
        {
            return node;
        }

        return RedactNode(node, snapshot);
    }

    /// <summary>Returns a copy of a diagnostic with its user-facing strings redacted.</summary>
    /// <param name="diagnostic">The diagnostic.</param>
    /// <returns>The redacted diagnostic, or the original instance when no secrets are registered.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="diagnostic"/> is <see langword="null"/>.</exception>
    public Diagnostic RedactDiagnostic(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        var snapshot = Volatile.Read(ref _snapshot);

        if (snapshot.Secrets.Length == 0)
        {
            return diagnostic;
        }

        ImmutableArray<string> suggestions;

        if (diagnostic.Suggestions.IsDefaultOrEmpty)
        {
            suggestions = diagnostic.Suggestions;
        }
        else
        {
            var builder = ImmutableArray.CreateBuilder<string>(diagnostic.Suggestions.Length);

            foreach (var suggestion in diagnostic.Suggestions)
            {
                builder.Add(snapshot.Redact(suggestion));
            }

            suggestions = builder.ToImmutable();
        }

        return diagnostic with
        {
            Message = snapshot.Redact(diagnostic.Message),
            Target = diagnostic.Target is null ? null : snapshot.Redact(diagnostic.Target),
            Suggestions = suggestions,
            Remedy = diagnostic.Remedy is null ? null : snapshot.Redact(diagnostic.Remedy),
            NextCommand = Redact(diagnostic.NextCommand, snapshot),
        };
    }

    /// <summary>Returns a copy of a next-command hint with its strings redacted.</summary>
    /// <param name="command">The command hint, or <see langword="null"/>.</param>
    /// <returns>The redacted hint.</returns>
    public NextCommand? Redact(NextCommand? command)
        => Redact(command, Volatile.Read(ref _snapshot));

    /// <summary>Creates a stateful session that redacts secrets split across text chunks.</summary>
    /// <returns>A new redaction session.</returns>
    public SecretRedactionSession CreateSession() => new(this);

    internal Snapshot CurrentSnapshot => Volatile.Read(ref _snapshot);

    private static NextCommand? Redact(NextCommand? command, Snapshot snapshot)
    {
        if (command is null || snapshot.Secrets.Length == 0)
        {
            return command;
        }

        ImmutableArray<string> arguments;

        if (command.Arguments.IsDefaultOrEmpty)
        {
            arguments = command.Arguments;
        }
        else
        {
            var builder = ImmutableArray.CreateBuilder<string>(command.Arguments.Length);

            foreach (var argument in command.Arguments)
            {
                builder.Add(snapshot.Redact(argument));
            }

            arguments = builder.ToImmutable();
        }

        return command with
        {
            Command = snapshot.Redact(command.Command),
            Arguments = arguments,
            Title = command.Title is null ? null : snapshot.Redact(command.Title),
            Reason = command.Reason is null ? null : snapshot.Redact(command.Reason),
        };
    }

    private static JsonNode? RedactNode(JsonNode? node, Snapshot snapshot)
    {
        switch (node)
        {
            case null:
                return null;

            case JsonObject obj:
                {
                    var copy = new JsonObject();

                    foreach (var property in obj)
                    {
                        copy[property.Key] = RedactNode(property.Value, snapshot);
                    }

                    return copy;
                }

            case JsonArray array:
                {
                    var copy = new JsonArray();

                    foreach (var item in array)
                    {
                        copy.Add(RedactNode(item, snapshot));
                    }

                    return copy;
                }

            case JsonValue value when value.TryGetValue<string>(out var text):
                return JsonValue.Create(snapshot.Redact(text));

            default:
                return node.DeepClone();
        }
    }

    internal sealed class Snapshot
    {
        internal static readonly Snapshot Empty = new([], Redaction.Marker, 0, []);

        private readonly Dictionary<char, string[]> _byFirst;

        private Snapshot(string[] secrets, string marker, int maxLength, Dictionary<char, string[]> byFirst)
        {
            Secrets = secrets;
            Marker = marker;
            MaxLength = maxLength;
            _byFirst = byFirst;
        }

        internal string[] Secrets { get; }

        internal string Marker { get; }

        internal int MaxLength { get; }

        internal static Snapshot Create(string[] secrets)
        {
            if (secrets.Length == 0)
            {
                return Empty;
            }

            var sorted = secrets
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(secret => secret.Length)
                .ThenBy(secret => secret, StringComparer.Ordinal)
                .ToArray();

            var byFirst = new Dictionary<char, List<string>>(sorted.Length);
            var maxLength = 0;

            foreach (var secret in sorted)
            {
                maxLength = Math.Max(maxLength, secret.Length);
                var key = secret[0];

                if (!byFirst.TryGetValue(key, out var list))
                {
                    list = [];
                    byFirst.Add(key, list);
                }

                list.Add(secret);
            }

            var groups = new Dictionary<char, string[]>(byFirst.Count);

            foreach (var pair in byFirst)
            {
                groups.Add(pair.Key, [.. pair.Value]);
            }

            return new Snapshot(sorted, ChooseMarker(sorted), maxLength, groups);
        }

        internal bool TryMatch(string text, int index, out int length)
        {
            if (_byFirst.TryGetValue(text[index], out var candidates))
            {
                var remaining = text.AsSpan(index);

                foreach (var candidate in candidates)
                {
                    if (remaining.StartsWith(candidate.AsSpan(), StringComparison.Ordinal))
                    {
                        length = candidate.Length;
                        return true;
                    }
                }
            }

            length = 0;
            return false;
        }

        internal string Redact(string text)
        {
            StringBuilder? builder = null;
            var cursor = 0;
            var covered = 0;
            var matchStart = -1;

            for (var index = 0; index < text.Length; index++)
            {
                if (covered == 0)
                {
                    if (matchStart >= 0)
                    {
                        builder ??= new StringBuilder(text.Length);
                        builder.Append(text, cursor, matchStart - cursor);
                        builder.Append(Marker);
                        cursor = index;
                        matchStart = -1;
                    }

                    if (TryMatch(text, index, out var length))
                    {
                        matchStart = index;
                        covered = length;
                    }
                }
                else if (TryMatch(text, index, out var length))
                {
                    covered = Math.Max(covered, length);
                }

                if (covered > 0)
                {
                    covered--;
                }
            }

            if (matchStart >= 0)
            {
                builder ??= new StringBuilder(text.Length);
                builder.Append(text, cursor, matchStart - cursor);
                builder.Append(Marker);
                cursor = text.Length;
            }

            if (builder is null)
            {
                return text;
            }

            builder.Append(text, cursor, text.Length - cursor);
            return builder.ToString();
        }

        private static string ChooseMarker(string[] secrets)
        {
            var candidate = Redaction.Marker;

            if (!ContainsAnySecret(candidate, secrets))
            {
                return candidate;
            }

            for (var code = 0x21; code <= 0xFFFF; code++)
            {
                if (code is >= 0xD800 and <= 0xDFFF)
                {
                    continue;
                }

                var character = (char)code;
                var marker = new string(character, 3);

                if (!ContainsAnySecret(marker, secrets))
                {
                    return marker;
                }
            }

            return candidate;
        }

        private static bool ContainsAnySecret(string text, string[] secrets)
        {
            foreach (var secret in secrets)
            {
                if (text.Contains(secret, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>
/// Redacts a stream of text chunks, holding back only the small tail that a secret could still
/// complete across the next chunk.
/// </summary>
public sealed class SecretRedactionSession
{
    private readonly SecretRedactor _owner;
    private SecretRedactor.Snapshot _snapshot;
    private string _pending = string.Empty;
    private int _covered;
    private bool _active;
    private string _activeMarker = string.Empty;

    internal SecretRedactionSession(SecretRedactor owner)
    {
        _owner = owner;
        _snapshot = owner.CurrentSnapshot;
    }

    /// <summary>
    /// Adds a chunk and returns the safe prefix that can be written immediately.
    /// </summary>
    /// <param name="text">The next chunk.</param>
    /// <returns>The redacted text safe to emit now; empty when the chunk is held for lookahead.</returns>
    public string Write(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (text.Length == 0)
        {
            return string.Empty;
        }

        var snapshot = _owner.CurrentSnapshot;

        if (!ReferenceEquals(snapshot, _snapshot))
        {
            _snapshot = snapshot;
        }

        _pending += text;
        return Drain(final: false);
    }

    /// <summary>Emits and redacts everything still held back.</summary>
    /// <returns>The remaining redacted text.</returns>
    public string Flush() => Drain(final: true);

    /// <summary>Gets whether any characters are still held for lookahead.</summary>
    public bool HasPending => _pending.Length > 0;

    private string Drain(bool final)
    {
        if (_pending.Length == 0 && !_active)
        {
            return string.Empty;
        }

        var snapshot = _snapshot;

        if (snapshot.Secrets.Length == 0 && !_active)
        {
            var all = _pending;
            _pending = string.Empty;
            return all;
        }

        var input = _pending;
        var lookahead = snapshot.MaxLength > 0 ? snapshot.MaxLength - 1 : 0;
        var count = final ? input.Length : Math.Max(0, input.Length - lookahead);
        var result = new StringBuilder(count);

        for (var index = 0; index < count; index++)
        {
            if (_covered == 0 && _active)
            {
                result.Append(_activeMarker);
                _active = false;
            }

            if (snapshot.TryMatch(input, index, out var length))
            {
                _covered = Math.Max(_covered, length);

                if (!_active)
                {
                    _active = true;
                    _activeMarker = snapshot.Marker;
                }
            }

            if (_covered > 0)
            {
                _covered--;
            }
            else
            {
                result.Append(input[index]);
            }
        }

        _pending = input[count..];

        if (final)
        {
            if (_active)
            {
                result.Append(_activeMarker);
                _active = false;
            }

            _pending = string.Empty;
        }

        return result.ToString();
    }
}
