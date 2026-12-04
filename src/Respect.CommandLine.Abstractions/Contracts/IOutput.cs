using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace Respect.CommandLine;

/// <summary>
/// The only channel a handler should use to produce output.
/// </summary>
/// <remarks>
/// <para>
/// A handler that writes to <see cref="System.Console"/> directly is bound to a terminal and
/// cannot be reused. Routing everything through this interface is what allows the same
/// command to serve a terminal, a <c>--json</c> consumer, and a GUI shell that renders the
/// result itself.
/// </para>
/// <para>
/// The two lanes are separate on purpose. <see cref="Write(string)"/> is prose for a person;
/// when <see cref="IsMachineReadable"/> is set it is redirected to standard error rather than
/// suppressed, because a pipeline that discards it can do so with <c>2&gt;/dev/null</c> while a
/// person watching the same run still sees progress. <see cref="SetData"/> is the structured
/// result and is the only thing that reaches standard output in machine mode.
/// </para>
/// <para>
/// Anything a person needs to see regardless of mode is an explicit
/// <see cref="WriteError(string)"/>, which goes to standard error and is never suppressed.
/// Diagnostics are recorded for the envelope in machine mode and rendered to standard error in
/// prose mode. That keeps <c>cmd --json 2&gt;/dev/null</c> yielding clean, complete JSON while a
/// person running the same command still sees what went wrong.
/// </para>
/// </remarks>
public interface IOutput
{
    /// <summary>
    /// Gets a value indicating whether output is being consumed by a program rather than a person.
    /// </summary>
    /// <remarks>
    /// Set by <c>--json</c>. A handler can branch on this to skip work that only a human would
    /// want, such as building a progress display, but it does not need to: the prose lane is
    /// suppressed either way.
    /// </remarks>
    bool IsMachineReadable { get; }

    /// <summary>
    /// Gets a value indicating whether ANSI styling will survive to the destination.
    /// </summary>
    /// <remarks>
    /// False when standard output is redirected, when <c>NO_COLOR</c> is set, when
    /// <c>--no-color</c> was passed, or in machine-readable mode.
    /// </remarks>
    bool SupportsColor { get; }

    /// <summary>
    /// Gets the usable width in columns for wrapping prose.
    /// </summary>
    /// <remarks>Falls back to 80 when the width cannot be determined.</remarks>
    int Width { get; }

    /// <summary>
    /// Writes prose to standard output, or to standard error when
    /// <see cref="IsMachineReadable"/> is set so that standard output carries only the envelope.
    /// </summary>
    /// <param name="text">The text to write.</param>
    void Write(string text);

    /// <summary>
    /// Writes prose and a line terminator to standard output, or to standard error when
    /// <see cref="IsMachineReadable"/> is set.
    /// </summary>
    /// <param name="text">The text to write.</param>
    void WriteLine(string text = "");

    /// <summary>Writes to standard error. Never suppressed.</summary>
    /// <param name="text">The text to write.</param>
    void WriteError(string text);

    /// <summary>Writes to standard error with a line terminator. Never suppressed.</summary>
    /// <param name="text">The text to write.</param>
    void WriteErrorLine(string text = "");

    /// <summary>
    /// Reports a structured problem.
    /// </summary>
    /// <param name="diagnostic">The diagnostic.</param>
    /// <remarks>
    /// In prose mode this is formatted to standard error. In machine-readable mode it is
    /// collected into the output envelope and not written to standard error; the envelope is
    /// the one document a machine consumer reads, and duplicating it as prose invites a script
    /// to parse the wrong stream.
    /// </remarks>
    void WriteDiagnostic(Diagnostic diagnostic);

    /// <summary>
    /// Sets the structured result, replacing anything set previously.
    /// </summary>
    /// <param name="payload">The payload, which becomes the envelope's <c>data</c> member.</param>
    /// <remarks>
    /// Taking a <see cref="JsonNode"/> keeps this path free of reflection, so it works under
    /// trimming and ahead-of-time compilation.
    /// </remarks>
    void SetData(JsonNode? payload);

    /// <summary>
    /// Merges a single member into the structured result.
    /// </summary>
    /// <param name="key">The member name.</param>
    /// <param name="value">The member value.</param>
    /// <exception cref="InvalidOperationException">
    /// The payload was already set to something other than a JSON object.
    /// </exception>
    void AddData(string key, JsonNode? value);

    /// <summary>
    /// Sets the structured result from a typed value, using source-generated metadata.
    /// </summary>
    /// <typeparam name="T">The payload type.</typeparam>
    /// <param name="value">The value to serialize.</param>
    /// <param name="typeInfo">
    /// Source-generated metadata for <typeparamref name="T"/>. Passing this rather than
    /// relying on reflection is what keeps the call trim-safe.
    /// </param>
    void SetData<T>(T value, JsonTypeInfo<T> typeInfo)
        => SetData(JsonSerializer.SerializeToNode(value, typeInfo));
}
