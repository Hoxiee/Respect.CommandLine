using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// The two-track output a command writes through: human text on one, structured data on the
/// other.
/// </summary>
/// <remarks>
/// <para>
/// A handler never touches <see cref="Console"/>. That is not tidiness: the same command has to
/// be runnable by a GUI shell that has no console at all, and by a test that wants to read what
/// it produced. Everything a handler emits therefore goes through this interface, and where it
/// lands is this class's decision rather than the handler's.
/// </para>
/// <para>
/// In machine-readable mode the two tracks separate hard. Structured data is buffered and
/// written once, by the application, as a single <see cref="OutputEnvelope"/>; human text is
/// diverted to standard error rather than dropped, so a person watching a pipeline still sees
/// progress while standard output stays a single parseable document.
/// </para>
/// </remarks>
public sealed class ConsoleOutput : IOutput
{
    // Writers are commonly shared by everything writing to the console. A gate per writer, rather
    // than per ConsoleOutput, keeps two concurrent runs on one application from interleaving two
    // JSON documents into a single invalid line.
    private static readonly ConditionalWeakTable<TextWriter, object> WriterGates = new();

    private readonly TextWriter _standardOutput;
    private readonly TextWriter _standardError;
    private readonly TerminalCapabilities _capabilities;
    private readonly object _gate = new();
    private readonly object _outputGate;
    private readonly object _errorGate;
    private ImmutableArray<Diagnostic>.Builder? _diagnostics;
    private JsonNode? _data;
    private int _outputFaulted;
    private int _errorFaulted;
    private int _suppressColor;

    /// <summary>
    /// Creates an output over the given writers.
    /// </summary>
    /// <param name="capabilities">What the terminal can do; <see cref="TerminalCapabilities.Plain"/> when null.</param>
    /// <param name="machineReadable">Whether the run is in <c>--json</c> mode.</param>
    /// <param name="standardOutput">Where human text goes in text mode; <see cref="Console.Out"/> when null.</param>
    /// <param name="standardError">Where diagnostics and progress go; <see cref="Console.Error"/> when null.</param>
    public ConsoleOutput(
        TerminalCapabilities? capabilities = null,
        bool machineReadable = false,
        TextWriter? standardOutput = null,
        TextWriter? standardError = null)
    {
        _capabilities = capabilities ?? TerminalCapabilities.Plain;
        IsMachineReadable = machineReadable;
        _standardOutput = standardOutput ?? Console.Out;
        _standardError = standardError ?? Console.Error;
        _outputGate = WriterGateFor(_standardOutput);
        _errorGate = WriterGateFor(_standardError);
    }

    /// <inheritdoc/>
    public bool IsMachineReadable { get; }

    /// <inheritdoc/>
    /// <remarks>Never in machine-readable mode: nothing is reading those escapes.</remarks>
    public bool SupportsColor
        => !IsMachineReadable && Volatile.Read(ref _suppressColor) == 0 && _capabilities.SupportsColor;

    /// <inheritdoc/>
    public int Width => _capabilities.Width;

    /// <summary>Gets the structured payload accumulated so far, or <see langword="null"/>.</summary>
    public JsonNode? Data
    {
        get
        {
            lock (_gate)
            {
                return _data;
            }
        }
    }

    /// <summary>Gets every diagnostic reported so far, in order.</summary>
    public ImmutableArray<Diagnostic> Diagnostics
    {
        get
        {
            lock (_gate)
            {
                return _diagnostics?.ToImmutable() ?? [];
            }
        }
    }

    /// <summary>
    /// Gets the writer human text is currently going to.
    /// </summary>
    /// <remarks>
    /// Standard error in machine-readable mode, where standard output is reserved for the
    /// envelope.
    /// </remarks>
    public TextWriter TextTarget => IsMachineReadable ? _standardError : _standardOutput;

    /// <inheritdoc/>
    public void Write(string text) => WriteTo(TextTarget, text);

    /// <inheritdoc/>
    public void WriteLine(string text = "")
    {
        ArgumentNullException.ThrowIfNull(text);

        WriteTo(TextTarget, text + "\n");
    }

    /// <inheritdoc/>
    public void WriteError(string text) => WriteTo(_standardError, text);

    /// <inheritdoc/>
    public void WriteErrorLine(string text = "")
    {
        ArgumentNullException.ThrowIfNull(text);

        WriteTo(_standardError, text + "\n");
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Always recorded for the envelope. Also printed to standard error in text mode, where the
    /// envelope is never written and printing is the only way anyone would see it; in machine
    /// mode it is not printed, because the same fact in two formats invites a script to parse the
    /// wrong one.
    /// </remarks>
    public void WriteDiagnostic(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        lock (_gate)
        {
            // Recorded whatever the severity, printed only when it is not hidden: hidden means
            // "carried for tooling, never rendered", so dropping it here would put it out of
            // reach of the envelope and of a host inspecting what happened.
            (_diagnostics ??= ImmutableArray.CreateBuilder<Diagnostic>()).Add(diagnostic);

            if (!IsMachineReadable && diagnostic.Severity != DiagnosticSeverity.Hidden)
            {
                WriteUnlocked(_standardError, Format(diagnostic, SupportsColor));
            }
        }
    }

    /// <inheritdoc/>
    public void SetData(JsonNode? payload)
    {
        // Snapshot the node the way the out-of-process worker does. A handler that reuses or
        // mutates a node after handing it over must not be able to change the envelope that is
        // already being assembled, nor reparent a node that is still in its own tree.
        var copy = payload?.DeepClone();

        lock (_gate)
        {
            _data = copy;
        }
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// A payload that is not an object was already set. Adding a key to an array or a number has
    /// no meaning, and quietly discarding what the handler set would be worse than saying so.
    /// </exception>
    public void AddData(string key, JsonNode? value)
    {
        ArgumentNullException.ThrowIfNull(key);

        lock (_gate)
        {
            if (_data is null)
            {
                _data = new JsonObject();
            }

            if (_data is not JsonObject payload)
            {
                throw new InvalidOperationException(
                    "AddData needs an object payload; this command already set one that is not an object.");
            }

            payload[key] = value?.DeepClone();
        }
    }

    /// <summary>
    /// Writes the envelope for a finished run to standard output and flushes both writers.
    /// </summary>
    /// <param name="envelope">The envelope.</param>
    /// <remarks>
    /// A no-op in text mode: the handler has already written whatever a person should read, and a
    /// JSON document appended to it would be noise in a terminal and a trap in a pipeline.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="envelope"/> is <see langword="null"/>.</exception>
    public void WriteEnvelope(OutputEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        if (IsMachineReadable)
        {
            // Serialize before taking the locks so a serialization failure reaches the caller
            // without any part of a second document being written.
            var document = envelope.ToJsonString() + "\n";

            lock (_gate)
            {
                // One write, one newline: a stream of runs stays a stream of JSON documents, and
                // the writer gate keeps another run from inserting its document inside this one.
                WriteUnlocked(_standardOutput, document);
            }
        }

        lock (_gate)
        {
            FlushUnlocked(_standardOutput);
            FlushUnlocked(_standardError);
        }
    }

    internal void Flush()
    {
        lock (_gate)
        {
            FlushUnlocked(_standardOutput);
            FlushUnlocked(_standardError);
        }
    }

    /// <summary>Gets whether a write or flush to either output stream failed.</summary>
    internal bool OutputFaulted
        => Volatile.Read(ref _outputFaulted) != 0 || Volatile.Read(ref _errorFaulted) != 0;

    /// <summary>Disables colour for later diagnostics and help.</summary>
    internal void DisableColor() => Volatile.Write(ref _suppressColor, 1);

    /// <summary>
    /// Renders a diagnostic the way it appears on standard error.
    /// </summary>
    /// <param name="diagnostic">The diagnostic.</param>
    /// <returns>The rendered text, ending in a newline.</returns>
    /// <remarks>
    /// <c>severity CODE: message</c>, with suggestions on a following indented line. The code is
    /// in the line because it is the stable thing to search for; the severity is spelled out
    /// because <c>RCL1002</c> alone does not tell a reader whether their run stopped.
    /// </remarks>
    public static string Format(Diagnostic diagnostic) => Format(diagnostic, color: false);

    /// <summary>
    /// Renders a diagnostic as <see cref="Format(Diagnostic)"/> does, optionally colouring the
    /// severity word.
    /// </summary>
    /// <param name="diagnostic">The diagnostic.</param>
    /// <param name="color">
    /// Whether to wrap the severity word in ANSI — <c>error</c> in red, <c>warning</c> in yellow.
    /// Only the word is styled: the code is searched for and the message is prose, so both keep the
    /// terminal's own colour. <see langword="false"/> is byte-for-byte the uncoloured form.
    /// </param>
    /// <returns>The rendered text, ending in a newline.</returns>
    public static string Format(Diagnostic diagnostic, bool color)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        var (severity, style) = diagnostic.Severity switch
        {
            DiagnosticSeverity.Error => ("error", "[1;31m"),
            DiagnosticSeverity.Warning => ("warning", "[1;33m"),
            _ => ("note", string.Empty),
        };

        var head = color && style.Length > 0 ? style + severity + "\u001b[0m" : severity;
        var text = $"{head} {TextSanitizer.Escape(diagnostic.Code)}: {TextSanitizer.Escape(diagnostic.Message)}\n";

        if (diagnostic.Suggestions.IsEmpty)
        {
            return text;
        }

        var suggestions = new StringBuilder();

        for (var index = 0; index < diagnostic.Suggestions.Length; index++)
        {
            if (index > 0)
            {
                suggestions.Append(", ");
            }

            suggestions.Append(TextSanitizer.Escape(diagnostic.Suggestions[index]));
        }

        return text + "  did you mean: " + suggestions + "?\n";
    }

    private void WriteTo(TextWriter writer, string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        lock (_gate)
        {
            WriteUnlocked(writer, text);
        }
    }

    // The helpers below assume _gate is held. A broken pipe is a normal way for a reader to stop
    // a pipeline; letting IOException escape RunAsync would turn it into a stack trace and no
    // exit code, and retrying would only fail again. The fault is recorded so Complete can report
    // a failed run once instead.
    private void WriteUnlocked(TextWriter writer, string text)
    {
        if (IsFaulted(writer))
        {
            return;
        }

        lock (GateFor(writer))
        {
            try
            {
                writer.Write(text);
            }
            catch (Exception exception) when (IsWriteFailure(exception))
            {
                MarkFaulted(writer);
            }
        }
    }

    private void FlushUnlocked(TextWriter writer)
    {
        if (IsFaulted(writer))
        {
            return;
        }

        lock (GateFor(writer))
        {
            try
            {
                writer.Flush();
            }
            catch (Exception exception) when (IsWriteFailure(exception))
            {
                MarkFaulted(writer);
            }
        }
    }

    private object GateFor(TextWriter writer)
        => ReferenceEquals(writer, _standardOutput) ? _outputGate : _errorGate;

    private bool IsFaulted(TextWriter writer)
        => ReferenceEquals(writer, _standardOutput)
            ? Volatile.Read(ref _outputFaulted) != 0
            : Volatile.Read(ref _errorFaulted) != 0;

    private void MarkFaulted(TextWriter writer)
    {
        ref var flag = ref (ReferenceEquals(writer, _standardOutput) ? ref _outputFaulted : ref _errorFaulted);
        Volatile.Write(ref flag, 1);
    }

    private static bool IsWriteFailure(Exception exception)
        => exception is IOException or ObjectDisposedException or EncoderFallbackException;

    private static object WriterGateFor(TextWriter writer)
        => WriterGates.GetValue(writer, static _ => new object());
}
