using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers <see cref="OutputEnvelope"/>: the versioned wire contract a machine-readable run writes,
/// whose fixed key set is the point of the type.
/// </summary>
/// <remarks>
/// <para>
/// The envelope is a document <c>jq</c> expressions are written blind against, so its shape is
/// a promise: every key always present, <see langword="null"/> included. A key that vanishes when
/// it is empty would turn every such expression into a special case. It also clones its data so
/// that serializing does not reparent — and thereby break — whatever the handler built.
/// </para>
/// </remarks>
public sealed class OutputEnvelopeTests
{
    // ---- Status mapping --------------------------------------------------------------------

    [Theory]
    [InlineData(0, ExecutionStatus.Success)]
    [InlineData(2, ExecutionStatus.UsageError)]
    [InlineData(130, ExecutionStatus.Cancelled)]
    [InlineData(1, ExecutionStatus.Failure)]
    [InlineData(3, ExecutionStatus.Failure)]
    [InlineData(42, ExecutionStatus.Failure)]
    public void StatusForMapsTheDocumentedAndUnknownCodes(int exitCode, ExecutionStatus expected)
        => Assert.Equal(expected, OutputEnvelope.StatusFor(exitCode));

    // ---- The fixed document ----------------------------------------------------------------

    [Fact]
    public void ToJsonAlwaysCarriesEveryKeyEvenWhenEmpty()
    {
        // A consumer switches on all seven keys unconditionally; a missing one is a parse error.
        var json = new OutputEnvelope { Status = ExecutionStatus.Success, ExitCode = 0 }.ToJson();

        Assert.Equal(7, json.Count);

        foreach (var key in new[]
        {
            "contractVersion", "command", "commandId",
            "status", "exitCode", "data", "diagnostics",
        })
        {
            Assert.True(json.ContainsKey(key), $"missing key {key}");
        }
    }

    [Fact]
    public void AnUnsetDataIsAPresentJsonNull()
    {
        // Present as null, not absent: a jq expression that reads .data must keep working on a
        // run that produced no result. This is the fixed-key-set promise made concrete.
        var json = new OutputEnvelope { Status = ExecutionStatus.Success, ExitCode = 0 }.ToJson();

        Assert.True(json.ContainsKey("data"));
        Assert.Null(json["data"]);
    }

    [Fact]
    public void StatusSerializesByItsMemberName()
    {
        var usage = new OutputEnvelope { Status = ExecutionStatus.UsageError, ExitCode = 2 }.ToJson();
        var success = new OutputEnvelope { Status = ExecutionStatus.Success, ExitCode = 0 }.ToJson();

        Assert.Equal("UsageError", (string?)usage["status"]);
        Assert.Equal("Success", (string?)success["status"]);
    }

    [Fact]
    public void ADefaultDiagnosticsSerializesAsAnEmptyArray()
    {
        // Never assigned Diagnostics must read as [], not null: .diagnostics is a list.
        var node = new OutputEnvelope { Status = ExecutionStatus.Success, ExitCode = 0 }.ToJson()["diagnostics"];

        var array = Assert.IsType<JsonArray>(node);
        Assert.Empty(array);
    }

    [Fact]
    public void ToJsonTwiceOnTheSameEnvelopeIsSafe()
    {
        // A JsonNode has one parent: handing the caller's node to the document would reparent it
        // and break the second call. The envelope owns a clone each time.
        var envelope = new OutputEnvelope
        {
            Status = ExecutionStatus.Success,
            ExitCode = 0,
            Data = new JsonObject { ["k"] = JsonValue.Create(1) },
        };

        Assert.Equal(1, (int?)envelope.ToJson()["data"]?["k"]);
        Assert.Equal(1, (int?)envelope.ToJson()["data"]?["k"]);
    }

    [Fact]
    public void CompactSerializationIsExactlyOneLine()
    {
        var text = new OutputEnvelope { Status = ExecutionStatus.Success, ExitCode = 0 }.ToJsonString(indented: false);

        Assert.DoesNotContain('\n', text);
    }
}
