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

    // ---- Colour ----------------------------------------------------------------------------

    [Fact]
    public void FormatWithoutColourIsByteForByteTheUncolouredForm()
    {
        var diagnostic = new Diagnostic
        {
            Code = DiagnosticCodes.UnknownCommand,
            Severity = DiagnosticSeverity.Error,
            Message = "message",
        };

        Assert.Equal(ConsoleOutput.Format(diagnostic), ConsoleOutput.Format(diagnostic, color: false));
        Assert.Equal("error RCL1001: message\n", ConsoleOutput.Format(diagnostic, color: false));
    }

    [Fact]
    public void FormatColoursTheSeverityWordAndNothingElse()
    {
        var error = ConsoleOutput.Format(
            new Diagnostic { Code = "RCL1001", Severity = DiagnosticSeverity.Error, Message = "boom" },
            color: true);
        var warning = ConsoleOutput.Format(
            new Diagnostic { Code = "RCL3001", Severity = DiagnosticSeverity.Warning, Message = "careful" },
            color: true);
        var note = ConsoleOutput.Format(
            new Diagnostic { Code = "RCL0001", Severity = DiagnosticSeverity.Info, Message = "fyi" },
            color: true);

        // Only the leading word is wrapped; the code and message keep the terminal's own colour.
        Assert.Equal("\u001b[1;31merror\u001b[0m RCL1001: boom\n", error);
        Assert.Equal("\u001b[1;33mwarning\u001b[0m RCL3001: careful\n", warning);

        // A note carries no style, so colour changes nothing about it.
        Assert.Equal("note RCL0001: fyi\n", note);
        Assert.DoesNotContain('\u001b', note);
    }

    [Fact]
    public void TextModeColoursDiagnosticsWhenTheTerminalSupportsIt()
    {
        var stderr = new System.IO.StringWriter();
        var output = new ConsoleOutput(
            new TerminalCapabilities { SupportsColor = true },
            standardOutput: new System.IO.StringWriter(),
            standardError: stderr);

        output.WriteDiagnostic(new Diagnostic
        {
            Code = DiagnosticCodes.UnknownCommand,
            Severity = DiagnosticSeverity.Error,
            Message = "message",
        });

        Assert.Equal("\u001b[1;31merror\u001b[0m RCL1001: message\n", stderr.ToString());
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

    [Fact]
    public void ControlCharactersInDiagnosticsAreEscaped()
    {
        var stderr = new System.IO.StringWriter();
        var output = new ConsoleOutput(
            standardOutput: new System.IO.StringWriter(), standardError: stderr);

        output.WriteDiagnostic(Diagnostic.Error(
            "RCL1001", "bad\u001b[31m\nforged\u2028line", "x\u0007"));

        var text = stderr.ToString();
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain('\u0007', text);
        Assert.DoesNotContain('\u2028', text);
        Assert.Contains("\\u001B[31m", text, StringComparison.Ordinal);
        Assert.Contains("\\u000Aforged", text, StringComparison.Ordinal);
        Assert.Contains("\\u2028line", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AWriterThatThrowsDoesNotEscapeOutputCalls()
    {
        var writer = new ThrowingTextWriter();
        var output = new ConsoleOutput(
            capabilities: TerminalCapabilities.Plain,
            machineReadable: true,
            standardOutput: writer,
            standardError: writer);

        output.WriteLine("x");
        output.WriteErrorLine("y");
        output.WriteDiagnostic(Diagnostic.Error("RCL1001", "boom"));
        output.WriteEnvelope(new OutputEnvelope
        {
            Command = "build",
            CommandId = new CommandId("acme.build"),
            Status = ExecutionStatus.Success,
            ExitCode = 0,
        });
    }

    private sealed class ThrowingTextWriter : System.IO.TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override void Write(char value) => throw new System.IO.IOException("broken pipe");

        public override void Write(string? value) => throw new System.IO.IOException("broken pipe");

        public override void Flush() => throw new System.IO.IOException("broken pipe");
    }
}
