using System.Collections.Generic;
using Microsoft.CodeAnalysis;

namespace Respect.CommandLine.Typed.Generators;

internal enum BindingKind
{
    Option,
    Flag,
    Argument,
    Passthrough,
}

internal enum CollectionKind
{
    None,
    Array,
    List,
    ReadOnlyList,
    ImmutableArray,
}

internal enum ValueKind
{
    BuiltIn,
    Enum,
    CustomConverter,
    Passthrough,
}

internal sealed class CompletionModel
{
    public int Kind;

    public List<string> Values = new();

    public string? FilePattern;

    public string? ProviderLiteral;

    public string? ProviderFieldName;
}

internal sealed class EnumTokenModel
{
    public EnumTokenModel(string token, string memberExpression)
    {
        Token = token;
        MemberExpression = memberExpression;
    }

    public string Token { get; }

    public string MemberExpression { get; }
}

internal sealed class EnumModel
{
    public EnumModel(string enumTypeFq, string methodName)
    {
        EnumTypeFq = enumTypeFq;
        MethodName = methodName;
    }

    public string EnumTypeFq { get; }

    public string MethodName { get; }

    public List<EnumTokenModel> Tokens = new();
}

internal sealed class ConverterModel
{
    public ConverterModel(string typeFq, string fieldName)
    {
        TypeFq = typeFq;
        FieldName = fieldName;
    }

    public string TypeFq { get; }

    public string FieldName { get; }
}

internal sealed class ProviderModel
{
    public ProviderModel(string typeFq, string fieldName)
    {
        TypeFq = typeFq;
        FieldName = fieldName;
    }

    public string TypeFq { get; }

    public string FieldName { get; }
}

internal sealed class BindingModel
{
    public BindingKind Kind;

    public string PropertyName = string.Empty;

    public string? DescriptorName;

    public string TargetTypeFq = string.Empty;

    public bool TargetIsReference;

    public bool TargetIsNullableValue;

    public bool TargetIsNullableReference;

    public string? ExpectedTypeDisplay;

    public bool IsCollection;

    public CollectionKind CollectionKind;

    public string ElementTypeFq = string.Empty;

    public bool ElementIsReference;

    public bool ElementIsNullableValue;

    public bool ElementIsNullableReference;

    public ValueKind ValueKind;

    public string RawTypeFq = string.Empty;

    public string DescriptorValueType = string.Empty;

    public bool DescriptorValueTypeIsConverterExpression;

    public string? ConverterFieldName;

    public EnumModel? Enum;

    // Descriptor fields.
    public char? Short;

    public List<string> Aliases = new();

    public List<string> AllowedValues = new();

    public List<string> ConflictsWith = new();

    public List<string> DependsOn = new();

    public string? Summary;

    public string? Description;

    public string? ValueName;

    public string? DefaultValue;

    public string? EnvironmentVariable;

    public string? Since;

    public bool Required;

    public bool Hidden;

    public bool Recursive;

    public bool Negatable;

    public bool Secret;

    public int Effects;

    public bool Repeatable;

    public int ArityMin;

    public int ArityMax;

    public CompletionModel? Completion;

    public bool IsCtorBound;

    public int BindingIndex;
}

internal sealed class CtorParamModel
{
    public string Name = string.Empty;

    public string TypeFq = string.Empty;

    public bool TypeIsReference;

    public bool IsOptional;

    public int BindingIndex = -1;
}

internal sealed class TypeScopeModel
{
    public string Accessibility = string.Empty;

    public string Modifiers = string.Empty;

    public string Keyword = string.Empty;

    public string Name = string.Empty;
}

internal sealed class CommandModel
{
    public string HintName = string.Empty;

    public string? Namespace;

    public List<TypeScopeModel> Scopes = new();

    public bool AddInterface;

    public string TargetTypeFq = string.Empty;

    public Location? TargetLocation;

    public string? HandlerTypeFq;

    public string CommandId = string.Empty;

    public string CommandName = string.Empty;

    public List<string> CommandAliases = new();

    public string? Summary;

    public string? Description;

    public string? Since;

    public string? Group;

    public int Order;

    public string? PayloadType;

    public string? OutputSchema;

    public bool AllowUnmatchedTokens;

    public bool Hidden;

    public string? Deprecated;

    public bool ReadOnly;

    public int Effects;

    public List<ExampleModel> Examples = new();

    public List<BindingModel> Bindings = new();

    public List<ConverterModel> Converters = new();

    public List<ProviderModel> Providers = new();

    public List<EnumModel> Enums = new();

    public bool UsePrimaryConstructor;

    public List<CtorParamModel> CtorParameters = new();

    public List<Diagnostic> Diagnostics = new();

    public bool CanGenerate = true;
}

internal sealed class ExampleModel
{
    public ExampleModel(string commandLine, string? description)
    {
        CommandLine = commandLine;
        Description = description;
    }

    public string CommandLine { get; }

    public string? Description { get; }
}
