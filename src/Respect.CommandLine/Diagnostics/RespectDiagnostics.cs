using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;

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
    private const string DiagnosticsAssemblyName = "System.Diagnostics.DiagnosticSource";

    private static int _telemetryLoaded;

    static RespectDiagnostics()
    {
        // The DiagnosticSource assembly is the whole cold-start cost of this type. A CLI with no
        // telemetry attached would otherwise load and initialize it on the first command even
        // though StartActivity immediately returns null. Listeners and meters live in that
        // assembly, so if it is not loaded nobody can be listening; loading it later raises
        // AssemblyLoad, which flips the flag before the next command.
        if (IsDiagnosticsAssemblyLoaded())
        {
            Volatile.Write(ref _telemetryLoaded, 1);
            return;
        }

        AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
    }

    /// <summary>The shared activity source and meter name.</summary>
    public const string SourceName = "Respect.CommandLine";

    /// <summary>Gets the activity source for command execution spans.</summary>
    public static ActivitySource ActivitySource => Tracing.Source;

    /// <summary>Gets the meter for command execution metrics.</summary>
    public static Meter Meter => Metrics.Meter;

    /// <summary>Gets the histogram of command execution durations in seconds.</summary>
    public static Histogram<double> CommandDuration => Metrics.Duration;

    /// <summary>Gets the counter of completed command handler executions.</summary>
    public static Counter<long> CommandExecutions => Metrics.Executions;

    internal static bool IsEnabled => Volatile.Read(ref _telemetryLoaded) != 0;

    internal static Activity? StartCommand(CommandDescriptor descriptor, ImmutableArray<string> path)
    {
        if (!IsEnabled)
        {
            return null;
        }

        var source = Tracing.Source;

        if (!source.HasListeners())
        {
            return null;
        }

        var activity = source.StartActivity("respect.command", ActivityKind.Internal);

        if (activity is not null)
        {
            activity.SetTag("respect.command.id", descriptor.Id.Value);
            activity.SetTag("respect.command.name", path.IsDefaultOrEmpty ? string.Empty : string.Join(' ', path));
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
        if (Volatile.Read(ref _telemetryLoaded) == 0)
        {
            return;
        }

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

        var executions = Metrics.Executions;

        if (!executions.Enabled)
        {
            return;
        }

        var tags = new TagList
        {
            { "respect.command.id", commandId.Value },
            { "respect.status", status },
        };

        executions.Add(1, tags);
        Metrics.Duration.Record(duration.TotalSeconds, tags);
    }

    private static bool IsDiagnosticsAssemblyLoaded()
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (string.Equals(assembly.GetName().Name, DiagnosticsAssemblyName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args)
    {
        if (!string.Equals(args.LoadedAssembly.GetName().Name, DiagnosticsAssemblyName, StringComparison.Ordinal))
        {
            return;
        }

        Volatile.Write(ref _telemetryLoaded, 1);
        AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
    }

    private static class Tracing
    {
        static Tracing() => Volatile.Write(ref _telemetryLoaded, 1);

        internal static readonly ActivitySource Source = new(SourceName);
    }

    private static class Metrics
    {
        static Metrics() => Volatile.Write(ref _telemetryLoaded, 1);

        internal static readonly Meter Meter = new(SourceName);

        internal static readonly Histogram<double> Duration = Meter.CreateHistogram<double>(
            "respect.command.duration",
            unit: "s",
            description: "Duration of command handler execution.");

        internal static readonly Counter<long> Executions = Meter.CreateCounter<long>(
            "respect.command.executions",
            unit: "{execution}",
            description: "Number of command handler executions.");
    }
}
