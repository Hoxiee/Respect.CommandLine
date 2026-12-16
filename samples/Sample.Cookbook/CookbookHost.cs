using Respect.CommandLine;
using Respect.CommandLine.Typed;

namespace Sample.Cookbook;

/// <summary>
/// The application used by the cookbook: a static CLI with typed and dynamic examples, completion,
/// and MCP projection.
/// </summary>
public static class CookbookHost
{
    /// <summary>Builds the cookbook application.</summary>
    public static StaticCommandLineApplication Create() =>
        StaticCommandLineApplication.Create(
                "cookbook",
                "1.0.0",
                "Runnable examples for the Respect.CommandLine cookbook.")
            .Configure(options => options with
            {
                Converters = options.Converters.With(GreetArgs.Converters),
            })
            .Command(BuildCommand.Create(), new BuildHandler())
            .Command(GreetArgs.Descriptor, new TypedCommandHandler<GreetArgs>(new GreetHandler()))
            .Command(RepoCommand.Create())
            .Handler(RepoCommand.SyncId, new RepoSyncHandler())
            .Command(
                CommandBuilder.Create("cookbook.self-check", "self-check")
                    .Hidden()
                    .Summary("Run in-process checks for dynamic hosts, plugins, testing, captured output, and observability.")
                    .Build(),
                SelfCheck.HandleAsync)
            .Validator(BuildCommand.Id, BuildCommand.Validate)
            .AddCompletion([new BranchProvider()])
            .AddMcp(new McpOptions
            {
                ServerTitle = "Cookbook sample",
                Instructions = "Use the cookbook commands to see the Respect.CommandLine command model.",
                Security = new McpSecurityOptions
                {
                    AllowedTools = ["cookbook.*"],
                    DeniedTools = ["cookbook.self-check"],
                    Confirmation = McpConfirmationPolicy.Destructive,
                    ConfirmationTimeout = TimeSpan.FromSeconds(30),
                },
            })
            .Build();
}
