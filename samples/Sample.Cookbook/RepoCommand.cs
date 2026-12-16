using System.Collections.Immutable;
using Respect.CommandLine;

namespace Sample.Cookbook;

/// <summary>The <c>repo</c> command group with a runtime-completed branch option.</summary>
internal static class RepoCommand
{
    public const string SyncId = "cookbook.repo.sync";

    public static CommandDescriptor Create() => CommandBuilder.Create("cookbook.repo", "repo")
        .Summary("Manage repositories.")
        .Option("quiet", option => option
            .Short('q')
            .Recursive()
            .Summary("Suppress progress output (available on subcommands too)."))
        .Subcommand(SyncId, "sync", sync => sync
            .Summary("Synchronize branches with a remote.")
            .Option("branch", option => option
                .Short('b')
                .Takes(ValueTypeRef.String)
                .ValueName("NAME")
                .CompletesWith("branches")
                .Summary("Branch to synchronize."))
            .Option("push", option => option
                .Summary("Push rather than pull."))
            .Argument("remote", argument => argument
                .Optional()
                .Summary("Remote to synchronize with.")))
        .Build();
}

internal sealed class RepoSyncHandler : ICommandHandler
{
    public ValueTask<CommandResult> ExecuteAsync(CommandContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var remote = context.Values.GetValueOrDefault<string>("remote") ?? "origin";
        var branch = context.Values.GetValueOrDefault<string>("branch") ?? "main";
        var push = context.Values.HasFlag("push");
        var quiet = context.Values.HasFlag("quiet");
        var direction = push ? "push" : "pull";

        if (!quiet)
        {
            context.Output.WriteLine($"{direction} {remote}/{branch}");
        }

        context.Output.AddData("remote", remote);
        context.Output.AddData("branch", branch);
        context.Output.AddData("direction", direction);
        context.Output.AddData("quiet", quiet);

        return ValueTask.FromResult(CommandResult.Success);
    }
}

/// <summary>Supplies branch names only the host can know; registered with <c>AddCompletion</c>.</summary>
internal sealed class BranchProvider : ICompletionProvider
{
    private static readonly (string Remote, string Branch, string Summary)[] Branches =
    [
        ("origin", "main", "Default branch."),
        ("origin", "develop", "Integration branch."),
        ("upstream", "main", "Default branch."),
        ("upstream", "next", "Next release branch."),
    ];

    public string Name => "branches";

    public ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
        CompletionContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var remote = context.GetArgument("remote")?.Value;
        var items = ImmutableArray.CreateBuilder<CompletionItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (candidateRemote, branch, summary) in Branches)
        {
            var wrongRemote = remote is not null
                && !string.Equals(remote, candidateRemote, StringComparison.Ordinal);

            if (wrongRemote
                || !branch.StartsWith(context.Word, StringComparison.Ordinal)
                || !seen.Add(branch))
            {
                continue;
            }

            items.Add(CompletionItem.For(branch, summary));
        }

        return ValueTask.FromResult(items.ToImmutable());
    }
}
