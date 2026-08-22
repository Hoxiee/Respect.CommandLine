using System.Text.Json;
using Sample.Cli;

namespace Respect.CommandLine.Integration.Tests;

/// <summary>The real host, wired to writers a test can read, with the real plugin loader beside it.</summary>
/// <remarks>
/// Shared rather than duplicated per test class so that every integration test drives the same
/// application a user runs. <see cref="AcmeHost.Create"/> is the host's own entry point; nothing
/// here rebuilds a simplified version of it.
/// </remarks>
internal sealed class TestHost(CommandLineApplication application, StringWriter output, StringWriter error)
    : IDisposable
{
    public CommandLineApplication Application { get; } = application;

    /// <summary>Where the build drops the plugin, which this project deliberately does not reference.</summary>
    public static string PluginPath => Path.Combine(AppContext.BaseDirectory, "plugins", "Sample.Plugin.dll");

    public PluginLoader Loader { get; private set; } = new();

    public string Output => output.ToString();

    public string Error => error.ToString();

    public static TestHost Create()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        return new TestHost(AcmeHost.Create(output, error), output, error);
    }

    public bool LoadPlugin() => Loader.Load(PluginPath, Application.Registry, Application.Handlers);

    public void UnloadPlugins()
    {
        Loader.Dispose();
        Loader = new PluginLoader();
    }

    public void Reset()
    {
        _ = output.GetStringBuilder().Clear();
        _ = error.GetStringBuilder().Clear();
    }

    public ValueTask<int> RunAsync(string[] arguments)
        => Application.RunAsync(arguments, TestContext.Current.CancellationToken);

    public async ValueTask<JsonDocument> RunJsonAsync(string[] arguments)
    {
        Reset();
        _ = await RunAsync(arguments);

        return JsonDocument.Parse(Output);
    }

    public void Dispose()
    {
        Loader.Dispose();
        output.Dispose();
        error.Dispose();
    }
}
