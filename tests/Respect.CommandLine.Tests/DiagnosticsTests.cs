using System.Diagnostics;
using System.Diagnostics.Metrics;
using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class DiagnosticsTests
{
    [Fact]
    public async Task CommandExecutionEmitsActivityAndMetrics()
    {
        var stopped = new List<Activity>();
        var measurements = new List<(string Instrument, double Value, Dictionary<string, object?> Tags)>();

        using var activityListener = new ActivityListener
        {
            ShouldListenTo = source => string.Equals(source.Name, RespectDiagnostics.SourceName, StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                lock (stopped)
                {
                    stopped.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(activityListener);

        using var meterListener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (string.Equals(instrument.Meter.Name, RespectDiagnostics.SourceName, StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            lock (measurements)
            {
                measurements.Add((instrument.Name, value, tags.ToArray().ToDictionary(pair => pair.Key, pair => pair.Value)));
            }
        });
        meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            lock (measurements)
            {
                measurements.Add((instrument.Name, value, tags.ToArray().ToDictionary(pair => pair.Key, pair => pair.Value)));
            }
        });
        meterListener.Start();

        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command("acme.ok", command => command.Summary("Ok."), context => 0)
            .Command("acme.bad", command => command.Summary("Bad."), context => throw new InvalidOperationException("boom"))
            .Build();

        var ok = await application.ExecuteAsync(["ok"], TestContext.Current.CancellationToken);
        var bad = await application.ExecuteAsync(["bad"], TestContext.Current.CancellationToken);

        Assert.True(ok.IsSuccess);
        Assert.False(bad.IsSuccess);

        lock (stopped)
        {
            var okActivity = stopped.First(activity => (string?)activity.GetTagItem("respect.command.id") == "acme.ok");
            Assert.Equal("respect.command", okActivity.OperationName);
            Assert.Equal("ok", okActivity.GetTagItem("respect.command.name"));
            Assert.Equal(0, okActivity.GetTagItem("respect.exit_code"));
            Assert.Equal("Success", okActivity.GetTagItem("respect.status"));

            var badActivity = stopped.First(activity => (string?)activity.GetTagItem("respect.command.id") == "acme.bad");
            Assert.Equal(ExitCodes.Failure, badActivity.GetTagItem("respect.exit_code"));
            Assert.Equal("Failure", badActivity.GetTagItem("respect.status"));
            Assert.Equal(ActivityStatusCode.Error, badActivity.Status);
        }

        lock (measurements)
        {
            Assert.Contains(
                measurements,
                item => item.Instrument == "respect.command.executions"
                    && item.Value == 1
                    && (string?)item.Tags["respect.command.id"] == "acme.ok"
                    && (string?)item.Tags["respect.status"] == "Success");
            Assert.Contains(
                measurements,
                item => item.Instrument == "respect.command.executions"
                    && item.Value == 1
                    && (string?)item.Tags["respect.command.id"] == "acme.bad"
                    && (string?)item.Tags["respect.status"] == "Failure");
            Assert.Contains(measurements, item => item.Instrument == "respect.command.duration");
        }
    }
}
