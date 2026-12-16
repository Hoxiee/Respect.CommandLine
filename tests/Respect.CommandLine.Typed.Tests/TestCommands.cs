using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Respect.CommandLine.Typed;

namespace Respect.CommandLine.Typed.Tests;

public sealed record KitchenResult
{
    public required string Name { get; init; }

    [JsonPropertyName("total_count")]
    public int Count { get; init; }

    public List<string> Tags { get; init; } = [];

    [JsonIgnore]
    public string Ignored { get; init; } = string.Empty;
}

[TypedHandler(typeof(TestGeneratedHandlers))]
[Command(
    "tests.kitchen",
    "kitchen",
    Aliases = new[] { "kitchen-cmd" },
    Summary = "Kitchen sink command.",
    Description = "Exercises every descriptor field.",
    Since = "1.0",
    Group = "tools",
    Order = 3,
    PayloadType = "tests.payload",
    OutputType = typeof(KitchenResult),
    ReadOnly = true,
    Effects = CommandEffect.FileRead | CommandEffect.Network,
    AllowUnmatchedTokens = true,
    Examples = new[] { "tests kitchen target" })]
[Example("tests kitchen --output out target", Description = "Writes output.")]
public sealed partial class KitchenArgs
{
    [Option(
        "output",
        Short = 'o',
        Aliases = new[] { "out" },
        Summary = "Output path.",
        Description = "Where to write.",
        ValueName = "DIR",
        ValueType = "path",
        Default = "out",
        Hidden = true,
        Recursive = true,
        EnvironmentVariable = "KITCHEN_OUTPUT",
        ConflictsWith = new[] { "dry-run" },
        DependsOn = new[] { "mode" },
        Secret = true,
        Effects = CommandEffect.FileWrite,
        Since = "1.1")]
    public string Output { get; set; } = string.Empty;

    [Option("mode", Short = 'm', Required = true, AllowedValues = new[] { "fast", "safe" })]
    public string Mode { get; set; } = string.Empty;

    [Option("tag", Aliases = new[] { "tags" })]
    [Completion(CompletionKind.Values, "alpha", "beta")]
    public string[] Tags { get; set; } = Array.Empty<string>();

    [Flag("dry-run", Short = 'd', Negatable = true, Summary = "Do not write.")]
    public bool DryRun { get; set; }

    [Argument(
        "target",
        Required = true,
        ValueName = "TARGET",
        Summary = "Target to process.",
        Description = "The target name.",
        Secret = true,
        Effects = CommandEffect.FileRead,
        Since = "1.0")]
    public string Target { get; set; } = string.Empty;

    [Argument(
        "extra",
        Required = false,
        Variadic = true,
        MaxValues = 3,
        ValueName = "EXTRA",
        Default = "x",
        AllowedValues = new[] { "x", "y" },
        Since = "1.2")]
    public string[] Extra { get; set; } = Array.Empty<string>();

    [Passthrough]
    public string[] Remaining { get; set; } = Array.Empty<string>();
}

public static partial class NestedCommands
{
    [TypedHandler(typeof(TestGeneratedHandlers))]
    [Command("tests.nested", "nested")]
    public sealed partial record NestedArgs(
        [property: Option("count", Default = "2")] int Count,
        [property: Argument] string Name)
    {
        [Flag("verbose", Short = 'v')]
        public bool Verbose { get; set; }
    }

    [TypedHandler(typeof(TestGeneratedHandlers))]
    [Command("tests.nested.direct", "direct")]
    public sealed partial record DirectParameterArgs(
        [Option("value", Default = "5")] int Value);
}

public enum DeployMode
{
    [Value("prod")]
    Production,

    Staging,

    Canary,
}

public sealed record Duration(int Seconds);

public sealed class DurationConverter : IValueConverter
{
    public string TypeName => "tests.duration";

    public bool TryConvert(
        string raw,
        ValueConversionContext context,
        out object? value,
        out string? error)
    {
        _ = context;

        if (raw.EndsWith('s') && int.TryParse(raw.AsSpan(0, raw.Length - 1), out var seconds))
        {
            value = new Duration(seconds);
            error = null;
            return true;
        }

        value = null;
        error = "expected a duration such as 30s";
        return false;
    }
}

public sealed class ThemeProvider : ICompletionProvider
{
    public string Name => "themes";

    public ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
        CompletionContext context,
        CancellationToken cancellationToken)
    {
        _ = context;
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(ImmutableArray.Create(
            CompletionItem.For("dark"),
            CompletionItem.For("light")));
    }
}

[TypedHandler(typeof(TestGeneratedHandlers))]
[Command("tests.enums", "enums")]
public sealed partial class EnumArgs
{
    [Option("mode", Default = "staging")]
    public DeployMode Mode { get; set; }

    [Option("optional-mode")]
    public DeployMode? OptionalMode { get; set; }

    [Option("modes")]
    public DeployMode[] Modes { get; set; } = Array.Empty<DeployMode>();

    [Option("wait")]
    [ValueConverter(typeof(DurationConverter))]
    public Duration Wait { get; set; } = new(0);

    [Argument("delay", Required = false, ValueConverter = typeof(DurationConverter))]
    public Duration? Delay { get; set; }
}

[TypedHandler(typeof(TestGeneratedHandlers))]
[Command("tests.completion", "completion")]
public sealed partial class CompletionArgs
{
    [Option("values")]
    [Completion(CompletionKind.Values, "one", "two")]
    public string Values { get; set; } = string.Empty;

    [Option("file")]
    [Completion(CompletionKind.File, FilePattern = "*.json")]
    public string File { get; set; } = string.Empty;

    [Option("directory")]
    [Completion(CompletionKind.Directory)]
    public string Directory { get; set; } = string.Empty;

    [Option("command")]
    [Completion(CompletionKind.Command)]
    public string Command { get; set; } = string.Empty;

    [Option("theme")]
    [CompletionProvider(typeof(ThemeProvider))]
    public string Theme { get; set; } = string.Empty;

    [Option("inline-provider")]
    [Completion(CompletionKind.Custom, Provider = "inline")]
    public string InlineProvider { get; set; } = string.Empty;
}

[TypedHandler(typeof(TestGeneratedHandlers))]
[Command("tests.bind", "bind")]
public sealed partial class BinderArgs
{
    [Option("jobs", Short = 'j', Default = "4")]
    public int Jobs { get; set; }

    [Option("retries")]
    public int? Retries { get; set; }

    [Option("name", EnvironmentVariable = "TEST_TYPED_NAME", Default = "default-name")]
    public string? Name { get; set; }

    [Flag("verbose")]
    public bool Verbose { get; set; }

    [Flag("color")]
    public bool? Color { get; set; }

    [Option("tag")]
    public List<string> Tags { get; set; } = new();

    [Option("alias")]
    public IReadOnlyList<string> Aliases { get; set; } = Array.Empty<string>();

    [Option("level")]
    public DeployMode? Level { get; set; }

    [Argument("rest", Required = false, Variadic = true)]
    public ImmutableArray<string> Rest { get; set; } = ImmutableArray<string>.Empty;

    [Passthrough]
    public string[] Raw { get; set; } = Array.Empty<string>();

    [Passthrough]
    public IReadOnlyList<string> RawList { get; set; } = Array.Empty<string>();

    [Passthrough]
    public ImmutableArray<string> RawImmutable { get; set; } = ImmutableArray<string>.Empty;
}

[TypedHandler(typeof(TestGeneratedHandlers))]
[Command("tests.tail", "tail", AllowUnmatchedTokens = true)]
public sealed partial class TailArgs
{
    [Option("known")]
    public string? Known { get; set; }

    [Argument("first", Required = false)]
    public string? First { get; set; }

    [Passthrough]
    public string[] Tail { get; set; } = Array.Empty<string>();
}

public sealed class RecordingHandler<TArgs> : ITypedCommandHandler<TArgs>
    where TArgs : class, ITypedCommand<TArgs>
{
    private readonly Action<TArgs, CommandContext> _onExecute;

    public RecordingHandler(Action<TArgs, CommandContext> onExecute)
    {
        _onExecute = onExecute;
    }

    public int Calls { get; private set; }

    public ValueTask<CommandResult> ExecuteAsync(
        TArgs arguments,
        CommandContext context,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        Calls++;
        _onExecute(arguments, context);
        return ValueTask.FromResult(CommandResult.Success);
    }
}

internal sealed class FakeParsedValues : IParsedValues
{
    private readonly Dictionary<string, object?> _single = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<object?>> _many = new(StringComparer.Ordinal);

    public FakeParsedValues Single(string name, object? value)
    {
        _single[name] = value;
        return this;
    }

    public FakeParsedValues Many(string name, params object?[] values)
    {
        _many[name] = values;
        return this;
    }

    public FakeParsedValues Unparsed(params string[] values)
    {
        UnparsedTokens = values;
        return this;
    }

    public IReadOnlyList<string> Names => _single.Keys.Concat(_many.Keys).ToList();

    public IReadOnlyList<string> UnparsedTokens { get; private set; } = Array.Empty<string>();

    public bool WasSpecified(string name) => _single.ContainsKey(name) || _many.ContainsKey(name);

    public ValueSource GetSource(string name) => WasSpecified(name) ? ValueSource.CommandLine : ValueSource.None;

    public int GetOccurrenceCount(string name) => WasSpecified(name) ? 1 : 0;

    public bool TryGetRawValue(string name, out object? value)
    {
        if (_single.TryGetValue(name, out value))
        {
            return true;
        }

        if (_many.TryGetValue(name, out var values) && values.Count > 0)
        {
            value = values[0];
            return true;
        }

        value = null;
        return false;
    }

    public IReadOnlyList<object?> GetRawValues(string name)
    {
        if (_many.TryGetValue(name, out var values))
        {
            return values;
        }

        if (_single.TryGetValue(name, out var value))
        {
            return new[] { value };
        }

        return Array.Empty<object?>();
    }
}

[TypedHandler(typeof(TestGeneratedHandlers))]
[Command("tests.nullability", "nullability")]
public sealed partial class NullabilityArgs
{
    [Option("required-text")]
    public string RequiredText { get; set; } = string.Empty;

    [Option("nullable-text")]
    public string? NullableText { get; set; }

    [Option("required-array")]
    public string[] RequiredArray { get; set; } = Array.Empty<string>();

    [Option("nullable-array")]
    public string?[] NullableArray { get; set; } = Array.Empty<string?>();

    [Option("required-list")]
    public List<string> RequiredList { get; set; } = new();

    [Option("nullable-list")]
    public List<string?> NullableList { get; set; } = new();

    [Option("required-immutable")]
    public ImmutableArray<string> RequiredImmutable { get; set; } = ImmutableArray<string>.Empty;

    [Option("nullable-immutable")]
    public ImmutableArray<string?> NullableImmutable { get; set; } = ImmutableArray<string?>.Empty;

    [Option("required-custom")]
    [ValueConverter(typeof(NullReturningConverter))]
    public Duration RequiredCustom { get; set; } = new(0);

    [Option("nullable-custom")]
    [ValueConverter(typeof(NullReturningConverter))]
    public Duration? NullableCustom { get; set; }

    [Argument("required-arg", Required = true)]
    public string RequiredArg { get; set; } = string.Empty;

    [Argument("nullable-arg", Required = false)]
    public string? NullableArg { get; set; }
}

public sealed class NullReturningConverter : IValueConverter
{
    public string TypeName => "tests.null";

    public bool TryConvert(
        string raw,
        ValueConversionContext context,
        out object? value,
        out string? error)
    {
        _ = raw;
        _ = context;
        value = null;
        error = null;
        return true;
    }
}


[TypedHandler(typeof(TestGeneratedHandlers))]
[Command("tests.fast", "fast")]
public sealed partial class FastArgs
{
    [Option("count", Required = true)]
    public int Count { get; set; }

    [Flag("loud")]
    public bool Loud { get; set; }

    [Argument]
    public string Target { get; set; } = string.Empty;
}

public sealed class TestGeneratedHandlers :
    ITypedCommandHandler<KitchenArgs>,
    ITypedCommandHandler<NestedCommands.NestedArgs>,
    ITypedCommandHandler<NestedCommands.DirectParameterArgs>,
    ITypedCommandHandler<EnumArgs>,
    ITypedCommandHandler<CompletionArgs>,
    ITypedCommandHandler<BinderArgs>,
    ITypedCommandHandler<TailArgs>,
    ITypedCommandHandler<NullabilityArgs>,
    ITypedCommandHandler<FastArgs>
{
    public TestGeneratedHandlers()
    {
    }

    ValueTask<CommandResult> ITypedCommandHandler<FastArgs>.ExecuteAsync(FastArgs arguments, CommandContext context, CancellationToken cancellationToken)
    {
        _ = context;
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(CommandResult.FromExitCode(
            arguments.Count * 100 + (arguments.Loud ? 10 : 0) + arguments.Target.Length));
    }

    ValueTask<CommandResult> ITypedCommandHandler<KitchenArgs>.ExecuteAsync(KitchenArgs arguments, CommandContext context, CancellationToken cancellationToken)
        => Execute(arguments, context, cancellationToken);

    ValueTask<CommandResult> ITypedCommandHandler<NestedCommands.NestedArgs>.ExecuteAsync(NestedCommands.NestedArgs arguments, CommandContext context, CancellationToken cancellationToken)
        => Execute(arguments, context, cancellationToken);

    ValueTask<CommandResult> ITypedCommandHandler<NestedCommands.DirectParameterArgs>.ExecuteAsync(NestedCommands.DirectParameterArgs arguments, CommandContext context, CancellationToken cancellationToken)
        => Execute(arguments, context, cancellationToken);

    ValueTask<CommandResult> ITypedCommandHandler<EnumArgs>.ExecuteAsync(EnumArgs arguments, CommandContext context, CancellationToken cancellationToken)
        => Execute(arguments, context, cancellationToken);

    ValueTask<CommandResult> ITypedCommandHandler<CompletionArgs>.ExecuteAsync(CompletionArgs arguments, CommandContext context, CancellationToken cancellationToken)
        => Execute(arguments, context, cancellationToken);

    ValueTask<CommandResult> ITypedCommandHandler<BinderArgs>.ExecuteAsync(BinderArgs arguments, CommandContext context, CancellationToken cancellationToken)
        => Execute(arguments, context, cancellationToken);

    ValueTask<CommandResult> ITypedCommandHandler<TailArgs>.ExecuteAsync(TailArgs arguments, CommandContext context, CancellationToken cancellationToken)
        => Execute(arguments, context, cancellationToken);

    ValueTask<CommandResult> ITypedCommandHandler<NullabilityArgs>.ExecuteAsync(NullabilityArgs arguments, CommandContext context, CancellationToken cancellationToken)
        => Execute(arguments, context, cancellationToken);

    private static ValueTask<CommandResult> Execute<TArgs>(TArgs arguments, CommandContext context, CancellationToken cancellationToken)
        where TArgs : class, ITypedCommand<TArgs>
    {
        _ = arguments;
        _ = context;
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(CommandResult.Success);
    }
}

[TypedApplication("tests", Version = "1.0", Summary = "Typed generator application tests.")]
public static partial class TestTypedHost
{
}
