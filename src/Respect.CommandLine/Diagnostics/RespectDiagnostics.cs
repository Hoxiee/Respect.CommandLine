using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Respect.CommandLine;

/// <summary>
/// Built-in OpenTelemetry-compatible tracing and metrics for command execution.
/// </summary>
/// <remarks>
/// The activity source and meter are named <see cref="SourceName"/>. No listener is required and
/// nothing is recorded unless an <see cref="ActivityListener"/> or <see cref="MeterListener"/> is
/// attached. Tags use stable command ids rather than user-facing names.
/// </remarks>
public static class RespectDiagnostics
{
    /// <summary>The shared activity source and meter name.</summary>
    public const string SourceName = "Respect.CommandLine";

    /// <summary>Gets the activity source for command execution spans.</summary>
    public static ActivitySource ActivitySource { get; } = new(SourceName);

    /// <summary>Gets the meter for command execution metrics.</summary>
    public static Meter Meter { get; } = new(SourceName);

    /// <summary>Gets the histogram of command execution durations in seconds.</summary>
    public static Histogram<double> CommandDuration { get; } = Meter.CreateHistogram<double>(
        "respect.command.duration",
        unit: "s",
        description: "Duration of command handler execution.");

    /// <summary>Gets the counter of completed command handler executions.</summary>
    public static Counter<long> CommandExecutions { get; } = Meter.CreateCounter<long>(
        "respect.command.executions",
        unit: "{execution}",
        description: "Number of command handler executions.");

    internal static Activity? StartCommand(CommandDescriptor descriptor, string path)
    {
        if (!ActivitySource.HasListeners())
        {
            return null;
        }

        var activity = ActivitySource.StartActivity("respect.command", ActivityKind.Internal);

        if (activity is not null)
        {
            activity.SetTag("respect.command.id", descriptor.Id.Value);
            activity.SetTag("respect.command.name", path);
        }

        return activity;
    }

    internal static void RecordCommand(
        CommandId commandId,
        Activity? activity,
        int exitCode,
        TimeSpan duration,
        Exception? exception)
    {
        var status = OutputEnvelope.StatusFor(exitCode).ToString();

        if (activity is not null)
        {
            activity.SetTag("respect.exit_code", exitCode);
            activity.SetTag("respect.status", status);

            if (exception is not null)
            {
                activity.SetStatus(ActivityStatusCode.Error, exception.Message);
            }
            else if (exitCode != ExitCodes.Success)
            {
                activity.SetStatus(ActivityStatusCode.Error, status);
            }
        }

        if (!CommandExecutions.Enabled)
        {
            return;
        }

        var tags = new TagList
        {
            { "respect.command.id", commandId.Value },
            { "respect.status", status },
        };

        CommandExecutions.Add(1, tags);
        CommandDuration.Record(duration.TotalSeconds, tags);
    }
}
