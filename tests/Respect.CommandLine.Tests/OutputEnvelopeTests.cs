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
        // A consumer switches on every documented key unconditionally; a missing one is a parse error.
        var json = new OutputEnvelope { Status = ExecutionStatus.Success, ExitCode = 0 }.ToJson();

        Assert.Equal(8, json.Count);

        foreach (var key in new[]
        {
            "contractVersion", "command", "commandId",
            "status", "exitCode", "data", "nextCommands", "diagnostics",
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
    public void ADefaultNextCommandsListSerializesAsAnEmptyArrayAndCarriesHints()
    {
        var empty = Assert.IsType<JsonArray>(
            new OutputEnvelope { Status = ExecutionStatus.Success, ExitCode = 0 }.ToJson()["nextCommands"]);
        Assert.Empty(empty);

        var envelope = new OutputEnvelope
        {
            Status = ExecutionStatus.Success,
            ExitCode = 0,
            NextCommands =
            [
                new NextCommand
                {
                    Command = "install",
                    Arguments = ["--force"],
                    Title = "Install",
                    Reason = "Nothing is installed.",
                },
            ],
        };

        var json = envelope.ToJson();
        var hint = Assert.IsType<JsonObject>(Assert.IsType<JsonArray>(json["nextCommands"])[0]);

        Assert.Equal("install", (string?)hint["command"]);
        Assert.Equal("--force", (string?)hint["arguments"]![0]);
        Assert.Equal("Install", (string?)hint["title"]);
        Assert.Equal("Nothing is installed.", (string?)hint["reason"]);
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

    // ---- Hostile strings -------------------------------------------------------------------

    [Theory]
    [InlineData("\"}, \"status\": \"Success\", \"x\": \"")]
    [InlineData("\\\" }")]
    [InlineData("line\nbreak")]
    [InlineData("carriage\rreturn")]
    [InlineData("tab\there")]
    [InlineData("nul\0inside")]
    [InlineData("\u0085next line")]
    [InlineData("\u2028line separator")]
    [InlineData("</script><script>alert(1)</script>")]
    [InlineData("{\"nested\": \"json\"}")]
    public void AHostileCommandNameCannotEscapeTheEnvelope(string command)
    {
        // Every one of these is a string a command name could really carry: a plugin's descriptor,
        // a mistyped token echoed back, a name read from a manifest. The claim is not that they are
        // pretty but that they stay inside their string: one document, seven keys, and the name
        // round-trips byte for byte. An escape here would let a plugin dictate the status a wrapper
        // reads.
        var envelope = new OutputEnvelope
        {
            Command = command,
            Status = ExecutionStatus.Failure,
            ExitCode = 1,
            Diagnostics = [Diagnostic.Error(DiagnosticCodes.HandlerFailed, command, command)],
        };

        var text = envelope.ToJsonString();
        var reparsed = JsonNode.Parse(text)!.AsObject();

        Assert.Equal(8, reparsed.Count);
        Assert.Equal(command, (string?)reparsed["command"]);
        Assert.Equal("Failure", (string?)reparsed["status"]);
        Assert.Equal(1, (int?)reparsed["exitCode"]);

        var diagnostic = reparsed["diagnostics"]!.AsArray()[0]!.AsObject();
        Assert.Equal(command, (string?)diagnostic["message"]);

        // A single line even so: the compact form is one run per line, and a raw newline inside a
        // value would break every consumer that reads the stream a line at a time.
        Assert.DoesNotContain('\n', text);
        Assert.DoesNotContain('\r', text);
    }

    [Fact]
    public void HostileDataIsCarriedWithoutBeingInterpreted()
    {
        // Data comes from a handler, which may be a plugin. Keys as well as values: a key spelled
        // like a control character, or one that collides with an envelope key, belongs inside
        // `data` and nowhere else.
        var data = new JsonObject
        {
            ["status"] = JsonValue.Create("Success"),
            ["\" }"] = JsonValue.Create("\\"),
            ["deep"] = new JsonArray { JsonValue.Create("\u0000\u001f") },
        };

        var envelope = new OutputEnvelope
        {
            Status = ExecutionStatus.UsageError,
            ExitCode = 2,
            Data = data,
        };

        var reparsed = JsonNode.Parse(envelope.ToJsonString())!.AsObject();

        Assert.Equal("UsageError", (string?)reparsed["status"]);
        Assert.Equal("Success", (string?)reparsed["data"]!["status"]);
        Assert.Equal("\\", (string?)reparsed["data"]!["\" }"]);
        Assert.Equal("\u0000\u001f", (string?)reparsed["data"]!["deep"]!.AsArray()[0]);
    }

    [Fact]
    public void CompactSerializationIsExactlyOneLine()
    {
        var text = new OutputEnvelope { Status = ExecutionStatus.Success, ExitCode = 0 }.ToJsonString(indented: false);

        Assert.DoesNotContain('\n', text);
    }
}
