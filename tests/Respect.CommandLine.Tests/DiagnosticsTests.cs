using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    // ---- Structured details ----------------------------------------------------------------

    [Fact]
    public void DiagnosticRoundTripsWithAndWithoutDetails()
    {
        const string detailsJson =
            """
            {"path":"src/App.csproj","expected":["debug","release"],"line":12,"retryable":false,"extra":null}
            """;
        var original = new Diagnostic
        {
            Code = DiagnosticCodes.InvalidValue,
            Severity = DiagnosticSeverity.Error,
            Message = "Value is not allowed.",
            Target = "configuration",
            TokenIndex = 2,
            Suggestions = ["debug", "release"],
            Remedy = "Use debug or release.",
            Details = ParseJson(detailsJson),
        };

        var json = JsonSerializer.Serialize(original, CommandModelJson.Options);
        using (var document = JsonDocument.Parse(json))
        {
            Assert.True(document.RootElement.TryGetProperty("details", out var details));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(detailsJson), JsonNode.Parse(details.GetRawText())));
        }

        var restored = JsonSerializer.Deserialize<Diagnostic>(json, CommandModelJson.Options);

        Assert.Equal(original, restored);
        Assert.Equal(original.GetHashCode(), restored!.GetHashCode());

        var bare = Diagnostic.Error(DiagnosticCodes.UnknownCommand, "Unknown command 'x'.", "x");
        var bareJson = JsonSerializer.Serialize(bare, CommandModelJson.Options);

        Assert.DoesNotContain("\"details\"", bareJson, StringComparison.Ordinal);

        var restoredBare = JsonSerializer.Deserialize<Diagnostic>(bareJson, CommandModelJson.Options);

        Assert.Equal(bare, restoredBare);
        Assert.Null(restoredBare!.Details);
    }

    [Fact]
    public void DetailsEqualityIsStructuralAndIndependentOfPropertyOrder()
    {
        var left = Diagnostic.Error(DiagnosticCodes.UnknownOption, "Unknown option.", "jobz") with
        {
            Details = ParseJson("""{"option":"jobz","candidates":["--jobs",{"name":"--job"}]}"""),
        };
        var right = Diagnostic.Error(DiagnosticCodes.UnknownOption, "Unknown option.", "jobz") with
        {
            Details = ParseJson("""{ "candidates": [ "--jobs", { "name": "--job" } ], "option": "jobz" }"""),
        };
        var changed = Diagnostic.Error(DiagnosticCodes.UnknownOption, "Unknown option.", "jobz") with
        {
            Details = ParseJson("""{"option":"jobz","candidates":["--jobs",{"name":"--jobz"}]}"""),
        };

        Assert.Equal(left, right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
        Assert.NotEqual(left, changed);
        Assert.NotEqual(left, Diagnostic.Error(DiagnosticCodes.UnknownOption, "Unknown option.", "jobz"));
    }

    [Fact]
    public void JsonNullAndUndefinedDetailsAreAbsent()
    {
        var withNull = Diagnostic.Error(DiagnosticCodes.HandlerFailed, "Failed.") with
        {
            Details = ParseJson("null"),
        };
        var withUndefined = Diagnostic.Error(DiagnosticCodes.HandlerFailed, "Failed.") with
        {
            Details = default,
        };

        Assert.Null(withNull.Details);
        Assert.Null(withUndefined.Details);
        Assert.Equal(withNull, withUndefined);
        Assert.DoesNotContain(
            "\"details\"",
            JsonSerializer.Serialize(withUndefined, CommandModelJson.Options),
            StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticFactoriesLeaveDetailsUnset()
    {
        Assert.Null(Diagnostic.Error(DiagnosticCodes.InvalidValue, "Bad.").Details);
        Assert.Null(Diagnostic.Warning(DiagnosticCodes.Deprecated, "Old.").Details);
    }

    [Fact]
    public async Task JsonRunEnvelopeIncludesDiagnosticDetailsWhenPresent()
    {
        var registry = new CommandRegistry();
        registry.Register(CommandBuilder.Create("acme.fail", "fail")
            .ToContribution("acme"));

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var application = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "acme",
            Version = "1.0.0",
            StandardOutput = stdout,
            StandardError = stderr,
            Terminal = TerminalCapabilities.Plain,
        });
        application.Handlers.Add(new CommandId("acme.fail"), context =>
        {
            context.Output.WriteDiagnostic(new Diagnostic
            {
                Code = DiagnosticCodes.Deprecated,
                Severity = DiagnosticSeverity.Warning,
                Message = "The option is deprecated.",
                Target = "old",
                Details = ParseJson("""{"path":"src/App.csproj","line":12}"""),
            });
            context.Output.WriteDiagnostic(Diagnostic.Warning(DiagnosticCodes.Deprecated, "No evidence."));

            return 0;
        });

        var exit = await application.RunAsync(["fail", "--json"], TestContext.Current.CancellationToken);

        Assert.Equal(0, exit);
        var envelope = JsonNode.Parse(stdout.ToString().Trim())!.AsObject();
        var diagnostics = envelope["diagnostics"]!.AsArray();

        Assert.Equal(2, diagnostics.Count);
        var withDetails = diagnostics[0]!.AsObject();
        Assert.Equal("src/App.csproj", (string?)withDetails["details"]!["path"]);
        Assert.Equal(12, (int?)withDetails["details"]!["line"]);
        var withoutDetails = diagnostics[1]!.AsObject();
        Assert.False(withoutDetails.ContainsKey("details"));
    }

    [Fact]
    public void DiagnosticDetailsAreClonedOnAssignmentSoSourceDisposalIsSafe()
    {
        var document = JsonDocument.Parse("""{"token":"secret","line":12}""");
        var diagnostic = Diagnostic.Error(DiagnosticCodes.InvalidValue, "Bad value.") with
        {
            Details = document.RootElement,
        };
        document.Dispose();

        Assert.Equal("secret", diagnostic.Details!.Value.GetProperty("token").GetString());
        var json = JsonSerializer.Serialize(diagnostic, CommandModelJson.Options);
        Assert.Contains("\"token\":\"secret\"", json, StringComparison.Ordinal);

        var redacted = new SecretRedactor(["secret"]).RedactDiagnostic(diagnostic);
        Assert.Equal("[REDACTED]", redacted.Details!.Value.GetProperty("token").GetString());
        Assert.Equal(redacted, Diagnostic.Error(DiagnosticCodes.InvalidValue, "Bad value.") with
        {
            Details = redacted.Details,
        });
    }

    [Fact]
    public void DuplicateKeyJsonObjectsCompareAndHashAsMultisets()
    {
        var baseDiagnostic = Diagnostic.Error(DiagnosticCodes.InvalidValue, "Bad value.");
        var left = baseDiagnostic with { Details = ParseJson("""{"a":1,"a":1}""") };
        var right = baseDiagnostic with { Details = ParseJson("""{"a":1,"a":2}""") };
        var first = baseDiagnostic with { Details = ParseJson("""{"a":1,"a":2}""") };
        var reordered = baseDiagnostic with { Details = ParseJson("""{"a":2,"a":1}""") };

        Assert.NotEqual(left, right);
        Assert.Equal(first, reordered);
        Assert.Equal(first.GetHashCode(), reordered.GetHashCode());
        Assert.NotEqual(first, left);
    }

    [Fact]
    public async Task DeepDiagnosticDetailsRoundTripAndRenderInEnvelope()
    {
        const int depth = 200;
        var builder = new System.Text.StringBuilder();

        for (var index = 0; index < depth; index++)
        {
            builder.Append("{\"n\":");
        }

        builder.Append('7');

        for (var index = 0; index < depth; index++)
        {
            builder.Append('}');
        }

        using var document = JsonDocument.Parse(
            builder.ToString(),
            new JsonDocumentOptions { MaxDepth = depth + 16 });
        var diagnostic = Diagnostic.Error(DiagnosticCodes.InvalidValue, "Bad value.") with
        {
            Details = document.RootElement,
        };

        var json = JsonSerializer.Serialize(diagnostic, CommandModelJson.Options);
        var restored = JsonSerializer.Deserialize<Diagnostic>(json, CommandModelJson.Options);
        Assert.Equal(diagnostic, restored);
        Assert.Equal(diagnostic.GetHashCode(), restored!.GetHashCode());

        var application = StaticCommandLineApplication.Create("acme", "1.0.0")
            .Command(
                "acme.warn",
                command => command.Summary("Warn."),
                context =>
                {
                    context.Output.WriteDiagnostic(diagnostic);
                    return 0;
                })
            .Build();
        var result = await application.ExecuteAsync(
            new CommandId("acme.warn"),
            new JsonObject(),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        var leaf = result.Envelope.Diagnostics[0].Details!.Value;

        for (var index = 0; index < depth; index++)
        {
            leaf = leaf.GetProperty("n");
        }

        Assert.Equal(7, leaf.GetInt32());
        Assert.Contains("\"details\"", result.Envelope.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DetailsRedactionAndSerializationPreserveRawNumberTokens()
    {
        var diagnostic = Diagnostic.Error(DiagnosticCodes.InvalidValue, "Bad value.") with
        {
            Details = ParseJson(
                """{"secret":"secret","integer":1,"decimal":1.0,"big":123456789012345678901234567890}"""),
        };

        var redacted = new SecretRedactor(["secret"]).RedactDiagnostic(diagnostic);
        var raw = redacted.Details!.Value.GetRawText();
        Assert.Contains("\"integer\":1", raw, StringComparison.Ordinal);
        Assert.Contains("\"decimal\":1.0", raw, StringComparison.Ordinal);
        Assert.Contains("\"big\":123456789012345678901234567890", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("\"secret\":\"secret\"", raw, StringComparison.Ordinal);

        var serialized = JsonSerializer.Serialize(redacted, CommandModelJson.Options);
        using var document = JsonDocument.Parse(serialized);
        var details = document.RootElement.GetProperty("details");
        Assert.Equal("1", details.GetProperty("integer").GetRawText());
        Assert.Equal("1.0", details.GetProperty("decimal").GetRawText());
        Assert.Equal("123456789012345678901234567890", details.GetProperty("big").GetRawText());

        var envelope = new OutputEnvelope
        {
            Status = ExecutionStatus.Failure,
            ExitCode = ExitCodes.Failure,
            Diagnostics = [redacted],
        };
        using var envelopeDocument = JsonDocument.Parse(envelope.ToJsonString());
        var envelopeDetails = envelopeDocument.RootElement.GetProperty("diagnostics")[0].GetProperty("details");
        Assert.Equal("1", envelopeDetails.GetProperty("integer").GetRawText());
        Assert.Equal("1.0", envelopeDetails.GetProperty("decimal").GetRawText());
        Assert.Equal("123456789012345678901234567890", envelopeDetails.GetProperty("big").GetRawText());

        var one = Diagnostic.Error(DiagnosticCodes.InvalidValue, "Bad value.") with
        {
            Details = ParseJson("""{"value":1}"""),
        };
        var onePointZero = Diagnostic.Error(DiagnosticCodes.InvalidValue, "Bad value.") with
        {
            Details = ParseJson("""{"value":1.0}"""),
        };
        Assert.NotEqual(one, onePointZero);
    }

    private static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
