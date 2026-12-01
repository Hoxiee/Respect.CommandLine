using System.Text;
using System.Text.Json;
using Sample.Cli;

// This assembly claims a contract version no host will ever speak. That makes it the fixture for
// the rejection path below — a plugin built against an unknown contract — without a fourth sample
// project whose only purpose would be to be refused.
[assembly: Respect.CommandLine.PluginContract(int.MaxValue)]

namespace Respect.CommandLine.Integration.Tests;

/// <summary>
/// The end-to-end proof of the requirement this framework exists for: an assembly compiled
/// separately, referencing only the contract package, loaded after the host has started, whose
/// commands then behave exactly like the built-in ones.
/// </summary>
/// <remarks>
/// Everything here goes through the real host (<see cref="AcmeHost"/>) and the real loader
/// (<see cref="PluginLoader"/>). The plugin is not referenced by this project: it reaches the
/// process only through <see cref="System.Runtime.Loader.AssemblyLoadContext"/>, so a test that
/// passes cannot be passing because the compiler linked the types in.
/// </remarks>
public sealed class PluginTests
{

    [Fact]
    public void ThePluginIsBuiltButNotReferenced()
    {
        Assert.True(File.Exists(TestHost.PluginPath), $"The plugin was not copied to {TestHost.PluginPath}.");

        // If this project referenced it, the type would already be loadable by name.
        Assert.Null(Type.GetType("Sample.Plugin.SamplePlugin, Sample.Plugin"));
    }

    [Fact]
    public async Task ACommandThatArrivedAtRunTimeRuns()
    {
        using var host = TestHost.Create();

        Assert.True(host.LoadPlugin());

        var exitCode = await host.RunAsync(["greet", "--loud", "world"]);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("HELLO, WORLD!", host.Output);
        Assert.Equal(string.Empty, host.Error);
    }

    [Fact]
    public async Task APluginMountsASubcommandInsideACommandItHasNeverSeen()
    {
        using var host = TestHost.Create();

        _ = host.LoadPlugin();

        // `build` belongs to the host and the plugin has no descriptor for it. The relationship
        // is expressed by ParentPath in the contribution, which is why inline Subcommands are
        // not sufficient on their own.
        var exitCode = await host.RunAsync(["build", "wasm", "-O", "2"]);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("Building for WebAssembly at -O2.", host.Output);
    }

    [Fact]
    public async Task TheBuiltInCommandStillWorksWithAPluginMountedInsideIt()
    {
        using var host = TestHost.Create();

        _ = host.LoadPlugin();

        var exitCode = await host.RunAsync(["build", "App.csproj", "-j", "4"]);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("jobs = 4", host.Output);
    }

    [Fact]
    public async Task APluginCommandIsInHelpAndInTheJsonDescriptorTree()
    {
        using var host = TestHost.Create();

        _ = host.LoadPlugin();

        var exitCode = await host.RunAsync(["--help"]);

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains("greet", host.Output);

        using var json = await host.RunJsonAsync(["build", "--help", "--json"]);

        var names = json.RootElement
            .GetProperty("data").GetProperty("command").GetProperty("subcommands")
            .EnumerateArray().Select(s => s.GetProperty("name").GetString()).ToArray();

        // Introspection is free because the model is serializable: a GUI shell building a command
        // palette sees the plugin's command in the same tree, without loading the plugin itself.
        Assert.Contains("wasm", names);
    }

    [Fact]
    public async Task APluginCommandCompletes()
    {
        using var host = TestHost.Create();

        _ = host.LoadPlugin();

        var exitCode = await host.RunAsync(["completion", "complete", "--", "acme build w"]);

        Assert.Equal(ExitCodes.Success, exitCode);

        // The generated shell script holds no command names, so this is the whole reason a
        // plugin's command completes without anything being regenerated.
        Assert.Contains("wasm", host.Output);
    }

    [Fact]
    public async Task ACommandDeclaredWithoutAHandlerReportsItselfRatherThanCrashing()
    {
        using var host = TestHost.Create();

        _ = host.LoadPlugin();

        var exitCode = await host.RunAsync(["broken"]);

        Assert.Equal(ExitCodes.Failure, exitCode);
        Assert.Contains(DiagnosticCodes.NoHandler, host.Error);
    }

    [Fact]
    public async Task UnloadingAPluginTakesItsCommandsWithIt()
    {
        using var host = TestHost.Create();

        _ = host.LoadPlugin();
        Assert.Equal(ExitCodes.Success, await host.RunAsync(["greet"]));

        host.UnloadPlugins();
        host.Reset();

        var exitCode = await host.RunAsync(["greet"]);

        // Not an error about a missing handler — the command is gone from the catalog entirely,
        // which is what makes a plugin replaceable rather than merely disableable.
        Assert.Equal(ExitCodes.UsageError, exitCode);
        Assert.Contains(DiagnosticCodes.UnknownCommand, host.Error);
    }

    [Fact]
    public async Task ThePluginCanBeLoadedAgainAfterBeingUnloaded()
    {
        using var host = TestHost.Create();

        _ = host.LoadPlugin();
        host.UnloadPlugins();
        Assert.True(host.LoadPlugin());
        host.Reset();

        Assert.Equal(ExitCodes.Success, await host.RunAsync(["greet"]));
        Assert.Contains("Hello, world.", host.Output);
    }

    [Fact]
    public async Task AnAssemblyThatDeclaresNoContractIsReportedNotLoaded()
    {
        using var host = TestHost.Create();

        // The host's own executable: real, loadable, and not a plugin. Nothing of it is touched
        // beyond its metadata, which is the difference an assembly attribute buys — the old
        // per-type check had to load types to discover that none of them were wanted.
        var loaded = host.Loader.Load(
            Path.Combine(AppContext.BaseDirectory, "acme.dll"),
            host.Application.Registry,
            host.Application.Handlers);

        Assert.False(loaded);

        var diagnostic = Assert.Single(host.Loader.Diagnostics);

        Assert.Equal(PluginLoader.PluginLoadFailed, diagnostic.Code);
        Assert.Contains("no plugin contract version", diagnostic.Message, StringComparison.Ordinal);

        // And it says what the author has to add: "unknown contract" alone is not actionable.
        Assert.Contains("PluginContract", diagnostic.Message, StringComparison.Ordinal);

        // The host is unharmed.
        Assert.Equal(ExitCodes.Success, await host.RunAsync(["build", "App.csproj"]));
    }

    [Fact]
    public async Task AnAssemblyDeclaringAnUnsupportedContractIsReportedNotLoaded()
    {
        using var host = TestHost.Create();

        // The test assembly, which declares int.MaxValue at the top of this file.
        var loaded = host.Loader.Load(
            typeof(PluginTests).Assembly.Location, host.Application.Registry, host.Application.Handlers);

        Assert.False(loaded);

        var diagnostic = Assert.Single(host.Loader.Diagnostics);

        Assert.Equal(PluginLoader.PluginLoadFailed, diagnostic.Code);
        Assert.Contains(
            $"contract version {int.MaxValue} is not supported", diagnostic.Message, StringComparison.Ordinal);

        // Both numbers, so the author can see which way the mismatch runs.
        Assert.Contains(
            $"{ContractVersion.MinimumSupported}-{ContractVersion.Current}",
            diagnostic.Message,
            StringComparison.Ordinal);

        Assert.Equal(ExitCodes.Success, await host.RunAsync(["build", "App.csproj"]));
    }

    [Fact]
    public async Task APluginTheHostRefusedIsReportedByTheRunItself()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        using var loader = new PluginLoader();
        var application = AcmeHost.Create(output, error, (registry, handlers) =>
        {
            _ = loader.Load(Path.Combine(AppContext.BaseDirectory, "acme.dll"), registry, handlers);

            return loader.Diagnostics;
        });

        var exitCode = await application.RunAsync(
            ["--json", "build", "App.csproj"], TestContext.Current.CancellationToken);

        Assert.Equal(ExitCodes.Success, exitCode);

        // Why ApplicationOptions.InitialDiagnostics is worth having: the loader's complaint is
        // inside the envelope a script parses rather than on a line of prose in front of it.
        using var json = JsonDocument.Parse(output.ToString());
        var diagnostic = Assert.Single(json.RootElement.GetProperty("diagnostics").EnumerateArray().ToArray());

        Assert.Equal(PluginLoader.PluginLoadFailed, diagnostic.GetProperty("code").GetString());
    }

    [Fact]
    public void ARenamedPluginAssemblyStillLoads()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"respect-plugin-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(directory);
            var renamed = Path.Combine(directory, "renamed-plugin.dll");
            File.Copy(TestHost.PluginPath, renamed);

            using (var host = TestHost.Create())
            {
                Assert.True(host.Loader.Load(renamed, host.Application.Registry, host.Application.Handlers));
            }
        }
        finally
        {
            DeleteWhenUnloaded(directory);
        }
    }

    /// <summary>Windows keeps a loaded assembly file locked until the collectible context is
    /// collected; deleting immediately after Dispose is a race that Unix does not expose.</summary>
    private static void DeleteWhenUnloaded(string directory)
    {
        for (var attempt = 0; attempt < 20 && Directory.Exists(directory); attempt++)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (attempt == 19)
                {
                    throw;
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(50);
            }
        }
    }

    [Fact]
    public void UnloadingReleasesThePluginAssemblyWhileTheHostStaysAlive()
    {
        using var host = TestHost.Create();
        var reference = LoadAndUnload(host);

        for (var i = 0; reference.IsAlive && i < 12; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        // Keep the application and its handler registry alive while collecting. If the resolver's
        // removal token was lost, that registry is precisely what retains the collectible context.
        GC.KeepAlive(host.Application);
        Assert.False(reference.IsAlive, "The plugin's load context was still alive after unloading.");
    }

    // Kept out of the test body so that no local of the plugin's types is on the calling frame.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LoadAndUnload(TestHost host)
    {
        _ = host.LoadPlugin();

        var context = AssemblyLoadContext.All.Single(
            c => c.Assemblies.Any(a => a.GetName().Name == "Sample.Plugin"));

        var reference = new WeakReference(context);

        host.UnloadPlugins();

        return reference;
    }
}
