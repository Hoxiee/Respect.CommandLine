using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// Guards the hand-written equality on the model records.
/// </summary>
/// <remarks>
/// <para>
/// The records compare their collections element by element rather than by reference, which
/// means <see cref="object.Equals(object?)"/> and <see cref="object.GetHashCode"/> are written
/// out by hand instead of generated — and a hand-written comparison silently stops covering a
/// member the moment someone adds one. That failure is quiet and expensive: two descriptors
/// differing only in the forgotten member would compare equal, so a registry would treat a
/// changed command as unchanged and a round trip would look correct while losing data.
/// </para>
/// <para>
/// So rather than trust review, this walks every writable member of every model record, changes
/// it, and insists the result is no longer equal. The list of covered types is itself checked
/// against the assembly, so adding a record fails here until it is populated below.
/// </para>
/// <para>
/// What this cannot catch is a collection member that <em>is</em> listed but compared with the
/// default comparer — <see cref="ImmutableArray{T}"/> compares by underlying reference, so a
/// mutation still reads as unequal. That is what the round trip in
/// <see cref="DescriptorSerializationTests"/> is for: it produces equal contents in different
/// arrays, which only a structural comparison accepts.
/// </para>
/// </remarks>
public sealed class ModelEqualityTests
{
    private static readonly Dictionary<string, Func<object>> Populators = new(StringComparer.Ordinal)
    {
        [nameof(CommandDescriptor)] = () => new CommandDescriptor
        {
            Id = new CommandId("acme.build"),
            Name = "build",
            Aliases = ["b"],
            Summary = "Compiles the project",
            Description = "A longer description.",
            Options = [new OptionDescriptor { Name = "force" }],
            Arguments = [new ArgumentDescriptor { Name = "project" }],
            Examples = [new ExampleDescriptor { CommandLine = "acme build" }],
            Visibility = CommandVisibility.Deprecated,
            AllowUnmatchedTokens = true,
            DeprecationMessage = "Use 'acme make' instead.",
            Since = "0.1.0",
            Group = "build",
            Order = 3,
            PayloadType = "acme.build-result",
            Execution = CommandExecutionMode.ReadOnly,
            Effects = CommandEffect.Network | CommandEffect.FileRead,
            Metadata = ImmutableDictionary<string, string>.Empty.Add("category", "development"),
        },

        [nameof(OptionDescriptor)] = () => new OptionDescriptor
        {
            Name = "output",
            Aliases = ["out-dir"],
            Short = 'o',
            Summary = "Write generated files to DIR",
            Description = "Created if it does not exist.",
            ValueType = ValueTypeRef.Path,
            Arity = Arity.ExactlyOne,
            Repeatable = true,
            ValueName = "DIR",
            DefaultValue = "bin",
            Required = true,
            Hidden = true,
            Secret = true,
            Effects = CommandEffect.FileWrite,
            Recursive = true,
            EnvironmentVariable = "ACME_OUTPUT",
            AllowedValues = ["bin", "obj"],
            ConflictsWith = ["in-place"],
            DependsOn = ["project"],
            SupportsNegation = true,
            Completion = new CompletionHint { Kind = CompletionKind.Directory },
            Since = "0.1.0",
        },

        [nameof(ArgumentDescriptor)] = () => new ArgumentDescriptor
        {
            Name = "files",
            Summary = "The files to compile",
            Description = "Globs are expanded by the shell.",
            ValueType = ValueTypeRef.Path,
            Arity = new Arity(2, 5),
            ValueName = "FILE",
            DefaultValue = "src",
            AllowedValues = ["src", "lib"],
            Completion = new CompletionHint { Kind = CompletionKind.File, FilePattern = "*.acme" },
            Since = "0.1.0",
            Secret = true,
            Effects = CommandEffect.FileRead,
        },

        [nameof(ExampleDescriptor)] = () => new ExampleDescriptor
        {
            CommandLine = "acme build -o out",
            Description = "Build into out/",
        },

        [nameof(CompletionHint)] = () => new CompletionHint
        {
            Kind = CompletionKind.Values,
            Values = ["always", "never"],
            Provider = "acme completions",
            FilePattern = "*.acme",
        },

        [nameof(WrapOptions)] = () => new WrapOptions
        {
            PreserveWhitespace = true,
            BreakBoundaries = ['/', '.'],
            PreferBoundaries = false,
            BreakLongWords = false,
        },

        [nameof(Diagnostic)] = () => new Diagnostic
        {
            Code = DiagnosticCodes.UnknownOption,
            Severity = DiagnosticSeverity.Error,
            Message = "Unknown option '--forse'.",
            Target = "forse",
            TokenIndex = 2,
            Suggestions = ["force"],
            Remedy = "Use --force.",
            NextCommand = new NextCommand { Command = "build", Arguments = ["--force"] },
            Details = ParseJson("""{"option":"--forse"}"""),
        },

        [nameof(NextCommand)] = () => new NextCommand
        {
            Command = "build",
            CommandId = new CommandId("acme.build"),
            Arguments = ["--force"],
            Title = "Build again",
            Reason = "The previous attempt used an unknown option.",
        },

        [nameof(CommandResult)] = () => new CommandResult
        {
            ExitCode = 2,
            Data = new System.Text.Json.Nodes.JsonObject { ["built"] = true },
            NextCommands = [new NextCommand { Command = "build" }],
            Diagnostics = [Diagnostic.Error(DiagnosticCodes.InvalidValue, "Not a number.")],
        },

        [nameof(DescriptorValidationResult)] = () => new DescriptorValidationResult
        {
            Diagnostics = [Diagnostic.Error(DiagnosticCodes.InvalidDescriptor, "Bad descriptor.")],
        },

        [nameof(CommandContribution)] = () => new CommandContribution
        {
            Descriptor = new CommandDescriptor { Id = new CommandId("acme.build.wasm"), Name = "wasm" },
            SourceId = "acme.plugin",
            ParentPath = ["build"],
            Priority = 10,
            InvocationTarget = "stdio://acme-plugin",
            Replace = true,
        },

        [nameof(CompletionItem)] = () => new CompletionItem
        {
            Value = "--output",
            Summary = "Write generated files to DIR",
            Kind = CompletionItemKind.Option,
        },

        [nameof(CompletionValue)] = () => new CompletionValue
        {
            Name = "category",
            IsOption = true,
            Values = ["performance"],
            Negated = true,
        },

        [nameof(CompletionContext)] = () => new CompletionContext
        {
            Word = "ma",
            Provider = "branches",
            CommandPath = ["repo", "checkout"],
            OptionName = "branch",
            ArgumentName = "revision",
            Values = [new CompletionValue { Name = "category", IsOption = true, Values = ["performance"] }],
        },

        [nameof(ValueConversionContext)] = () => new ValueConversionContext
        {
            Target = "colour",
            ValueType = ValueTypeRef.String,
            AllowedValues = ["always", "never"],
        },
    };

    public static TheoryData<string> ModelRecords
        => new(Populators.Keys.Order(StringComparer.Ordinal).ToArray());

    [Fact]
    public void EveryModelRecordIsCovered()
    {
        // Without this, adding a record with a hand-written Equals would leave it unguarded, and
        // the omission would look exactly like a type that was deliberately left out.
        var uncovered = typeof(CommandDescriptor).Assembly
            .GetExportedTypes()
            .Where(IsReferenceRecord)
            .Select(type => type.Name)
            .Where(name => !Populators.ContainsKey(name))
            .Order(StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(uncovered);
    }

    [Theory]
    [MemberData(nameof(ModelRecords))]
    public void IndependentlyBuiltInstancesAreEqual(string typeName)
    {
        var left = Populators[typeName]();
        var right = Populators[typeName]();

        // Two separately built instances share no collection references, so this fails outright
        // if a collection is compared the way ImmutableArray<T> compares by default.
        Assert.NotSame(left, right);
        Assert.Equal(left, right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
    }

    [Theory]
    [MemberData(nameof(ModelRecords))]
    public void EveryMemberTakesPartInEquality(string typeName)
    {
        var original = Populators[typeName]();
        var members = Writable(original.GetType());

        Assert.NotEmpty(members);

        foreach (var member in members)
        {
            var mutated = Populators[typeName]();

            // An init accessor is an ordinary setter in IL, so reflection can reach it. That is
            // what makes this possible without a Clone or a with-expression per member.
            member.SetValue(mutated, Mutate(member.PropertyType, member.GetValue(original)));

            Assert.False(
                original.Equals(mutated),
                $"{typeName}.{member.Name} does not affect equality. Either it is missing from " +
                "Equals and GetHashCode, or its setter normalized the change away.");
        }
    }

    [Theory]
    [MemberData(nameof(ModelRecords))]
    public void EqualityRejectsNullAndForeignTypes(string typeName)
    {
        var instance = Populators[typeName]();

        Assert.False(instance.Equals(null));
        Assert.False(instance.Equals("not a descriptor"));
        Assert.True(instance.Equals(instance));
    }

    [Fact]
    public void CollectionMembersAreComparedByContentNotByReference()
    {
        // The reason equality is hand-written at all. ImmutableArray<T> and ImmutableDictionary<,>
        // compare by their underlying storage, so the generated Equals would call these unequal.
        var left = new CommandDescriptor
        {
            Id = new CommandId("acme.build"),
            Name = "build",
            Aliases = ["b", "compile"],
            Options = [new OptionDescriptor { Name = "force", Aliases = ["overwrite"] }],
            Metadata = ImmutableDictionary<string, string>.Empty.Add("category", "development"),
        };

        var right = new CommandDescriptor
        {
            Id = new CommandId("acme.build"),
            Name = "build",
            Aliases = [.. new[] { "b", "compile" }.ToList()],
            Options = [new OptionDescriptor { Name = "force", Aliases = [.. new[] { "overwrite" }.ToList()] }],
            Metadata = ImmutableDictionary.CreateRange(new[] { KeyValuePair.Create("category", "development") }),
        };

        Assert.Equal(left, right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
    }

    [Fact]
    public void OrderWithinACollectionMatters()
    {
        // Order is part of a declaration, not an implementation detail: it decides which operand
        // a token binds to and the order help lists things in.
        var command = new CommandDescriptor { Id = new CommandId("acme.build"), Name = "build" };

        Assert.NotEqual(
            command with { Aliases = ["b", "compile"] },
            command with { Aliases = ["compile", "b"] });
    }

    [Fact]
    public void MetadataOrderDoesNotMatter()
    {
        // The counterpart to the test above: a dictionary has no order to be part of, and a
        // descriptor that survived a round trip may well have its keys back in another order.
        var command = new CommandDescriptor { Id = new CommandId("acme.build"), Name = "build" };
        var pairs = new[] { KeyValuePair.Create("a", "1"), KeyValuePair.Create("b", "2") };

        var left = command with { Metadata = ImmutableDictionary.CreateRange(pairs) };
        var right = command with { Metadata = ImmutableDictionary.CreateRange<string, string>(pairs.AsEnumerable().Reverse()) };

        Assert.Equal(left, right);
        Assert.Equal(left.GetHashCode(), right.GetHashCode());
    }

    [Fact]
    public void UnsetAndEmptyCollectionsAreTheSameThing()
    {
        // Normalization is what lets a descriptor built in code equal one deserialized from JSON
        // that simply omitted the member.
        var stated = new CommandDescriptor
        {
            Id = new CommandId("acme.build"),
            Name = "build",
            Aliases = [],
            Options = [],
            Metadata = ImmutableDictionary<string, string>.Empty,
        };

        Assert.Equal(new CommandDescriptor { Id = new CommandId("acme.build"), Name = "build" }, stated);
    }

    [Fact]
    public void DefaultCollectionsAreNormalizedRatherThanKept()
    {
        // A default ImmutableArray throws on nearly every member, so a descriptor must never
        // hand one out — including when a caller explicitly assigns one.
        var descriptor = new CommandDescriptor
        {
            Id = new CommandId("acme.build"),
            Name = "build",
            Aliases = default,
            Options = default,
            Arguments = default,
            Subcommands = default,
            Examples = default,
            Metadata = null!,
        };

        Assert.False(descriptor.Aliases.IsDefault);
        Assert.False(descriptor.Options.IsDefault);
        Assert.False(descriptor.Arguments.IsDefault);
        Assert.False(descriptor.Subcommands.IsDefault);
        Assert.False(descriptor.Examples.IsDefault);
        Assert.NotNull(descriptor.Metadata);
        Assert.Equal(new CommandDescriptor { Id = new CommandId("acme.build"), Name = "build" }, descriptor);
    }

    private static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static bool IsReferenceRecord(Type type)
        => type is { IsClass: true, IsAbstract: false }
            && type.GetMethod("<Clone>$", BindingFlags.Instance | BindingFlags.Public) is not null;

    private static PropertyInfo[] Writable(Type type)
        => [.. type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(property => property is { CanWrite: true, CanRead: true })
            .Where(property => property.GetIndexParameters().Length == 0)];

    /// <summary>
    /// Produces a value that differs from <paramref name="current"/>, whatever its type.
    /// </summary>
    /// <remarks>
    /// An unrecognized type throws rather than returning something arbitrary: a member the
    /// mutator cannot change is a member this file cannot vouch for, and saying so is the point.
    /// </remarks>
    private static object Mutate(Type type, object? current)
    {
        if (type == typeof(string))
        {
            return current is string text ? text + "-changed" : "changed";
        }

        if (type == typeof(bool))
        {
            return !(bool)current!;
        }

        if (type == typeof(int))
        {
            return (int)current! + 1;
        }

        if (type == typeof(int?))
        {
            return ((int?)current ?? 0) + 1;
        }

        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return Mutate(underlying, current);
        }

        if (type == typeof(char))
        {
            return (char)current! == 'z' ? 'q' : 'z';
        }

        if (type == typeof(char?))
        {
            return (char?)current == 'z' ? 'q' : 'z';
        }

        if (type.IsEnum)
        {
            foreach (var candidate in Enum.GetValues(type))
            {
                if (!candidate.Equals(current))
                {
                    return candidate;
                }
            }

            throw new NotSupportedException($"Enum {type.Name} has only one value, so it cannot be mutated.");
        }

        if (type == typeof(CommandId))
        {
            var id = (CommandId)current!;
            return id.IsEmpty ? new CommandId("changed") : new CommandId(id.Value + "x");
        }

        if (type == typeof(ValueTypeRef))
        {
            return new ValueTypeRef(((ValueTypeRef)current!).Name + "x");
        }

        if (type == typeof(Arity))
        {
            var arity = (Arity)current!;
            var minimum = arity.MinValues + 1;

            return new Arity(minimum, arity.IsUnbounded ? Arity.Unbounded : Math.Max(arity.MaxValues + 1, minimum));
        }

        if (type == typeof(CompletionHint))
        {
            return current is CompletionHint hint
                ? hint with { Provider = (hint.Provider ?? string.Empty) + "x" }
                : new CompletionHint { Kind = CompletionKind.File };
        }

        if (type == typeof(CommandDescriptor))
        {
            return ((CommandDescriptor)current!) with { Name = "changed" };
        }

        if (type == typeof(NextCommand))
        {
            return ((NextCommand)current!) with { Command = "changed" };
        }

        if (type == typeof(JsonElement))
        {
            return ParseJson("""{"changed":true}""");
        }

        if (type == typeof(System.Text.Json.Nodes.JsonNode))
        {
            return new System.Text.Json.Nodes.JsonObject { ["changed"] = true };
        }

        if (type == typeof(ImmutableDictionary<string, string>))
        {
            return ((ImmutableDictionary<string, string>)current!).SetItem("added", "value");
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>))
        {
            var elementType = type.GetGenericArguments()[0];
            var add = type.GetMethod("Add", [elementType])
                ?? throw new NotSupportedException($"No Add(T) found on {type.Name}.");

            return add.Invoke(current, [Element(elementType)])!;
        }

        throw new NotSupportedException(
            $"Mutate does not know how to change a {type.Name}. Teach it, so the member it belongs to is covered.");
    }

    private static object Element(Type type)
    {
        if (type == typeof(string))
        {
            return "added";
        }

        if (type == typeof(char))
        {
            return 'x';
        }

        if (type == typeof(OptionDescriptor))
        {
            return new OptionDescriptor { Name = "added" };
        }

        if (type == typeof(ArgumentDescriptor))
        {
            return new ArgumentDescriptor { Name = "added" };
        }

        if (type == typeof(CommandDescriptor))
        {
            return new CommandDescriptor { Id = new CommandId("acme.added"), Name = "added" };
        }

        if (type == typeof(ExampleDescriptor))
        {
            return new ExampleDescriptor { CommandLine = "acme added" };
        }

        if (type == typeof(Diagnostic))
        {
            return Diagnostic.Error(DiagnosticCodes.InvalidDescriptor, "Added.");
        }

        if (type == typeof(CompletionValue))
        {
            return new CompletionValue { Name = "added" };
        }

        if (type == typeof(NextCommand))
        {
            return new NextCommand { Command = "added" };
        }

        throw new NotSupportedException(
            $"No sample element for {type.Name}. Add one, so the collection member it belongs to is covered.");
    }
}
