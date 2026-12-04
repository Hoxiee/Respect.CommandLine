using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;

namespace Respect.CommandLine;

/// <summary>
/// What the binder is allowed to consult besides the command line.
/// </summary>
/// <remarks>
/// The parser is a pure function; the binder cannot be, because the Command Line Interface
/// Guidelines put an environment variable and a configuration file between the command line and
/// a declared default. Every impure edge is therefore a property here, which keeps the impurity
/// in one visible place and lets a test bind hermetically by supplying its own reader.
/// </remarks>
public sealed class BindingOptions
{
    private readonly ImmutableArray<IConfigurationSource> _configurationSources = [];
    private readonly ImmutableArray<string> _commandPath = [];

    /// <summary>Gets the converters used to read declared value types.</summary>
    public ValueConverterRegistry Converters { get; init; } = ValueConverterRegistry.Default;

    /// <summary>
    /// Gets the configuration sources, consulted in order after the environment.
    /// </summary>
    public ImmutableArray<IConfigurationSource> ConfigurationSources
    {
        get => _configurationSources;
        init => _configurationSources = value.IsDefault ? [] : value;
    }

    /// <summary>
    /// Gets the resolved command path, passed to each configuration source so that it can answer
    /// per command.
    /// </summary>
    public ImmutableArray<string> CommandPath
    {
        get => _commandPath;
        init => _commandPath = value.IsDefault ? [] : value;
    }

    /// <summary>
    /// Gets how an environment variable is read.
    /// </summary>
    /// <remarks>
    /// Replaceable so that a test can state the environment it is testing instead of mutating the
    /// one it runs in. A host that wants no environment lookups at all supplies
    /// <c>static _ =&gt; null</c> rather than needing a flag for it.
    /// </remarks>
    public Func<string, string?> EnvironmentVariableReader { get; init; } = Environment.GetEnvironmentVariable;
}

/// <summary>
/// The values bound for one invocation, and what went wrong while binding them.
/// </summary>
public sealed class BindingResult
{
    internal BindingResult(IParsedValues values, ImmutableArray<Diagnostic> diagnostics)
    {
        Values = values;
        Diagnostics = diagnostics;
        HasErrors = diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    /// <summary>Gets the bound values.</summary>
    public IParsedValues Values { get; }

    /// <summary>
    /// Gets what binding found wrong.
    /// </summary>
    /// <remarks>
    /// Binding's own diagnostics only. The parser's are on <see cref="ParseResult.Diagnostics"/>
    /// and stay there: each stage reports what it knows, and a caller that wants everything
    /// concatenates once rather than reading the same complaint twice.
    /// </remarks>
    public ImmutableArray<Diagnostic> Diagnostics { get; }

    /// <summary>Gets a value indicating whether any diagnostic is an error.</summary>
    public bool HasErrors { get; }
}

/// <summary>
/// Turns a <see cref="ParseResult"/> into typed values, filling in what the command line did not
/// say from the environment, from configuration, and from declared defaults.
/// </summary>
/// <remarks>
/// <para>
/// The precedence chain is the one the Command Line Interface Guidelines describe: command line,
/// then environment variable, then configuration source, then declared default. The first source
/// that has a value wins outright — sources are not merged, because a partially inherited list
/// is a value nobody wrote and nobody can predict.
/// </para>
/// <para>
/// Only the command line counts as <see cref="IParsedValues.WasSpecified"/>. That distinction is
/// what the whole chain rests on: a tool cannot layer configuration over defaults, and cannot
/// tell the user which settings are actually theirs, if "present" and "typed" are the same
/// question. It is also why conflicts and dependencies below are judged on what was typed.
/// </para>
/// <para>
/// Positional arguments take a value from the command line or from their declared default and
/// from nowhere else, which the model already implies by giving only an option an
/// <see cref="OptionDescriptor.EnvironmentVariable"/>: an operand has no name the user could see
/// in the line, so an operand arriving from the environment would make the same command line
/// mean different things in different shells.
/// </para>
/// </remarks>
public static class ValueBinder
{
    /// <summary>
    /// Binds the values of one parsed command line.
    /// </summary>
    /// <param name="parse">The parse to bind.</param>
    /// <param name="options">What may be consulted besides the command line, or defaults.</param>
    /// <returns>The bound values and any diagnostics binding produced.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="parse"/> is <see langword="null"/>.</exception>
    public static BindingResult Bind(ParseResult parse, BindingOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(parse);

        return new Binder(parse, options ?? new BindingOptions()).Run();
    }

    /// <summary>
    /// One binding pass. Exists so that the state a pass needs is not threaded through
    /// half a dozen static methods.
    /// </summary>
    private sealed class Binder
    {
        private readonly ImmutableArray<Diagnostic>.Builder _diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
        private readonly Dictionary<string, BoundValue> _byName = new(StringComparer.Ordinal);
        private readonly List<BoundValue> _bound = [];
        private readonly List<OptionDescriptor> _options;
        private readonly BindingOptions _settings;
        private readonly ParseResult _parse;

        internal Binder(ParseResult parse, BindingOptions settings)
        {
            _parse = parse;
            _settings = settings;
            _options = EffectiveOptions(parse.Syntax);
        }

        internal BindingResult Run()
        {
            foreach (var option in _options)
            {
                BindOption(option);
            }

            foreach (var argument in _parse.Syntax.Arguments)
            {
                BindArgument(argument);
            }

            // Cross-option rules run last on purpose: whether a dependency is satisfied depends on
            // values that may have come from any source, so nothing can be judged until every
            // source has been consulted.
            foreach (var option in _options)
            {
                ValidateOption(option);
            }

            var values = new BoundValues([.. _bound], _parse.UnparsedTokens);

            return new BindingResult(values, _diagnostics.ToImmutable());
        }

        /// <summary>
        /// The options a command actually answers to: its own, then the global ones it does not
        /// shadow. A local declaration wins, which registration already warned about (RCL2006).
        /// </summary>
        /// <param name="syntax">The command's syntax.</param>
        /// <returns>The effective options.</returns>
        private static List<OptionDescriptor> EffectiveOptions(CommandSyntax syntax)
        {
            var options = new List<OptionDescriptor>(syntax.Options.Length + syntax.GlobalOptions.Length);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var option in syntax.Options)
            {
                if (seen.Add(option.Name))
                {
                    options.Add(option);
                }
            }

            foreach (var option in syntax.GlobalOptions)
            {
                if (seen.Add(option.Name))
                {
                    options.Add(option);
                }
            }

            return options;
        }

        private void BindOption(OptionDescriptor option)
        {
            if (_parse.TryGetOption(option.Name, out var parsed))
            {
                BindFromCommandLine(option, parsed);
                return;
            }

            if (option.EnvironmentVariable is { Length: > 0 } variable)
            {
                var raw = _settings.EnvironmentVariableReader(variable);
                if (!string.IsNullOrEmpty(raw))
                {
                    // One value, never split: what a delimiter means inside an environment
                    // variable is the host's convention, not this framework's, and guessing at
                    // one would silently mangle a path containing it.
                    Add(option.Name, ConvertAll(option, [raw], ValueSource.EnvironmentVariable, variable),
                        ValueSource.EnvironmentVariable, occurrences: 0);
                    return;
                }
            }

            foreach (var source in _settings.ConfigurationSources)
            {
                if (source.TryGetValue(_settings.CommandPath, option.Name, out var configured) &&
                    configured is not null)
                {
                    Add(option.Name, ConvertAll(option, [configured], ValueSource.Configuration, "configuration"),
                        ValueSource.Configuration, occurrences: 0);
                    return;
                }
            }

            if (option.DefaultValue is { } declared)
            {
                Add(option.Name, ConvertAll(option, [declared], ValueSource.Default, "its declared default"),
                    ValueSource.Default, occurrences: 0);
            }
        }

        private void BindFromCommandLine(OptionDescriptor option, ParsedOption parsed)
        {
            if (option.Arity.IsFlag)
            {
                // A flag's value is its polarity, and the last occurrence decides it, so that a
                // preset or an alias turning something on can still be overridden by --no-thing.
                Add(option.Name, [!parsed.IsNegated], ValueSource.CommandLine, parsed.Count);
                return;
            }

            // A non-repeatable option's last occurrence wins, the same rule the flag path applies
            // through IsNegated and the rule ParserOptions.StrictRepeats documents. Accumulating
            // every occurrence here would make `--output a --output b` bind `a`, silently ignoring
            // the override the user typed second.
            var supplied = option.Repeatable ? parsed.Values : parsed.Last.Values;

            if (supplied.IsEmpty)
            {
                // An optional value, stated but left unstated: `--pager` with no WHEN. The declared
                // default answers "what value does this option have when its value is not given",
                // which covers this as much as it covers absence — and WasSpecified still tells the
                // two apart, since only one of them is something the user typed.
                ImmutableArray<object?> fallback = option.DefaultValue is { } declared
                    ? ConvertAll(option, [declared], ValueSource.CommandLine, "its declared default")
                    : [];

                Add(option.Name, fallback, ValueSource.CommandLine, parsed.Count);
                return;
            }

            var values = ImmutableArray.CreateBuilder<object?>(supplied.Length);

            foreach (var value in supplied)
            {
                if (TryConvertOne(option.Name, option.ValueType, option.AllowedValues, value.Text,
                        ValueSource.CommandLine, origin: null, value.TokenIndex, out var converted))
                {
                    values.Add(converted);
                }
            }

            Add(option.Name, values.ToImmutable(), ValueSource.CommandLine, parsed.Count);
        }

        private void BindArgument(ArgumentDescriptor argument)
        {
            if (_parse.TryGetArgument(argument.Name, out var parsed) && !parsed.Values.IsEmpty)
            {
                var values = ImmutableArray.CreateBuilder<object?>(parsed.Values.Length);

                foreach (var value in parsed.Values)
                {
                    if (TryConvertOne(argument.Name, argument.ValueType, argument.AllowedValues, value.Text,
                            ValueSource.CommandLine, origin: null, value.TokenIndex, out var converted))
                    {
                        values.Add(converted);
                    }
                }

                Add(argument.Name, values.ToImmutable(), ValueSource.CommandLine, occurrences: 0);
                return;
            }

            if (argument.DefaultValue is { } declared &&
                TryConvertOne(argument.Name, argument.ValueType, argument.AllowedValues, declared,
                    ValueSource.Default, "its declared default", tokenIndex: null, out var defaulted))
            {
                Add(argument.Name, [defaulted], ValueSource.Default, occurrences: 0);
            }
        }

        private ImmutableArray<object?> ConvertAll(
            OptionDescriptor option, ImmutableArray<string> raw, ValueSource source, string origin)
        {
            var values = ImmutableArray.CreateBuilder<object?>(raw.Length);

            foreach (var text in raw)
            {
                if (TryConvertOne(option.Name, option.ValueType, option.AllowedValues, text, source, origin,
                        tokenIndex: null, out var value))
                {
                    values.Add(value);
                }
            }

            return values.ToImmutable();
        }

        /// <summary>
        /// Converts one value, reporting rather than throwing when it cannot.
        /// </summary>
        /// <returns><see langword="true"/> when a value was produced.</returns>
        private bool TryConvertOne(
            string target,
            ValueTypeRef valueType,
            ImmutableArray<string> allowedValues,
            string raw,
            ValueSource source,
            string? origin,
            int? tokenIndex,
            out object? value)
        {
            value = null;

            if (!allowedValues.IsEmpty)
            {
                // A closed set is a vocabulary, not a spelling test: it is matched without regard to
                // case, and the declared spelling is what binds. So `--mode Careful` and
                // `--mode careful` are the same choice, a handler always sees the one form the author
                // wrote down, and a case-sensitive converter behind the set can no longer reject a
                // value the set just accepted.
                var canonical = CanonicalAllowedValue(allowedValues, raw);
                if (canonical is null)
                {
                    Report(
                        DiagnosticCodes.InvalidValue,
                        $"{Describe(target, source, origin)}: '{raw}' is not one of {string.Join(", ", allowedValues)}.",
                        target,
                        tokenIndex,
                        Suggestions.For(raw, allowedValues, 3));

                    return false;
                }

                raw = canonical;
            }

            if (!_settings.Converters.TryGet(valueType, out var converter))
            {
                // A declared type nothing can read is the plugin author's mistake, not the user's,
                // and it is reported rather than thrown for the usual reason: a plugin must not be
                // able to end the host's process by naming a type the host never registered. The
                // raw text is still bound, so a handler reading it as text keeps working while the
                // diagnostic is what stops the invocation.
                Report(
                    DiagnosticCodes.UnknownValueType,
                    $"No converter is registered for value type '{valueType.Name}', declared by '{target}'.",
                    target,
                    tokenIndex,
                    []);

                value = raw;
                return true;
            }

            var context = new ValueConversionContext
            {
                Target = target,
                ValueType = valueType,
                AllowedValues = allowedValues,
            };

            if (converter.TryConvert(raw, context, out value, out var error))
            {
                return true;
            }

            Report(
                DiagnosticCodes.InvalidValue,
                $"{Describe(target, source, origin)}: {error}",
                target,
                tokenIndex,
                []);

            value = null;
            return false;
        }

        /// <summary>
        /// Finds the entry of a closed set that a raw value names, ignoring case, and returns it in
        /// its declared spelling — the canonical form the rest of binding uses.
        /// </summary>
        /// <returns>The declared spelling, or <see langword="null"/> when nothing matches.</returns>
        private static string? CanonicalAllowedValue(ImmutableArray<string> allowedValues, string raw)
        {
            foreach (var allowed in allowedValues)
            {
                if (string.Equals(allowed, raw, StringComparison.OrdinalIgnoreCase))
                {
                    return allowed;
                }
            }

            return null;
        }

        private void ValidateOption(OptionDescriptor option)
        {
            if (option.Required && !_byName.ContainsKey(option.Name))
            {
                Report(
                    DiagnosticCodes.MissingRequiredOption,
                    $"Option '--{option.Name}' is required.",
                    option.Name,
                    tokenIndex: null,
                    []);
            }

            if (!_parse.WasSpecified(option.Name))
            {
                // Conflicts and dependencies are about what the user typed. A conflict between two
                // inherited values is not a mistake they made on this line, and refusing to run
                // because a configuration file disagrees with itself would leave them no way
                // forward from the command line.
                return;
            }

            foreach (var other in option.ConflictsWith)
            {
                if (_parse.WasSpecified(other) &&
                    string.CompareOrdinal(option.Name, other) < 0)
                {
                    // Reported once per pair rather than once per direction: the two options are
                    // symmetrically at fault, and saying so twice is noise.
                    Report(
                        DiagnosticCodes.ConflictingOptions,
                        $"Options '--{option.Name}' and '--{other}' cannot be used together.",
                        option.Name,
                        tokenIndex: null,
                        []);
                }
            }

            foreach (var other in option.DependsOn)
            {
                if (!_byName.ContainsKey(other))
                {
                    // Satisfied from any source, not only from the command line: a dependency met
                    // by configuration is met, and demanding it be retyped would defeat the point
                    // of having a configuration file.
                    Report(
                        DiagnosticCodes.UnsatisfiedDependency,
                        $"Option '--{option.Name}' requires '--{other}', which has no value.",
                        option.Name,
                        tokenIndex: null,
                        []);
                }
            }
        }

        /// <summary>
        /// Names the thing a message is about, saying where its value came from when the user did
        /// not type it — otherwise a complaint about a value nobody can see in the line reads as
        /// nonsense.
        /// </summary>
        private static string Describe(string target, ValueSource source, string? origin)
            => source == ValueSource.CommandLine || origin is null
                ? $"Invalid value for '{target}'"
                : $"Invalid value for '{target}' from {origin}";

        private void Report(
            string code, string message, string target, int? tokenIndex, ImmutableArray<string> suggestions)
            => _diagnostics.Add(new Diagnostic
            {
                Code = code,
                Severity = DiagnosticSeverity.Error,
                Message = message,
                Target = target,
                TokenIndex = tokenIndex,
                Suggestions = suggestions,
            });

        private void Add(string name, ImmutableArray<object?> values, ValueSource source, int occurrences)
        {
            var bound = new BoundValue(name, values, source, occurrences);

            _bound.Add(bound);
            _byName[name] = bound;
        }
    }
}

/// <summary>
/// One name's bound values and where they came from.
/// </summary>
internal sealed class BoundValue
{
    internal BoundValue(string name, ImmutableArray<object?> values, ValueSource source, int occurrences)
    {
        Name = name;
        Values = values;
        Source = source;
        Occurrences = occurrences;
    }

    internal string Name { get; }

    internal ImmutableArray<object?> Values { get; }

    internal ValueSource Source { get; }

    internal int Occurrences { get; }
}

/// <summary>
/// The <see cref="IParsedValues"/> the binder produces.
/// </summary>
/// <remarks>
/// Internal by intention. A handler is handed the interface, so the shape of the implementation
/// is not part of the contract and can change without a major version.
/// </remarks>
internal sealed class BoundValues : IParsedValues
{
    private readonly Dictionary<string, BoundValue> _byName;
    private readonly ImmutableArray<BoundValue> _bound;

    internal BoundValues(ImmutableArray<BoundValue> bound, ImmutableArray<string> unparsedTokens)
    {
        _bound = bound;
        _byName = new Dictionary<string, BoundValue>(bound.Length, StringComparer.Ordinal);

        foreach (var value in bound)
        {
            _byName[value.Name] = value;
        }

        UnparsedTokens = unparsedTokens.IsDefault ? [] : unparsedTokens;
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> Names => [.. _bound.Select(value => value.Name)];

    /// <inheritdoc/>
    public IReadOnlyList<string> UnparsedTokens { get; }

    /// <inheritdoc/>
    public bool WasSpecified(string name) => GetSource(name) == ValueSource.CommandLine;

    /// <inheritdoc/>
    public ValueSource GetSource(string name)
        => TryGet(name, out var bound) ? bound.Source : ValueSource.None;

    /// <inheritdoc/>
    public int GetOccurrenceCount(string name) => TryGet(name, out var bound) ? bound.Occurrences : 0;

    /// <inheritdoc/>
    public bool TryGetRawValue(string name, out object? value)
    {
        if (TryGet(name, out var bound) && !bound.Values.IsEmpty)
        {
            value = bound.Values[0];
            return true;
        }

        value = null;
        return false;
    }

    /// <inheritdoc/>
    public IReadOnlyList<object?> GetRawValues(string name)
        => TryGet(name, out var bound) ? bound.Values : [];

    private bool TryGet(string name, [NotNullWhen(true)] out BoundValue? bound)
    {
        if (name is null)
        {
            bound = null;
            return false;
        }

        return _byName.TryGetValue(name, out bound);
    }
}
