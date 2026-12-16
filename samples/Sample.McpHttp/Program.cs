// Minimal Streamable HTTP host for external MCP client conformance. It listens on an ephemeral
// loopback port and prints the bound endpoint URL once Kestrel is accepting connections.
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Respect.CommandLine;

var commandLine = StaticCommandLineApplication.Create(
        "mcp-http",
        "1.0.0",
        "Proof that Respect.CommandLine MCP runs over Streamable HTTP.")
    .Command(
        "sample.greet",
        command => command
            .Summary("Greet someone.")
            .ReadOnly()
            .Argument("name", argument => argument.Required().Summary("Who to greet."))
            .Option("times", option => option
                .Takes(ValueTypeRef.Int32)
                .Default(1)
                .Summary("How many times."))
            .Flag("upper", 'u', "Shout the greeting.")
            .OutputSchema(
                """{"type":"object","properties":{"message":{"type":"string"},"times":{"type":"integer"}},"required":["message","times"],"additionalProperties":false}"""),
        context =>
        {
            var name = context.Values.GetValue<string>("name");
            var times = context.Values.GetValue<int>("times");
            var message = (context.Values.HasFlag("upper") ? "HELLO" : "Hello") + ", " + name + "!";

            for (var index = 0; index < times; index++)
            {
                context.Output.WriteLine(message);
            }

            context.Output.AddData("message", message);
            context.Output.AddData("times", times);
            return 0;
        })
    .Build();

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.AddRespectMcp(commandLine);

var app = builder.Build();
app.MapRespectMcp();

await app.StartAsync().ConfigureAwait(false);

var addresses = app.Services
    .GetRequiredService<IServer>()
    .Features.Get<IServerAddressesFeature>()?.Addresses;
var address = addresses?.FirstOrDefault()
    ?? throw new InvalidOperationException("The HTTP server did not report a bound address.");

Console.WriteLine($"RESPECT_MCP_HTTP_URL={address.TrimEnd('/')}/mcp");
await Console.Out.FlushAsync().ConfigureAwait(false);

await app.WaitForShutdownAsync().ConfigureAwait(false);
await app.DisposeAsync().ConfigureAwait(false);
return 0;
