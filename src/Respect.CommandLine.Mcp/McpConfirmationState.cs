using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

internal enum McpConfirmationTokenStatus
{
    Valid,
    Expired,
    Invalid,
    Used,
}

internal readonly record struct McpConfirmationTokenValidation(
    McpConfirmationTokenStatus Status,
    string? Key,
    string? Reason);

/// <summary>
/// Issues and validates the stateless opaque confirmation tokens used by the 2026-07-28 MRTR
/// flow. A token is bound to the tool, the converted argument tokens, an expiry, and a one-time
/// nonce so a retried approval cannot be replayed during the connection or server lifetime.
/// </summary>
internal sealed class McpConfirmationState
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<string, long> _consumed = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    internal string Issue(string toolName, IReadOnlyList<string> arguments, TimeSpan lifetime)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var milliseconds = (long)Math.Ceiling(lifetime.TotalMilliseconds);
        var expiry = milliseconds > 0 && now <= long.MaxValue - milliseconds
            ? now + milliseconds
            : long.MaxValue;

        var payload = new JsonObject
        {
            ["v"] = JsonValue.Create(1),
            ["jti"] = JsonValue.Create(RandomKey()),
            ["tool"] = JsonValue.Create(toolName),
            ["args"] = JsonValue.Create(ArgumentHash(arguments)),
            ["key"] = JsonValue.Create("confirm"),
            ["exp"] = JsonValue.Create(expiry),
        };

        var payloadBytes = Encoding.UTF8.GetBytes(payload.ToJsonString(CommandModelJson.Options));
        var encodedPayload = Base64Url(payloadBytes);
        var signature = Sign(payloadBytes);
        return encodedPayload + "." + Base64Url(signature);
    }

    internal McpConfirmationTokenValidation Validate(
        string token,
        string toolName,
        IReadOnlyList<string> arguments)
    {
        var dot = token.IndexOf('.', StringComparison.Ordinal);

        if (dot <= 0 || dot == token.Length - 1 || token.IndexOf('.', dot + 1) >= 0)
        {
            return new McpConfirmationTokenValidation(
                McpConfirmationTokenStatus.Invalid,
                null,
                "The confirmation state has an invalid format.");
        }

        byte[] payloadBytes;
        byte[] signature;

        try
        {
            payloadBytes = FromBase64Url(token[..dot]);
            signature = FromBase64Url(token[(dot + 1)..]);
        }
        catch (FormatException)
        {
            return new McpConfirmationTokenValidation(
                McpConfirmationTokenStatus.Invalid,
                null,
                "The confirmation state is not valid base64url.");
        }

        var expected = Sign(payloadBytes);

        if (signature.Length != expected.Length
            || !CryptographicOperations.FixedTimeEquals(signature, expected))
        {
            return new McpConfirmationTokenValidation(
                McpConfirmationTokenStatus.Invalid,
                null,
                "The confirmation state signature is invalid.");
        }

        JsonObject? payload;

        try
        {
            payload = JsonNode.Parse(Encoding.UTF8.GetString(payloadBytes)) as JsonObject;
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
        {
            payload = null;
        }

        if (payload is null
            || !TryGetInt32(payload["v"], out var version)
            || version != 1
            || !TryGetString(payload["jti"], out var nonce)
            || string.IsNullOrEmpty(nonce)
            || !TryGetString(payload["tool"], out var boundTool)
            || !string.Equals(boundTool, toolName, StringComparison.Ordinal)
            || !TryGetString(payload["args"], out var boundArguments)
            || !string.Equals(boundArguments, ArgumentHash(arguments), StringComparison.Ordinal)
            || !TryGetString(payload["key"], out var key)
            || string.IsNullOrEmpty(key)
            || !TryGetInt64(payload["exp"], out var expiry))
        {
            return new McpConfirmationTokenValidation(
                McpConfirmationTokenStatus.Invalid,
                null,
                "The confirmation state does not match this tool call.");
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        lock (_gate)
        {
            PruneConsumed(now);

            if (_consumed.TryGetValue(nonce!, out var usedExpiry) && usedExpiry > now)
            {
                return new McpConfirmationTokenValidation(
                    McpConfirmationTokenStatus.Used,
                    null,
                    "The confirmation state has already been used.");
            }
        }

        if (expiry <= now)
        {
            return new McpConfirmationTokenValidation(
                McpConfirmationTokenStatus.Expired,
                null,
                "The confirmation state has expired.");
        }

        lock (_gate)
        {
            if (_consumed.TryGetValue(nonce!, out var usedExpiry) && usedExpiry > now)
            {
                return new McpConfirmationTokenValidation(
                    McpConfirmationTokenStatus.Used,
                    null,
                    "The confirmation state has already been used.");
            }

            _consumed[nonce!] = expiry;
        }

        return new McpConfirmationTokenValidation(McpConfirmationTokenStatus.Valid, key, null);
    }

    private byte[] Sign(byte[] payload)
    {
        using var hmac = new HMACSHA256(_key);
        return hmac.ComputeHash(payload);
    }

    private void PruneConsumed(long now)
    {
        if (_consumed.Count == 0)
        {
            return;
        }

        List<string>? expired = null;

        foreach (var pair in _consumed)
        {
            if (pair.Value <= now)
            {
                (expired ??= []).Add(pair.Key);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var nonce in expired)
        {
            _consumed.Remove(nonce);
        }
    }

    private static string ArgumentHash(IReadOnlyList<string> arguments)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        foreach (var argument in arguments)
        {
            var length = BitConverter.GetBytes(argument.Length);

            if (!BitConverter.IsLittleEndian)
            {
                Array.Reverse(length);
            }

            hash.AppendData(length);
            hash.AppendData(Encoding.UTF8.GetBytes(argument));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static string RandomKey() => Base64Url(RandomNumberGenerator.GetBytes(16));

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        var remainder = padded.Length % 4;

        if (remainder == 2)
        {
            padded += "==";
        }
        else if (remainder == 3)
        {
            padded += "=";
        }
        else if (remainder == 1)
        {
            throw new FormatException("Invalid base64url length.");
        }

        return Convert.FromBase64String(padded);
    }

    private static bool TryGetString(JsonNode? node, out string? value)
        => McpJson.TryGetString(node, out value);

    private static bool TryGetInt32(JsonNode? node, out int value)
        => McpJson.TryGetInt32(node, out value);

    private static bool TryGetInt64(JsonNode? node, out long value)
    {
        value = 0;

        return McpJson.TryGetElement(node, out var element)
            && element.ValueKind == System.Text.Json.JsonValueKind.Number
            && element.TryGetInt64(out value);
    }
}
