using Sample.Cli;

// ---------------------------------------------------------------------------
// The whole program. Commands come from two places and the difference is not
// visible from here: two of them are declared in AcmeHost, the rest arrive from
// whatever assemblies happen to be in ./plugins when the process starts.
// ---------------------------------------------------------------------------

using var plugins = new PluginLoader();

var application = AcmeHost.Create(loadPlugins: (registry, handlers) =>
{
    _ = plugins.LoadDirectory(Path.Combine(AppContext.BaseDirectory, "plugins"), registry, handlers);

    // Handed to the application rather than printed here: a plugin that would not load is
    // something the run reports, so it obeys --json and --no-color like everything else.
    return plugins.Diagnostics;
});

return await application.RunAsync(args).ConfigureAwait(false);
