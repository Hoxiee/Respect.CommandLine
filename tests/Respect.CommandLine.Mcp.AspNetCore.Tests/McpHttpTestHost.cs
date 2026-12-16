using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Respect.CommandLine;
using Xunit;

namespace Respect.CommandLine.Mcp.AspNetCore.Tests;

internal sealed class McpHttpTestHost : IAsyncDisposable
{
    internal const string AcceptBoth = "application/json, text/event-stream";

    private readonly WebApplication _application;

    private McpHttpTestHost(WebApplication application, Uri baseUri)
    {
        _application = application;
        BaseUri = baseUri;
    }

    internal Uri BaseUri { get; }

    internal string Origin => BaseUri.GetLeftPart(UriPartial.Authority);

    internal HttpClient CreateClient() => new()
    {
        BaseAddress = BaseUri,
        Timeout = TimeSpan.FromSeconds(15),
    };

    internal static Task<McpHttpTestHost> StartAsync(
        StaticCommandLineApplication commandLine,
        McpHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        return StartCoreAsync(services => services.AddRespectMcp(commandLine, options));
    }

    internal static Task<McpHttpTestHost> StartAsync(
        CommandLineApplication application,
        McpHttpOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(application);
        return StartCoreAsync(services => services.AddRespectMcp(application, options));
    }

    private static async Task<McpHttpTestHost> StartCoreAsync(Action<IServiceCollection> configureServices)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = "Respect.CommandLine.Mcp.AspNetCore.Tests",
            EnvironmentName = "Development",
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        configureServices(builder.Services);

        var application = builder.Build();
        application.MapRespectMcp();

        await application.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        var addresses = application.Services
            .GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()?.Addresses;

        Assert.NotNull(addresses);
        var address = Assert.Single(addresses!);
        return new McpHttpTestHost(application, new Uri(address));
    }

    internal static HttpRequestMessage Post(
        string json,
        string? sessionId = null,
        string? accept = AcceptBoth,
        string? contentType = "application/json",
        string? origin = null,
        string? host = null,
        string path = "/mcp")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, Encoding.UTF8),
        };

        request.Content.Headers.ContentType = contentType is null
            ? null
            : MediaTypeHeaderValue.Parse(contentType);

        if (accept is not null)
        {
            request.Headers.TryAddWithoutValidation("Accept", accept);
        }

        if (sessionId is not null)
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }

        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        if (host is not null)
        {
            request.Headers.Host = host;
        }

        return request;
    }

    internal static HttpRequestMessage Get(
        string? sessionId = null,
        string? accept = "text/event-stream",
        string path = "/mcp")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);

        if (accept is not null)
        {
            request.Headers.TryAddWithoutValidation("Accept", accept);
        }

        if (sessionId is not null)
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }

        return request;
    }

    internal static HttpRequestMessage Delete(string? sessionId, string path = "/mcp")
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, path);

        if (sessionId is not null)
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }

        return request;
    }

    internal static async Task<JsonObject> ReadJsonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonNode.Parse(text)!.AsObject();
    }

    internal static string? GetSessionId(HttpResponseMessage response)
        => response.Headers.TryGetValues("Mcp-Session-Id", out var values)
            ? Assert.Single(values)
            : null;

    internal static List<JsonNode> ParseSseNodes(string text)
    {
        var events = new List<JsonNode>();
        var data = new StringBuilder();
        using var reader = new StringReader(text);

        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    events.Add(JsonNode.Parse(data.ToString())!);
                    data.Clear();
                }

                continue;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                {
                    data.Append('\n');
                }

                data.Append(line[5..].TrimStart());
            }
        }

        if (data.Length > 0)
        {
            events.Add(JsonNode.Parse(data.ToString())!);
        }

        return events;
    }

    internal static List<JsonObject> ParseSse(string text)
        => ParseSseNodes(text).Select(node => node.AsObject()).ToList();

    internal static async Task<JsonNode?> ReadSseNodeAsync(
        StreamReader reader,
        CancellationToken cancellationToken)
    {
        var data = new StringBuilder();

        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    return JsonNode.Parse(data.ToString());
                }

                continue;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                {
                    data.Append('\n');
                }

                data.Append(line[5..].TrimStart());
            }
        }

        return data.Length > 0 ? JsonNode.Parse(data.ToString()) : null;
    }

    internal static async Task<JsonObject?> ReadSseEventAsync(
        StreamReader reader,
        CancellationToken cancellationToken)
        => (await ReadSseNodeAsync(reader, cancellationToken).ConfigureAwait(false))?.AsObject();

    public async ValueTask DisposeAsync()
    {
        await _application.StopAsync().ConfigureAwait(false);
        await _application.DisposeAsync().ConfigureAwait(false);
    }
}

internal static class McpHttpWire
{
    internal const string ModernMetaJson =
        """{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{},"io.modelcontextprotocol/clientInfo":{"name":"tests","version":"1.0"}}""";

    internal static string Request(int id, string method, string? parametersJson = null)
    {
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
        };

        if (parametersJson is not null)
        {
            request["params"] = JsonNode.Parse(parametersJson);
        }

        return request.ToJsonString();
    }

    internal static string Initialize(
        int id = 1,
        string protocolVersion = "2025-06-18",
        string capabilitiesJson = "{}")
    {
        var parameters = new JsonObject
        {
            ["protocolVersion"] = protocolVersion,
            ["capabilities"] = JsonNode.Parse(capabilitiesJson),
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "tests",
                ["version"] = "1.0",
            },
        };

        return Request(id, "initialize", parameters.ToJsonString());
    }

    internal static string Notification(string method, string? parametersJson = null)
    {
        var notification = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };

        if (parametersJson is not null)
        {
            notification["params"] = JsonNode.Parse(parametersJson);
        }

        return notification.ToJsonString();
    }

    internal static string ModernRequest(
        int id,
        string method,
        string? parametersJson = null,
        string? extraMetaJson = null)
    {
        var parameters = parametersJson is null
            ? new JsonObject()
            : JsonNode.Parse(parametersJson)!.AsObject();

        var meta = JsonNode.Parse(ModernMetaJson)!.AsObject();

        if (extraMetaJson is not null)
        {
            foreach (var pair in JsonNode.Parse(extraMetaJson)!.AsObject())
            {
                meta[pair.Key] = pair.Value?.DeepClone();
            }
        }

        parameters["_meta"] = meta;
        return Request(id, method, parameters.ToJsonString());
    }

    internal static string Batch(params string[] messages)
    {
        var array = new JsonArray();

        foreach (var message in messages)
        {
            array.Add(JsonNode.Parse(message));
        }

        return array.ToJsonString();
    }
}
