using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Respect.CommandLine.Typed;

/// <summary>
/// Executes simple typed commands directly without constructing the full application pipeline.
/// </summary>
/// <remarks>
/// A generated typed host tries this path for ordinary invocations and falls back to the complete
/// generated application for anything outside the supported subset: unknown options, global
/// switches, response files, defaults, environment variables, collections, secrets, negation,
/// validation failures, and other non-trivial declarations. The fast path only ever declines
/// before the handler runs.
/// </remarks>
public static class TypedCommandFastPath
{
    /// <summary>
    /// Attempts to parse, bind, and execute one simple typed command directly.
    /// </summary>
    /// <typeparam name="TArgs">The generated typed command arguments type.</typeparam>
    /// <param name="descriptor">The generated command descriptor.</param>
    /// <param name="arguments">The arguments, including the command name.</param>
    /// <param name="handler">The handler to invoke on success.</param>
    /// <param name="cancellationToken">Cancels the invocation.</param>
    /// <param name="result">The pending exit code when the fast path accepted the invocation.</param>
    /// <returns><see langword="true"/> when the fast path handled the invocation; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="descriptor"/>, <paramref name="arguments"/>, or <paramref name="handler"/> is <see langword="null"/>.
    /// </exception>
    public static bool TryRun<TArgs>(
        CommandDescriptor descriptor,
        IReadOnlyList<string> arguments,
        ITypedCommandHandler<TArgs> handler,
        CancellationToken cancellationToken,
        out ValueTask<int> result)
        where TArgs : class, ITypedCommand<TArgs>
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(handler);

        result = default;

        if (cancellationToken.IsCancellationRequested || arguments.Count == 0)
        {
            return false;
        }

        if (!TryParse(descriptor, arguments, out var values))
        {
            return false;
        }

        if (!TArgs.TryBind(values, out var typedArguments, out _))
        {
            return false;
        }

        var output = new FastOutput();
        result = Execute(descriptor, arguments, values, typedArguments, handler, output, cancellationToken);
        return true;
    }

    private static bool TryParse(CommandDescriptor descriptor, IReadOnlyList<string> arguments, out FastValues values)
    {
        values = null!;

        foreach (var argument in arguments)
        {
            if (argument is null || (argument.Length > 0 && argument[0] == '@'))
            {
                return false;
            }
        }

        if (descriptor.AllowUnmatchedTokens
            || descriptor.HasSubcommands
            || descriptor.Visibility == CommandVisibility.Deprecated
            || !string.IsNullOrEmpty(descriptor.DeprecationMessage))
        {
            return false;
        }

        var options = descriptor.Options;

        foreach (var option in options)
        {
            if (option.Secret
                || option.Recursive
                || option.EnvironmentVariable is not null
                || option.DefaultValue is not null
                || option.SupportsNegation
                || option.Repeatable
                || !option.ConflictsWith.IsDefaultOrEmpty
                || !option.DependsOn.IsDefaultOrEmpty
                || IsReserved(option.Name, option.Aliases, option.Short))
            {
                return false;
            }

            if (option.Arity.IsFlag)
            {
                if (option.ValueType.Name != ValueTypeNames.Boolean)
                {
                    return false;
                }
            }
            else if (option.Arity.MinValues != 1
                || option.Arity.MaxValues != 1
                || !IsSupportedScalar(option.ValueType))
            {
                return false;
            }
        }

        var argumentsDescriptors = descriptor.Arguments;

        foreach (var argument in argumentsDescriptors)
        {
            if (argument.Secret
                || argument.DefaultValue is not null
                || argument.Arity.MaxValues != 1
                || argument.Arity.MinValues > 1
                || !IsSupportedScalar(argument.ValueType))
            {
                return false;
            }
        }

        var optionSeen = new bool[options.Length];
        var optionValues = new object?[options.Length];
        var argumentSeen = new bool[argumentsDescriptors.Length];
        var argumentValues = new object?[argumentsDescriptors.Length];
        var nextArgument = 0;

        for (var index = 1; index < arguments.Count; index++)
        {
            var token = arguments[index];

            if (token is null)
            {
                return false;
            }

            if (token.Length > 0 && token[0] == '@')
            {
                return false;
            }

            if (string.Equals(token, "--", StringComparison.Ordinal))
            {
                return false;
            }

            if (token.Length >= 2 && token[0] == '-' && token[1] == '-')
            {
                if (!TryParseLongOption(
                        token,
                        index,
                        arguments,
                        options,
                        optionSeen,
                        optionValues,
                        out var consumed))
                {
                    return false;
                }

                index += consumed;
                continue;
            }

            if (token.Length >= 2 && token[0] == '-')
            {
                if (token.Length != 2
                    || !TryParseShortOption(
                        token[1],
                        index,
                        arguments,
                        options,
                        optionSeen,
                        optionValues,
                        out var consumed))
                {
                    return false;
                }

                index += consumed;
                continue;
            }

            if (nextArgument >= argumentsDescriptors.Length)
            {
                return false;
            }

            var argumentDescriptor = argumentsDescriptors[nextArgument];

            if (!TryConvert(argumentDescriptor.AllowedValues, argumentDescriptor.ValueType, token, out var converted))
            {
                return false;
            }

            argumentSeen[nextArgument] = true;
            argumentValues[nextArgument] = converted;
            nextArgument++;
        }

        for (var index = 0; index < options.Length; index++)
        {
            var option = options[index];

            if (!optionSeen[index] && option.Required)
            {
                return false;
            }
        }

        for (var index = 0; index < argumentsDescriptors.Length; index++)
        {
            if (!argumentSeen[index] && argumentsDescriptors[index].IsRequired)
            {
                return false;
            }
        }

        var parsed = new FastValues();

        for (var index = 0; index < options.Length; index++)
        {
            if (optionSeen[index])
            {
                parsed.Add(options[index].Name, optionValues[index]);
            }
        }

        for (var index = 0; index < argumentsDescriptors.Length; index++)
        {
            if (argumentSeen[index])
            {
                parsed.Add(argumentsDescriptors[index].Name, argumentValues[index]);
            }
        }

        values = parsed;
        return true;
    }

    private static bool TryParseLongOption(
        string token,
        int argumentIndex,
        IReadOnlyList<string> arguments,
        ImmutableArray<OptionDescriptor> options,
        bool[] optionSeen,
        object?[] optionValues,
        out int consumed)
    {
        consumed = 0;
        var equals = token.IndexOf('=', 2);
        var name = equals < 0 ? token.Substring(2) : token.Substring(2, equals - 2);

        if (name.Length == 0)
        {
            return false;
        }

        for (var index = 0; index < options.Length; index++)
        {
            var option = options[index];

            if (!MatchesLongName(option, name))
            {
                continue;
            }

            if (optionSeen[index])
            {
                return false;
            }

            if (option.Arity.IsFlag)
            {
                if (equals >= 0)
                {
                    return false;
                }

                optionSeen[index] = true;
                optionValues[index] = true;
                return true;
            }

            string raw;

            if (equals >= 0)
            {
                raw = token.Substring(equals + 1);
            }
            else
            {
                if (argumentIndex + 1 >= arguments.Count)
                {
                    return false;
                }

                raw = arguments[argumentIndex + 1];

                if (raw is null || (raw.Length >= 2 && raw[0] == '-'))
                {
                    return false;
                }

                consumed = 1;
            }

            if (!TryConvert(option.AllowedValues, option.ValueType, raw, out var converted))
            {
                return false;
            }

            optionSeen[index] = true;
            optionValues[index] = converted;
            return true;
        }

        return false;
    }

    private static bool TryParseShortOption(
        char shortName,
        int argumentIndex,
        IReadOnlyList<string> arguments,
        ImmutableArray<OptionDescriptor> options,
        bool[] optionSeen,
        object?[] optionValues,
        out int consumed)
    {
        consumed = 0;

        for (var index = 0; index < options.Length; index++)
        {
            var option = options[index];

            if (option.Short != shortName)
            {
                continue;
            }

            if (optionSeen[index])
            {
                return false;
            }

            if (option.Arity.IsFlag)
            {
                optionSeen[index] = true;
                optionValues[index] = true;
                return true;
            }

            if (argumentIndex + 1 >= arguments.Count)
            {
                return false;
            }

            var raw = arguments[argumentIndex + 1];

            if (raw is null || (raw.Length >= 2 && raw[0] == '-'))
            {
                return false;
            }

            if (!TryConvert(option.AllowedValues, option.ValueType, raw, out var converted))
            {
                return false;
            }

            optionSeen[index] = true;
            optionValues[index] = converted;
            consumed = 1;
            return true;
        }

        return false;
    }

    private static bool MatchesLongName(OptionDescriptor option, string name)
    {
        if (string.Equals(option.Name, name, StringComparison.Ordinal))
        {
            return true;
        }

        foreach (var alias in option.Aliases)
        {
            if (string.Equals(alias, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsReserved(string name, ImmutableArray<string> aliases, char? shortName)
    {
        if (shortName == 'h')
        {
            return true;
        }

        if (IsReservedName(name))
        {
            return true;
        }

        foreach (var alias in aliases)
        {
            if (IsReservedName(alias))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsReservedName(string name)
        => string.Equals(name, "help", StringComparison.Ordinal)
            || string.Equals(name, "version", StringComparison.Ordinal)
            || string.Equals(name, "json", StringComparison.Ordinal)
            || string.Equals(name, "no-color", StringComparison.Ordinal);

    private static bool IsSupportedScalar(ValueTypeRef type)
        => type.Name is ValueTypeNames.String
            or ValueTypeNames.Path
            or ValueTypeNames.Int32
            or ValueTypeNames.Int64
            or ValueTypeNames.Boolean;

    private static bool TryConvert(
        ImmutableArray<string> allowedValues,
        ValueTypeRef valueType,
        string raw,
        out object? value)
    {
        value = null;

        if (!allowedValues.IsDefaultOrEmpty)
        {
            string? canonical = null;

            foreach (var allowed in allowedValues)
            {
                if (string.Equals(allowed, raw, StringComparison.OrdinalIgnoreCase))
                {
                    canonical = allowed;
                    break;
                }
            }

            if (canonical is null)
            {
                return false;
            }

            raw = canonical;
        }

        switch (valueType.Name)
        {
            case ValueTypeNames.String:
            case ValueTypeNames.Path:
                value = raw;
                return true;

            case ValueTypeNames.Int32:
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intValue))
                {
                    value = intValue;
                    return true;
                }

                return false;

            case ValueTypeNames.Int64:
                if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue))
                {
                    value = longValue;
                    return true;
                }

                return false;

            case ValueTypeNames.Boolean:
                if (TryParseBoolean(raw, out var boolValue))
                {
                    value = boolValue;
                    return true;
                }

                return false;

            default:
                return false;
        }
    }

    private static bool TryParseBoolean(string raw, out bool value)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "true" or "1" or "yes" or "on":
                value = true;
                return true;

            case "false" or "0" or "no" or "off":
                value = false;
                return true;

            default:
                value = false;
                return false;
        }
    }

    private static ValueTask<int> Execute<TArgs>(
        CommandDescriptor descriptor,
        IReadOnlyList<string> arguments,
        FastValues values,
        TArgs typedArguments,
        ITypedCommandHandler<TArgs> handler,
        FastOutput output,
        CancellationToken cancellationToken)
        where TArgs : class, ITypedCommand<TArgs>
    {
        var context = new CommandContext
        {
            Descriptor = descriptor,
            CommandPath = ImmutableArray.Create(arguments[0]),
            Values = values,
            Output = output,
            Redaction = output.Redactor,
            RawArguments = ImmutableArray.CreateRange(arguments),
        };

        ValueTask<CommandResult> pending;

        try
        {
            pending = handler.ExecuteAsync(typedArguments, context, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return ValueTask.FromResult(Cancelled(output, descriptor.Name));
        }
        catch (Exception exception)
        {
            return ValueTask.FromResult(Failed(output, descriptor.Name, exception));
        }

        if (pending.IsCompletedSuccessfully)
        {
            return ValueTask.FromResult(Complete(pending.Result, output, descriptor.Name));
        }

        return AwaitAsync(pending, output, descriptor.Name);
    }

    private static async ValueTask<int> AwaitAsync(
        ValueTask<CommandResult> pending,
        FastOutput output,
        string commandName)
    {
        CommandResult? result;

        try
        {
            result = await pending.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled(output, commandName);
        }
        catch (Exception exception)
        {
            return Failed(output, commandName, exception);
        }

        return Complete(result, output, commandName);
    }

    private static int Complete(CommandResult? result, FastOutput output, string commandName)
    {
        if (result is null)
        {
            output.WriteDiagnostic(Diagnostic.Error(
                DiagnosticCodes.HandlerFailed,
                $"{commandName} returned a null result.",
                commandName));

            return ExitCodes.Failure;
        }

        foreach (var diagnostic in result.Diagnostics)
        {
            output.WriteDiagnostic(diagnostic);
        }

        return output.Faulted && result.ExitCode == ExitCodes.Success
            ? ExitCodes.Failure
            : result.ExitCode;
    }

    private static int Cancelled(FastOutput output, string commandName)
    {
        output.WriteDiagnostic(Diagnostic.Error(
            DiagnosticCodes.Cancelled,
            "The command was interrupted before it finished.",
            commandName));
        return ExitCodes.Cancelled;
    }

    private static int Failed(FastOutput output, string commandName, Exception exception)
    {
        output.WriteDiagnostic(Diagnostic.Error(
            DiagnosticCodes.HandlerFailed,
            $"{commandName} failed: {exception.GetType().Name}: {exception.Message}",
            commandName));
        return ExitCodes.Failure;
    }

    private sealed class FastValues : IParsedValues
    {
        private static readonly IReadOnlyList<string> EmptyTokens = Array.Empty<string>();
        private readonly List<(string Name, object? Value)> _values = [];

        public void Add(string name, object? value) => _values.Add((name, value));

        public IReadOnlyList<string> Names
        {
            get
            {
                var names = new string[_values.Count];

                for (var index = 0; index < names.Length; index++)
                {
                    names[index] = _values[index].Name;
                }

                return names;
            }
        }

        public IReadOnlyList<string> UnparsedTokens => EmptyTokens;

        public bool WasSpecified(string name) => TryFind(name, out _);

        public ValueSource GetSource(string name) => TryFind(name, out _) ? ValueSource.CommandLine : ValueSource.None;

        public int GetOccurrenceCount(string name) => TryFind(name, out _) ? 1 : 0;

        public bool TryGetRawValue(string name, out object? value)
        {
            if (TryFind(name, out var found))
            {
                value = found;
                return true;
            }

            value = null;
            return false;
        }

        public IReadOnlyList<object?> GetRawValues(string name)
            => TryFind(name, out var value) ? [value] : Array.Empty<object?>();

        private bool TryFind(string name, out object? value)
        {
            if (name is not null)
            {
                foreach (var pair in _values)
                {
                    if (string.Equals(pair.Name, name, StringComparison.Ordinal))
                    {
                        value = pair.Value;
                        return true;
                    }
                }
            }

            value = null;
            return false;
        }
    }

    private sealed class FastOutput : IOutput
    {
        private readonly TextWriter _standardOutput = Console.Out;
        private readonly TextWriter _standardError = Console.Error;
        private JsonNode? _data;

        public FastOutput()
        {
            Redactor = new SecretRedactor();
        }

        public SecretRedactor Redactor { get; }

        public bool Faulted { get; private set; }

        public bool IsMachineReadable => false;

        public bool SupportsColor
            => !Console.IsOutputRedirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));

        public int Width => SafeWidth();

        public void Write(string text)
            => WriteTo(_standardOutput, Redactor.Redact(text));

        public void WriteLine(string text = "")
            => WriteTo(_standardOutput, Redactor.Redact(text) + "\n");

        public void WriteError(string text)
            => WriteTo(_standardError, Redactor.Redact(text));

        public void WriteErrorLine(string text = "")
            => WriteTo(_standardError, Redactor.Redact(text) + "\n");

        public void WriteDiagnostic(Diagnostic diagnostic)
        {
            ArgumentNullException.ThrowIfNull(diagnostic);

            var safe = Redactor.RedactDiagnostic(diagnostic);

            if (safe.Severity == DiagnosticSeverity.Hidden)
            {
                return;
            }

            var builder = new StringBuilder();
            builder.Append(safe.Severity switch
            {
                DiagnosticSeverity.Error => "error",
                DiagnosticSeverity.Warning => "warning",
                _ => "note",
            });
            builder.Append(' ').Append(safe.Code).Append(": ").Append(safe.Message).Append('\n');

            if (!safe.Suggestions.IsDefaultOrEmpty)
            {
                builder.Append("  did you mean: ").Append(string.Join(", ", safe.Suggestions)).Append("?\n");
            }

            if (!string.IsNullOrWhiteSpace(safe.Remedy))
            {
                builder.Append("  remedy: ").Append(safe.Remedy).Append('\n');
            }

            if (safe.NextCommand is { } next)
            {
                builder.Append("  next: ").Append(next.Command);

                foreach (var argument in next.Arguments)
                {
                    builder.Append(' ').Append(argument);
                }

                builder.Append('\n');
            }

            WriteTo(_standardError, builder.ToString());
        }

        public void SetData(JsonNode? payload)
        {
            _data = payload?.DeepClone();
        }

        public void AddData(string key, JsonNode? value)
        {
            ArgumentNullException.ThrowIfNull(key);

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

        private void WriteTo(TextWriter writer, string text)
        {
            if (Faulted)
            {
                return;
            }

            try
            {
                writer.Write(text);
                writer.Flush();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or EncoderFallbackException)
            {
                Faulted = true;
            }
        }

        private static int SafeWidth()
        {
            try
            {
                return Console.IsOutputRedirected ? 80 : Console.WindowWidth;
            }
            catch (Exception exception) when (exception is IOException or PlatformNotSupportedException)
            {
                return 80;
            }
        }
    }
}
