using System.Collections.Immutable;
using System.Text.Json;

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
    private JsonElement? _details;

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

    /// <summary>Gets optional machine-readable evidence about the problem as a JSON value.</summary>
    /// <remarks>
    /// <para>
    /// The framework assigns no schema to this value: a host, validator, or handler attaches
    /// whatever structure its consumer understands, and the envelope and process transport carry
    /// it without interpreting it. A JSON object is the usual shape, but any JSON value is legal.
    /// In-process redaction, equality, hashing, and envelope serialization handle any nesting
    /// depth iteratively; the out-of-process protocol's 128-level frame depth includes the
    /// message and diagnostic wrappers, so details too deep for a frame fail it with
    /// <see cref="DiagnosticCodes.TransportFailed"/> rather than being truncated.
    /// </para>
    /// <para>
    /// This is evidence for a machine, not prose for a terminal. Text rendering ignores it; JSON
    /// output writes it as <c>details</c> when present and omits the key when it is
    /// <see langword="null"/>, as for every other optional diagnostic member. String values and
    /// property names inside the value pass through the same secret redaction as diagnostic text.
    /// </para>
    /// <para>
    /// A JSON <c>null</c> or default <see cref="JsonElement"/> is normalized to
    /// <see langword="null"/>, so absent details have one representation. A non-null element is
    /// cloned when assigned, so the diagnostic stays valid after the source
    /// <see cref="JsonDocument"/> is disposed. Values of any nesting depth are accepted;
    /// in-process redaction, equality, hashing, and envelope serialization walk them iteratively,
    /// while the process transport enforces its 128-level frame depth.
    /// </para>
    /// </remarks>
    public JsonElement? Details
    {
        get => _details;
        init
        {
            if (value is { } element && element.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
            {
                _details = element.Clone();
            }
            else
            {
                _details = null;
            }
        }
    }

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
            && JsonEqual(Details, other.Details)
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
            HashCode.Combine(StructuralEquality.Combine(Suggestions), JsonHashCode(Details)));

    private static bool JsonEqual(JsonElement? left, JsonElement? right)
    {
        if (left is not { } value)
        {
            return right is null;
        }

        return right is { } other && JsonEqual(value, other);
    }

    private static bool JsonEqual(JsonElement left, JsonElement right)
    {
        // Structural comparison runs on an explicit stack so hostile or deeply nested evidence
        // cannot overflow the call stack. Objects compare as multisets of name/value pairs,
        // keeping duplicate keys significant, and numbers compare by their raw token.
        var tasks = new Stack<EqualTask>();
        var results = new Stack<bool>();
        tasks.Push(EqualTask.Compare(left, right));

        while (tasks.Count > 0)
        {
            var task = tasks.Pop();

            switch (task.Kind)
            {
                case EqualTaskKind.Compare:
                    {
                        var currentLeft = task.Left;
                        var currentRight = task.Right;

                        if (currentLeft.ValueKind != currentRight.ValueKind)
                        {
                            results.Push(false);
                            break;
                        }

                        switch (currentLeft.ValueKind)
                        {
                            case JsonValueKind.Object:
                                {
                                    var leftMembers = new List<(string Name, JsonElement Value)>();
                                    var rightMembers = new List<(string Name, JsonElement Value)>();

                                    foreach (var property in currentLeft.EnumerateObject())
                                    {
                                        leftMembers.Add((property.Name, property.Value));
                                    }

                                    foreach (var property in currentRight.EnumerateObject())
                                    {
                                        rightMembers.Add((property.Name, property.Value));
                                    }

                                    if (leftMembers.Count != rightMembers.Count)
                                    {
                                        results.Push(false);
                                        break;
                                    }

                                    tasks.Push(EqualTask.Object(
                                        leftMembers,
                                        leftIndex: 0,
                                        candidateStart: 0,
                                        rightMembers,
                                        new bool[rightMembers.Count]));
                                    break;
                                }

                            case JsonValueKind.Array:
                                {
                                    var leftItems = new List<JsonElement>();

                                    foreach (var item in currentLeft.EnumerateArray())
                                    {
                                        leftItems.Add(item);
                                    }

                                    var rightItems = new List<JsonElement>();

                                    foreach (var item in currentRight.EnumerateArray())
                                    {
                                        rightItems.Add(item);
                                    }

                                    if (leftItems.Count != rightItems.Count)
                                    {
                                        results.Push(false);
                                        break;
                                    }

                                    tasks.Push(EqualTask.Array(leftItems, rightItems, index: 0));
                                    break;
                                }

                            case JsonValueKind.String:
                                results.Push(string.Equals(currentLeft.GetString(), currentRight.GetString(), StringComparison.Ordinal));
                                break;

                            case JsonValueKind.Number:
                                results.Push(string.Equals(currentLeft.GetRawText(), currentRight.GetRawText(), StringComparison.Ordinal));
                                break;

                            default:
                                results.Push(true);
                                break;
                        }

                        break;
                    }

                case EqualTaskKind.ArrayStep:
                    {
                        if (task.Index == task.LeftItems!.Count)
                        {
                            results.Push(true);
                            break;
                        }

                        tasks.Push(EqualTask.ArrayAfterChild(task.LeftItems, task.RightItems!, task.Index));
                        tasks.Push(EqualTask.Compare(task.LeftItems[task.Index], task.RightItems![task.Index]));
                        break;
                    }

                case EqualTaskKind.ArrayAfterChild:
                    {
                        if (!results.Pop())
                        {
                            results.Push(false);
                            break;
                        }

                        tasks.Push(EqualTask.Array(task.LeftItems!, task.RightItems!, task.Index + 1));
                        break;
                    }

                case EqualTaskKind.ObjectStep:
                    {
                        if (task.LeftMembers!.Count == task.LeftIndex)
                        {
                            results.Push(true);
                            break;
                        }

                        var leftMember = task.LeftMembers[task.LeftIndex];
                        var candidate = -1;

                        for (var index = task.CandidateStart; index < task.RightMembers!.Count; index++)
                        {
                            if (!task.Matched![index]
                                && string.Equals(leftMember.Name, task.RightMembers[index].Name, StringComparison.Ordinal))
                            {
                                candidate = index;
                                break;
                            }
                        }

                        if (candidate < 0)
                        {
                            results.Push(false);
                            break;
                        }

                        tasks.Push(EqualTask.ObjectAfterCandidate(
                            task.LeftMembers,
                            task.LeftIndex,
                            task.RightMembers!,
                            task.Matched!,
                            candidate));
                        tasks.Push(EqualTask.Compare(leftMember.Value, task.RightMembers![candidate].Value));
                        break;
                    }

                case EqualTaskKind.ObjectAfterCandidate:
                    {
                        if (results.Pop())
                        {
                            task.Matched![task.Candidate] = true;
                            tasks.Push(EqualTask.Object(
                                task.LeftMembers!,
                                task.LeftIndex + 1,
                                candidateStart: 0,
                                task.RightMembers!,
                                task.Matched!));
                        }
                        else
                        {
                            tasks.Push(EqualTask.Object(
                                task.LeftMembers!,
                                task.LeftIndex,
                                task.Candidate + 1,
                                task.RightMembers!,
                                task.Matched!));
                        }

                        break;
                    }
            }
        }

        return results.Pop();
    }

    private enum EqualTaskKind : byte
    {
        Compare,
        ArrayStep,
        ArrayAfterChild,
        ObjectStep,
        ObjectAfterCandidate,
    }

    private struct EqualTask
    {
        public EqualTaskKind Kind;
        public JsonElement Left;
        public JsonElement Right;
        public List<JsonElement>? LeftItems;
        public List<JsonElement>? RightItems;
        public List<(string Name, JsonElement Value)>? LeftMembers;
        public List<(string Name, JsonElement Value)>? RightMembers;
        public bool[]? Matched;
        public int Index;
        public int LeftIndex;
        public int Candidate;
        public int CandidateStart;

        public static EqualTask Compare(JsonElement left, JsonElement right)
            => new() { Kind = EqualTaskKind.Compare, Left = left, Right = right };

        public static EqualTask Array(List<JsonElement> left, List<JsonElement> right, int index)
            => new() { Kind = EqualTaskKind.ArrayStep, LeftItems = left, RightItems = right, Index = index };

        public static EqualTask ArrayAfterChild(List<JsonElement> left, List<JsonElement> right, int index)
            => new() { Kind = EqualTaskKind.ArrayAfterChild, LeftItems = left, RightItems = right, Index = index };

        public static EqualTask Object(
            List<(string Name, JsonElement Value)> left,
            int leftIndex,
            int candidateStart,
            List<(string Name, JsonElement Value)> right,
            bool[] matched)
            => new()
            {
                Kind = EqualTaskKind.ObjectStep,
                LeftMembers = left,
                RightMembers = right,
                Matched = matched,
                LeftIndex = leftIndex,
                CandidateStart = candidateStart,
            };

        public static EqualTask ObjectAfterCandidate(
            List<(string Name, JsonElement Value)> left,
            int leftIndex,
            List<(string Name, JsonElement Value)> right,
            bool[] matched,
            int candidate)
            => new()
            {
                Kind = EqualTaskKind.ObjectAfterCandidate,
                LeftMembers = left,
                RightMembers = right,
                Matched = matched,
                LeftIndex = leftIndex,
                Candidate = candidate,
            };
    }

    private static int JsonHashCode(JsonElement? details)
        => details is { } element ? JsonHashCode(element) : 0;

    private static int JsonHashCode(JsonElement element)
    {
        // Hash calculation mirrors JsonEqual iteratively: object member hashes combine with XOR
        // and addition so property order and duplicate keys stay significant and order independent.
        var stack = new Stack<HashFrame>();
        stack.Push(HashFrame.Value(element));
        var pending = 0;

        while (stack.Count > 0)
        {
            var frame = stack.Pop();

            switch (frame.Kind)
            {
                case 0:
                    {
                        var current = frame.Element;

                        switch (current.ValueKind)
                        {
                            case JsonValueKind.Object:
                                stack.Push(HashFrame.Object(current));
                                break;

                            case JsonValueKind.Array:
                                stack.Push(HashFrame.Array(current));
                                break;

                            case JsonValueKind.String:
                                pending = HashCode.Combine(
                                    (int)JsonValueKind.String,
                                    StringComparer.Ordinal.GetHashCode(current.GetString()!));
                                break;

                            case JsonValueKind.Number:
                                pending = HashCode.Combine(
                                    (int)JsonValueKind.Number,
                                    StringComparer.Ordinal.GetHashCode(current.GetRawText()));
                                break;

                            default:
                                pending = (int)current.ValueKind;
                                break;
                        }

                        break;
                    }

                case 1:
                    {
                        if (frame.Waiting)
                        {
                            var memberHash = HashCode.Combine(frame.NameHash, pending);
                            frame.Combined ^= memberHash;
                            frame.Sum = unchecked(frame.Sum + memberHash);
                            frame.Members++;
                            frame.Waiting = false;
                            stack.Push(frame);
                            break;
                        }

                        if (frame.ObjectEnumerator.MoveNext())
                        {
                            var property = frame.ObjectEnumerator.Current;
                            frame.NameHash = StringComparer.Ordinal.GetHashCode(property.Name);
                            frame.Waiting = true;
                            stack.Push(frame);
                            stack.Push(HashFrame.Value(property.Value));
                            break;
                        }

                        pending = HashCode.Combine(
                            (int)JsonValueKind.Object, frame.Members, frame.Combined, frame.Sum);
                        break;
                    }

                default:
                    {
                        if (frame.Waiting)
                        {
                            frame.ArrayHash.Add(pending);
                            frame.Waiting = false;
                            stack.Push(frame);
                            break;
                        }

                        if (frame.ArrayEnumerator.MoveNext())
                        {
                            var item = frame.ArrayEnumerator.Current;
                            frame.Waiting = true;
                            stack.Push(frame);
                            stack.Push(HashFrame.Value(item));
                            break;
                        }

                        pending = frame.ArrayHash.ToHashCode();
                        break;
                    }
            }
        }

        return pending;
    }

    private struct HashFrame
    {
        public byte Kind;
        public JsonElement Element;
        public JsonElement.ObjectEnumerator ObjectEnumerator;
        public JsonElement.ArrayEnumerator ArrayEnumerator;
        public bool Waiting;
        public int Members;
        public int Combined;
        public int Sum;
        public int NameHash;
        public HashCode ArrayHash;

        public static HashFrame Value(JsonElement element)
            => new() { Kind = 0, Element = element };

        public static HashFrame Object(JsonElement element)
            => new() { Kind = 1, ObjectEnumerator = element.EnumerateObject() };

        public static HashFrame Array(JsonElement element)
        {
            var hash = new HashCode();
            hash.Add((int)JsonValueKind.Array);
            return new HashFrame
            {
                Kind = 2,
                ArrayEnumerator = element.EnumerateArray(),
                ArrayHash = hash,
            };
        }
    }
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

    /// <summary>
    /// A serialized command catalog snapshot is malformed, has an unsupported format or model
    /// version, is missing required metadata, or contains an invalid command tree.
    /// </summary>
    public const string InvalidCatalogSnapshot = "RCL2009";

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
