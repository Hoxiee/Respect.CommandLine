using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// How serious a <see cref="Diagnostic"/> is.
/// </summary>
public enum DiagnosticSeverity
{
    /// <summary>Suppressed. Carried for tooling but never rendered.</summary>
    Hidden = 0,

    /// <summary>Informational. Rendered to standard error without decoration.</summary>
    Info = 1,

    /// <summary>A problem that did not stop execution, such as invoking a deprecated command.</summary>
    Warning = 2,

    /// <summary>A problem that stopped execution.</summary>
    Error = 3,
}

/// <summary>
/// A single machine-readable problem report.
/// </summary>
/// <remarks>
/// <para>
/// Diagnostics carry a stable <see cref="Code"/> rather than only a message, so that scripts
/// can branch on the failure kind and documentation can be written against it. Messages are
/// free to be reworded; codes are part of the semver contract.
/// </para>
/// <para>
/// <see cref="TokenIndex"/> points into the original argument array, which is what lets the
/// renderer show the user which argument was wrong instead of restating the rule.
/// </para>
/// </remarks>
public sealed record Diagnostic
{
    private readonly ImmutableArray<string> _suggestions = [];

    /// <summary>Gets the stable code, such as <c>RCL1002</c>. See <see cref="DiagnosticCodes"/>.</summary>
    public required string Code { get; init; }

    /// <summary>Gets the severity.</summary>
    public required DiagnosticSeverity Severity { get; init; }

    /// <summary>Gets the human-readable message, without a trailing newline.</summary>
    public required string Message { get; init; }

    /// <summary>
    /// Gets the name of the command, option, or argument the diagnostic concerns.
    /// </summary>
    public string? Target { get; init; }

    /// <summary>
    /// Gets the zero-based index into the original arguments of the token at fault.
    /// </summary>
    public int? TokenIndex { get; init; }

    /// <summary>
    /// Gets near-miss candidates for a "did you mean" hint.
    /// </summary>
    public ImmutableArray<string> Suggestions
    {
        get => _suggestions;
        init => _suggestions = value.OrEmpty();
    }

    /// <summary>Gets an optional human-readable remedy telling the reader what to do next.</summary>
    public string? Remedy { get; init; }

    /// <summary>Gets an optional structured follow-up command related to this diagnostic.</summary>
    public NextCommand? NextCommand { get; init; }

    /// <summary>Creates an error diagnostic.</summary>
    /// <param name="code">The stable code.</param>
    /// <param name="message">The message.</param>
    /// <param name="target">The name of the element at fault.</param>
    /// <param name="tokenIndex">The index of the token at fault.</param>
    /// <returns>The diagnostic.</returns>
    public static Diagnostic Error(string code, string message, string? target = null, int? tokenIndex = null)
        => new()
        {
            Code = code,
            Severity = DiagnosticSeverity.Error,
            Message = message,
            Target = target,
            TokenIndex = tokenIndex,
        };

    /// <summary>Creates a warning diagnostic.</summary>
    /// <param name="code">The stable code.</param>
    /// <param name="message">The message.</param>
    /// <param name="target">The name of the element concerned.</param>
    /// <returns>The diagnostic.</returns>
    public static Diagnostic Warning(string code, string message, string? target = null)
        => new()
        {
            Code = code,
            Severity = DiagnosticSeverity.Warning,
            Message = message,
            Target = target,
        };

    /// <inheritdoc/>
    public override string ToString() => $"{Code}: {Message}";

    /// <inheritdoc/>
    /// <remarks>Compares <see cref="Suggestions"/> element by element; see <see cref="StructuralEquality"/>.</remarks>
    public bool Equals(Diagnostic? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return other is not null
            && string.Equals(Code, other.Code, StringComparison.Ordinal)
            && Severity == other.Severity
            && string.Equals(Message, other.Message, StringComparison.Ordinal)
            && string.Equals(Target, other.Target, StringComparison.Ordinal)
            && TokenIndex == other.TokenIndex
            && string.Equals(Remedy, other.Remedy, StringComparison.Ordinal)
            && NextCommand == other.NextCommand
            && StructuralEquality.SequenceEqual(Suggestions, other.Suggestions);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(
            Code,
            Severity,
            Message,
            Target,
            TokenIndex,
            Remedy,
            NextCommand,
            StructuralEquality.Combine(Suggestions));
}

/// <summary>
/// The stable diagnostic codes the engine emits.
/// </summary>
/// <remarks>
/// <para>
/// <c>RCL1xxx</c> are usage problems, reported at parse or validation time and mapped to
/// <see cref="ExitCodes.UsageError"/>. <c>RCL2xxx</c> are registration problems, raised when a
/// command is contributed rather than when one is invoked. <c>RCL3xxx</c> are execution
/// problems.
/// </para>
/// <para>These values are part of the public contract and are never reused for a different meaning.</para>
/// </remarks>
public static class DiagnosticCodes
{
    /// <summary>The named command does not exist.</summary>
    public const string UnknownCommand = "RCL1001";

    /// <summary>The named option is not declared by the resolved command.</summary>
    public const string UnknownOption = "RCL1002";

    /// <summary>A long-option abbreviation matched more than one option.</summary>
    public const string AmbiguousOption = "RCL1003";

    /// <summary>A required option was not supplied.</summary>
    public const string MissingRequiredOption = "RCL1004";

    /// <summary>An option that requires a value was supplied without one.</summary>
    public const string MissingOptionValue = "RCL1005";

    /// <summary>A value could not be converted to the declared type, or is outside the allowed set.</summary>
    public const string InvalidValue = "RCL1006";

    /// <summary>More operands were supplied than the command declares.</summary>
    public const string TooManyArguments = "RCL1007";

    /// <summary>A required operand was not supplied.</summary>
    public const string MissingRequiredArgument = "RCL1008";

    /// <summary>Two options that declare a conflict were supplied together.</summary>
    public const string ConflictingOptions = "RCL1009";

    /// <summary>An option was supplied without a companion it depends on.</summary>
    public const string UnsatisfiedDependency = "RCL1010";

    /// <summary>An option that is not repeatable was supplied more than once, under a strict policy.</summary>
    public const string RepeatedOption = "RCL1011";

    /// <summary>A value was attached to an option that takes none, as in <c>--verbose=1</c>.</summary>
    public const string UnexpectedOptionValue = "RCL1012";

    /// <summary>A command that only groups subcommands was invoked without naming one.</summary>
    public const string MissingSubcommand = "RCL1013";

    /// <summary>
    /// A converter, environment reader, or configuration source threw while binding a value.
    /// Nothing ran; the exception is reported as a diagnostic instead of escaping the run.
    /// </summary>
    public const string ValueSourceFailed = "RCL1014";

    /// <summary>A response file named with <c>@path</c> does not exist.</summary>
    public const string ResponseFileNotFound = "RCL1015";

    /// <summary>
    /// A response file could not be read, was not valid UTF-8, exceeded a size or nesting
    /// limit, contained a cycle, or contained malformed quoting.
    /// </summary>
    public const string ResponseFileFailed = "RCL1016";

    /// <summary>A host-registered validator rejected the bound values.</summary>
    public const string ValidationFailed = "RCL1017";

    /// <summary>A command-line string could not be split into arguments.</summary>
    public const string MalformedCommandLine = "RCL1018";

    /// <summary>A secret value could not be registered for redaction because it exceeds the supported limit.</summary>
    public const string SecretRejected = "RCL1019";

    /// <summary>A descriptor failed validation when it was contributed.</summary>
    public const string InvalidDescriptor = "RCL2001";

    /// <summary>Two contributions claim the same command identifier.</summary>
    public const string DuplicateCommandId = "RCL2002";

    /// <summary>Two contributions claim the same user-facing name at the same path.</summary>
    public const string CommandNameConflict = "RCL2003";

    /// <summary>A descriptor names a value type that no converter is registered for.</summary>
    public const string UnknownValueType = "RCL2004";

    /// <summary>A contribution names a parent path that no command occupies.</summary>
    public const string UnknownParentPath = "RCL2005";

    /// <summary>A command declares an option that a global option also declares.</summary>
    public const string ShadowedGlobalOption = "RCL2006";

    /// <summary>A provider threw when it was asked for its commands, so it contributed none.</summary>
    public const string ProviderFailed = "RCL2007";

    /// <summary>A command tree declares more commands than the engine will walk.</summary>
    public const string CommandTreeTooLarge = "RCL2008";

    /// <summary>No handler or invoker could be found for a resolved command.</summary>
    public const string NoHandler = "RCL3001";

    /// <summary>A handler threw an unhandled exception.</summary>
    public const string HandlerFailed = "RCL3002";

    /// <summary>Execution was cancelled.</summary>
    public const string Cancelled = "RCL3003";

    /// <summary>A deprecated command or option was used.</summary>
    public const string Deprecated = "RCL3004";

    /// <summary>A preview feature was used, whose behaviour may change before it is stable.</summary>
    public const string Preview = "RCL3005";

    /// <summary>
    /// An out-of-process transport failed: the worker could not be started, exited before
    /// answering, sent a malformed or incompatible frame, or could not carry a value.
    /// </summary>
    public const string TransportFailed = "RCL3006";
}

/// <summary>
/// The process exit codes the engine produces.
/// </summary>
/// <remarks>
/// A handler may return any code it likes; these are the ones the framework itself uses.
/// The choice of <c>2</c> for a usage error follows long-standing GNU practice and is what
/// shell scripts already test for.
/// </remarks>
public static class ExitCodes
{
    /// <summary>The command succeeded.</summary>
    public const int Success = 0;

    /// <summary>The command ran and failed.</summary>
    public const int Failure = 1;

    /// <summary>
    /// The command line itself was wrong: an unknown command or option, a bad value, a
    /// missing required input. Nothing was executed.
    /// </summary>
    public const int UsageError = 2;

    /// <summary>
    /// The application's own setup is wrong: the command catalog reported errors and the host
    /// asked for that to be fatal. Nothing was routed and nothing ran.
    /// </summary>
    /// <remarks>
    /// <c>78</c> is <c>EX_CONFIG</c> from BSD <c>sysexits.h</c>, the nearest thing to a
    /// convention for "the program was assembled wrongly". Deliberately not
    /// <see cref="UsageError"/>: the command line may have been perfect, and a script that
    /// retries on <c>2</c> by rewriting its arguments would retry forever.
    /// </remarks>
    public const int ConfigurationError = 78;

    /// <summary>
    /// Execution was interrupted, conventionally by <c>SIGINT</c>. Follows the shell
    /// convention of 128 plus the signal number.
    /// </summary>
    public const int Cancelled = 130;
}
