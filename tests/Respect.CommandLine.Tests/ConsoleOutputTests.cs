using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Covers <see cref="ConsoleOutput"/>: the two-track output a command writes through, and how the
/// tracks separate in machine-readable mode.
/// </summary>
/// <remarks>
/// <para>
/// In text mode both tracks land sensibly — human text on standard output, diagnostics on
/// standard error, the envelope nowhere. In machine mode they hard-separate: human text is
/// diverted to standard error rather than dropped so a person watching a pipeline still sees
/// progress while standard output stays a single parseable envelope; diagnostics are recorded for
/// that envelope but never printed, because the same fact in two formats invites a script to parse
/// the wrong one.
/// </para>
/// </remarks>
public sealed class ConsoleOutputTests
{
    // ---- Text mode -------------------------------------------------------------------------

    [Fact]
    public void TextModeSendsWriteLineToStandardOutput()
    {
        var stdout = new System.IO.StringWriter();
        var output = new ConsoleOutput(standardOutput: stdout, standardError: new System.IO.StringWriter());

        output.WriteLine("hello");

        Assert.Equal("hello\n", stdout.ToString());
    }

    [Fact]
    public void TextModeSendsWriteErrorLineToStandardError()
    {
        var stderr = new System.IO.StringWriter();
        var output = new ConsoleOutput(
            standardOutput: new System.IO.StringWriter(), standardError: stderr);

        output.WriteErrorLine("oops");

        Assert.Equal("oops\n", stderr.ToString());
    }

    [Fact]
    public void TextModeSendsDiagnosticsToStandardErrorWithThePrintedForm()
    {
        var stderr = new System.IO.StringWriter();
        var output = new ConsoleOutput(
            standardOutput: new System.IO.StringWriter(), standardError: stderr);

        output.WriteDiagnostic(new Diagnostic
        {
            Code = DiagnosticCodes.UnknownCommand,
            Severity = DiagnosticSeverity.Error,
            Message = "message",
        });

        Assert.Equal("error RCL1001: message\n", stderr.ToString());
        Assert.Single(output.Diagnostics);
    }

    [Fact]
    public void ADiagnosticWithSuggestionsGetsADidYouMeanLine()
    {
        var stderr = new System.IO.StringWriter();
        var output = new ConsoleOutput(
            standardOutput: new System.IO.StringWriter(), standardError: stderr);

        output.WriteDiagnostic(new Diagnostic
        {
            Code = DiagnosticCodes.UnknownCommand,
            Severity = DiagnosticSeverity.Error,
            Message = "message",
            Suggestions = ["a", "b"],
        });

        Assert.Equal("error RCL1001: message\n  did you mean: a, b?\n", stderr.ToString());
    }

    [Fact]
    public void AHiddenDiagnosticPrintsNothingButIsStillRecorded()
    {
        var stderr = new System.IO.StringWriter();
        var output = new ConsoleOutput(
            standardOutput: new System.IO.StringWriter(), standardError: stderr);

        var diagnostic = new Diagnostic
        {
            Code = "RCL9999",
            Severity = DiagnosticSeverity.Hidden,
            Message = "quiet",
        };

        output.WriteDiagnostic(diagnostic);

        Assert.Equal("", stderr.ToString());
        Assert.Contains(diagnostic, output.Diagnostics);
    }

    [Fact]
    public void TextModeWriteEnvelopeWritesNothing()
    {
        var stdout = new System.IO.StringWriter();
        var stderr = new System.IO.StringWriter();
        var output = new ConsoleOutput(standardOutput: stdout, standardError: stderr);

        output.WriteEnvelope(new OutputEnvelope { Status = ExecutionStatus.Success, ExitCode = 0 });

        Assert.Equal("", stdout.ToString());
        Assert.Equal("", stderr.ToString());
    }

    // ---- Machine mode ----------------------------------------------------------------------

    [Fact]
    public void MachineModeDivertsHumanTextToStderrAndSuppressesColour()
    {
        var stdout = new System.IO.StringWriter();
        var stderr = new System.IO.StringWriter();
        var output = new ConsoleOutput(
            new TerminalCapabilities { SupportsColor = true },
            machineReadable: true,
            stdout,
            stderr);

        Assert.True(output.IsMachineReadable);
        Assert.False(output.SupportsColor);
        Assert.Same(stderr, output.TextTarget);

        output.WriteLine("progress");

        Assert.Equal("", stdout.ToString());
        Assert.Equal("progress\n", stderr.ToString());
    }

    [Fact]
    public void MachineModeDoesNotPrintDiagnostics()
    {
        var stdout = new System.IO.StringWriter();
        var stderr = new System.IO.StringWriter();
        var output = new ConsoleOutput(machineReadable: true, standardOutput: stdout, standardError: stderr);

        output.WriteDiagnostic(new Diagnostic
        {
            Code = DiagnosticCodes.UnknownCommand,
            Severity = DiagnosticSeverity.Error,
            Message = "m",
        });

        Assert.Equal("", stdout.ToString());
        Assert.Equal("", stderr.ToString());
        Assert.Single(output.Diagnostics);
    }

    [Fact]
    public void MachineModeWriteEnvelopeEmitsExactlyOneJsonLine()
    {
        var stdout = new System.IO.StringWriter();
        var output = new ConsoleOutput(
            machineReadable: true, standardOutput: stdout, standardError: new System.IO.StringWriter());

        output.WriteEnvelope(new OutputEnvelope
        {
            Command = "build",
            CommandId = new CommandId("acme.build"),
            Status = ExecutionStatus.Success,
            ExitCode = 0,
        });

        var line = stdout.ToString();

        Assert.Equal(1, line.Count(character => character == '\n'));

        var json = JsonNode.Parse(line);
        Assert.Equal("Success", (string?)json?["status"]);
        Assert.Equal(0, (int?)json?["exitCode"]);
    }

    // ---- Structured data -------------------------------------------------------------------

    [Fact]
    public void AddDataAfterANonObjectPayloadThrows()
    {
        var output = new ConsoleOutput(
            standardOutput: new System.IO.StringWriter(), standardError: new System.IO.StringWriter());

        output.SetData(JsonValue.Create(42));

        Assert.Throws<InvalidOperationException>(() => output.AddData("k", JsonValue.Create(1)));
    }

    [Fact]
    public void AddDataWorksWhenNothingWasSet()
    {
        var output = new ConsoleOutput(
            standardOutput: new System.IO.StringWriter(), standardError: new System.IO.StringWriter());

        output.AddData("k", JsonValue.Create(1));

        Assert.Equal(1, (int?)output.Data?["k"]);
    }

    [Fact]
    public void AddDataWorksWhenThePayloadIsAnObject()
    {
        var output = new ConsoleOutput(
            standardOutput: new System.IO.StringWriter(), standardError: new System.IO.StringWriter());

        output.SetData(new JsonObject());
        output.AddData("k", JsonValue.Create(1));

        Assert.Equal(1, (int?)output.Data?["k"]);
    }
}
