using Microsoft.AspNetCore.Http;

namespace Respect.CommandLine;

/// <summary>
/// Configures the Streamable HTTP MCP endpoint mapped by <c>MapRespectMcp</c>.
/// </summary>
/// <remarks>
/// The endpoint path defaults to <c>/mcp</c>. Origin and Host checks are enforced before
/// authorization and protocol handling; the default Origin policy accepts only same-origin
/// browser requests while non-browser requests without an Origin header are allowed. When
/// <see cref="AllowedHosts"/> is <see langword="null"/>, only loopback Host headers are accepted,
/// which protects local deployments from DNS rebinding; hosted deployments must set an explicit
/// allowlist.
/// </remarks>
public sealed record McpHttpOptions
{
    /// <summary>Gets the request path the endpoint is mapped on. Defaults to <c>/mcp</c>.</summary>
    /// <remarks>The path must start with <c>/</c>.</remarks>
    public string Path { get; init; } = "/mcp";

    /// <summary>
    /// Gets the MCP projection options used when the endpoint creates its own server from a
    /// <see cref="CommandLineApplication"/> or <see cref="StaticCommandLineApplication"/>.
    /// </summary>
    public McpOptions Mcp { get; init; } = new();

    /// <summary>
    /// Gets the browser origins allowed to call the endpoint, or <see langword="null"/> to require
    /// a same-origin request.
    /// </summary>
    /// <remarks>
    /// Entries are exact origins such as <c>https://app.example.com</c>; <c>*</c> allows every
    /// origin. An Origin header is only checked when the request sends one, so non-browser clients
    /// that omit it are unaffected. Requests with a disallowed Origin receive HTTP 403.
    /// </remarks>
    public IReadOnlyList<string>? AllowedOrigins { get; init; }

    /// <summary>
    /// Gets the Host header values accepted by the endpoint, or <see langword="null"/> to accept
    /// only loopback hosts.
    /// </summary>
    /// <remarks>
    /// When <see langword="null"/>, <c>localhost</c>, <c>127.0.0.1</c>, and <c>::1</c> (with or
    /// without a port, including bracketed IPv6) are accepted and every other Host is rejected
    /// with HTTP 403. Set an explicit allowlist when the endpoint is reachable through a fixed
    /// host name. Entries match the Host header with or without an explicit port, or the host name
    /// alone. <c>*.example.com</c> allows subdomains and <c>*</c> explicitly allows any host.
    /// </remarks>
    public IReadOnlyList<string>? AllowedHosts { get; init; }

    /// <summary>
    /// Gets the largest accepted POST request body in bytes, or <see langword="null"/> to reuse
    /// <see cref="McpOptions.MaxFrameBytes"/>.
    /// </summary>
    public int? MaxRequestBodyBytes { get; init; }

    /// <summary>
    /// Gets the maximum number of legacy sessions retained in memory. Defaults to 1024.
    /// </summary>
    /// <remarks>
    /// A new legacy <c>initialize</c> request receives HTTP 503 when the limit is reached and no
    /// expired sessions can be evicted. Modern stateless requests do not consume session slots.
    /// </remarks>
    public int MaxSessions { get; init; } = 1024;

    /// <summary>
    /// Gets how long a legacy session may remain idle before opportunistic eviction. Defaults to
    /// 30 minutes.
    /// </summary>
    /// <remarks>
    /// Idle sessions are pruned when sessions are looked up or created. Sessions with in-flight
    /// requests or open GET event streams are not considered idle.
    /// </remarks>
    public TimeSpan SessionIdleTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Gets the maximum number of concurrent GET Server-Sent Events streams. Defaults to 64.
    /// </summary>
    /// <remarks>Additional GET requests receive HTTP 503 until an existing stream closes.</remarks>
    public int MaxEventStreams { get; init; } = 64;

    /// <summary>
    /// Gets an optional authorization hook called for every accepted request before protocol
    /// handling.
    /// </summary>
    /// <remarks>
    /// Return <see cref="McpHttpAuthorizationResult.Allow"/> to continue or
    /// <see cref="McpHttpAuthorizationResult.Deny"/> to reject the request with its status code.
    /// ASP.NET Core endpoint conventions such as <c>RequireAuthorization()</c> also apply.
    /// </remarks>
    public McpHttpAuthorizationHandler? AuthorizeAsync { get; init; }
}

/// <summary>Authorizes one Streamable HTTP MCP request.</summary>
/// <param name="context">The current HTTP context, including headers and user.</param>
/// <param name="cancellationToken">Cancels the authorization check.</param>
/// <returns>The authorization decision.</returns>
public delegate ValueTask<McpHttpAuthorizationResult> McpHttpAuthorizationHandler(
    HttpContext context,
    CancellationToken cancellationToken);

/// <summary>The decision returned by an <see cref="McpHttpAuthorizationHandler"/>.</summary>
public sealed record McpHttpAuthorizationResult
{
    /// <summary>Gets a value indicating whether the request may proceed.</summary>
    public bool Allowed { get; init; }

    /// <summary>Gets the HTTP status code used when the request is denied.</summary>
    public int StatusCode { get; init; } = StatusCodes.Status401Unauthorized;

    /// <summary>Gets an optional error message returned in the JSON error body.</summary>
    public string? Error { get; init; }

    /// <summary>Gets the shared allow decision.</summary>
    public static McpHttpAuthorizationResult Allow { get; } = new() { Allowed = true };

    /// <summary>Creates a deny decision.</summary>
    /// <param name="statusCode">The HTTP status code, defaulting to 401 Unauthorized.</param>
    /// <param name="error">An optional error message.</param>
    /// <returns>The deny decision.</returns>
    public static McpHttpAuthorizationResult Deny(
        int statusCode = StatusCodes.Status401Unauthorized,
        string? error = null)
        => new() { Allowed = false, StatusCode = statusCode, Error = error };
}
