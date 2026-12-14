using System.Diagnostics;

namespace Respect.CommandLine;

/// <summary>
/// Discovers a worker's commands over the stdio protocol and contributes them to a host registry.
/// </summary>
/// <remarks>
/// <para>
/// The worker is asked to describe its descriptors each time the registry needs to materialize
/// this provider; the result is not cached by the provider. A failed or crashed worker makes the
/// provider throw, which the registry reports as
/// <see cref="DiagnosticCodes.ProviderFailed"/> without taking the host's other commands down.
/// </para>
/// <para>
/// Every contributed command carries <see cref="Target"/> as its invocation target, so the host's
/// <see cref="ProcessInvoker"/> for the same worker name executes it. Descriptors are declared as
/// self-contained trees; inline subcommands are part of the top-level descriptor.
/// </para>
/// </remarks>
public sealed class ProcessCommandProvider : ICommandProvider
{
    private readonly ProcessStartInfo _startInfo;

    /// <summary>
    /// Creates a provider that reads descriptors from a worker.
    /// </summary>
    /// <param name="sourceId">The source identifier attributed to the provider's contributions.</param>
    /// <param name="targetName">The worker name used in <see cref="ProcessInvocationTargets.For"/>.</param>
    /// <param name="startInfo">How to start the worker for a describe session.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="sourceId"/> is empty or <paramref name="targetName"/> is empty or contains
    /// whitespace or a control character.
    /// </exception>
    public ProcessCommandProvider(string sourceId, string targetName, ProcessStartInfo startInfo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
        ArgumentNullException.ThrowIfNull(startInfo);

        SourceId = sourceId;
        Target = ProcessInvocationTargets.For(targetName);
        _startInfo = startInfo;
    }

    /// <inheritdoc/>
    public string SourceId { get; }

    /// <summary>Gets the invocation target assigned to every contribution from this worker.</summary>
    public string Target { get; }

    /// <inheritdoc/>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    /// <exception cref="InvalidOperationException">
    /// The worker could not be started, exited without describing its commands, or answered with a
    /// protocol error.
    /// </exception>
    public async ValueTask<IReadOnlyList<CommandContribution>> GetCommandsAsync(CancellationToken cancellationToken)
    {
        var commands = await ProcessInvoker.DescribeAsync(_startInfo, Target, cancellationToken).ConfigureAwait(false);
        var contributions = new CommandContribution[commands.Length];

        for (var index = 0; index < commands.Length; index++)
        {
            contributions[index] = new CommandContribution
            {
                Descriptor = commands[index],
                SourceId = SourceId,
                InvocationTarget = Target,
            };
        }

        return contributions;
    }
}
