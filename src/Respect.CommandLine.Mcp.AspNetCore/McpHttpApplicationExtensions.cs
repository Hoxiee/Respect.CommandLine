using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

#pragma warning disable RS0026 // Convenience overloads next to the explicit-options forms.

namespace Respect.CommandLine;

/// <summary>
/// Registers and maps the Streamable HTTP MCP endpoint on ASP.NET Core minimal APIs.
/// </summary>
public static class McpHttpApplicationExtensions
{
    /// <summary>
    /// Registers a mutable <see cref="CommandLineApplication"/> as the MCP catalog served over
    /// Streamable HTTP.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="application">The application whose live catalog is projected.</param>
    /// <param name="options">The endpoint options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or <paramref name="application"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddRespectMcp(
        this IServiceCollection services,
        CommandLineApplication application,
        McpHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(application);

        var resolved = options ?? new McpHttpOptions();
        return AddEndpoint(services, McpServer.Create(application, resolved.Mcp), resolved);
    }

    /// <summary>
    /// Registers a sealed <see cref="StaticCommandLineApplication"/> as the MCP catalog served
    /// over Streamable HTTP.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="application">The sealed application whose catalog is projected.</param>
    /// <param name="options">The endpoint options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or <paramref name="application"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddRespectMcp(
        this IServiceCollection services,
        StaticCommandLineApplication application,
        McpHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(application);

        var resolved = options ?? new McpHttpOptions();
        return AddEndpoint(services, McpServer.Create(application, resolved.Mcp), resolved);
    }

    /// <summary>
    /// Registers an existing <see cref="McpServer"/> as the MCP endpoint served over Streamable
    /// HTTP.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="server">The configured MCP server.</param>
    /// <param name="options">The endpoint options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The same service collection, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or <paramref name="server"/> is <see langword="null"/>.</exception>
    /// <remarks><see cref="McpHttpOptions.Mcp"/> is ignored because <paramref name="server"/> already carries its projection options.</remarks>
    public static IServiceCollection AddRespectMcp(
        this IServiceCollection services,
        McpServer server,
        McpHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(server);
        return AddEndpoint(services, server, options ?? new McpHttpOptions());
    }

    /// <summary>
    /// Maps the Streamable HTTP MCP endpoint registered with <c>AddRespectMcp</c>.
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <returns>The endpoint convention builder, for authorization and conventions.</returns>
    /// <exception cref="InvalidOperationException">No endpoint was registered with <c>AddRespectMcp</c>.</exception>
    public static IEndpointConventionBuilder MapRespectMcp(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        var endpoint = endpoints.ServiceProvider.GetService<McpHttpEndpoint>()
            ?? throw new InvalidOperationException(
                "Call AddRespectMcp before MapRespectMcp, or pass a server or application to MapRespectMcp.");

        return MapEndpoint(endpoints, endpoint);
    }

    /// <summary>
    /// Maps a Streamable HTTP MCP endpoint for an existing server.
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="server">The configured MCP server.</param>
    /// <param name="options">The endpoint options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The endpoint convention builder, for authorization and conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="server"/> is <see langword="null"/>.</exception>
    public static IEndpointConventionBuilder MapRespectMcp(
        this IEndpointRouteBuilder endpoints,
        McpServer server,
        McpHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(server);
        return MapEndpoint(endpoints, new McpHttpEndpoint(server, options ?? new McpHttpOptions()));
    }

    /// <summary>
    /// Maps a Streamable HTTP MCP endpoint for a mutable application.
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="application">The application whose live catalog is projected.</param>
    /// <param name="options">The endpoint options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The endpoint convention builder, for authorization and conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="application"/> is <see langword="null"/>.</exception>
    public static IEndpointConventionBuilder MapRespectMcp(
        this IEndpointRouteBuilder endpoints,
        CommandLineApplication application,
        McpHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(application);

        var resolved = options ?? new McpHttpOptions();
        return MapEndpoint(
            endpoints,
            new McpHttpEndpoint(McpServer.Create(application, resolved.Mcp), resolved));
    }

    /// <summary>
    /// Maps a Streamable HTTP MCP endpoint for a sealed application.
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="application">The sealed application whose catalog is projected.</param>
    /// <param name="options">The endpoint options, or <see langword="null"/> for the defaults.</param>
    /// <returns>The endpoint convention builder, for authorization and conventions.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="application"/> is <see langword="null"/>.</exception>
    public static IEndpointConventionBuilder MapRespectMcp(
        this IEndpointRouteBuilder endpoints,
        StaticCommandLineApplication application,
        McpHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(application);

        var resolved = options ?? new McpHttpOptions();
        return MapEndpoint(
            endpoints,
            new McpHttpEndpoint(McpServer.Create(application, resolved.Mcp), resolved));
    }

    private static IServiceCollection AddEndpoint(
        IServiceCollection services,
        McpServer server,
        McpHttpOptions options)
    {
        services.AddSingleton(new McpHttpEndpoint(server, options));
        return services;
    }

    private static IEndpointConventionBuilder MapEndpoint(
        IEndpointRouteBuilder endpoints,
        McpHttpEndpoint endpoint)
    {
        var builder = endpoints.Map(endpoint.Path, endpoint.HandleAsync);

        if (endpoints.ServiceProvider.GetService<IHostApplicationLifetime>() is { } lifetime)
        {
            lifetime.ApplicationStopping.Register(endpoint.Dispose);
        }

        return builder;
    }
}
