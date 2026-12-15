using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Respect.CommandLine.Typed.Generators;

internal static partial class CommandModelBuilder
{
    private static BindingModel? BuildBinding(
        CommandModel model,
        INamedTypeSymbol commandSymbol,
        Compilation compilation,
        IPropertySymbol property,
        AttributeData bindingAttribute,
        ImmutableArray<AttributeData> propertyAttributes,
        ImmutableArray<AttributeData> parameterAttributes,
        Location location)
    {
        var kind = BindingKindOf(bindingAttribute);

        if (kind is null)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidAttributeUse, location, $"property '{property.Name}' has an unknown binding attribute");
            return null;
        }

        if (kind == BindingKind.Passthrough)
        {
            return BuildPassthrough(model, property, propertyAttributes, parameterAttributes, location);
        }

        var explicitName = ReadDeclaredName(bindingAttribute);
        var descriptorName = explicitName ?? ToKebabCase(property.Name);

        if (string.IsNullOrEmpty(descriptorName) || !IsValidName(descriptorName))
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidCommandShape,
                location,
                $"property '{property.Name}' produces an invalid descriptor name '{descriptorName}'");
            return null;
        }

        var shape = AnalyzeShape(property.Type);

        if (shape.Error is not null)
        {
            AddDiagnostic(model, GeneratorDiagnostics.UnsupportedProperty, location, $"property '{property.Name}': {shape.Error}");
            return null;
        }

        var binding = new BindingModel
        {
            Kind = kind.Value,
            PropertyName = property.Name,
            DescriptorName = descriptorName,
            IsCollection = shape.IsCollection,
            CollectionKind = shape.CollectionKind,
            TargetTypeFq = shape.TargetTypeFq,
            TargetIsReference = shape.TargetIsReference,
            TargetIsNullableValue = shape.TargetIsNullableValue,
            TargetIsNullableReference = shape.TargetIsNullableReference,
            ElementTypeFq = shape.ElementTypeFq,
            ElementIsReference = shape.ElementIsReference,
            ElementIsNullableValue = shape.ElementIsNullableValue,
            ElementIsNullableReference = shape.ElementIsNullableReference,
        };

        var valueTypeSymbol = shape.IsCollection ? shape.ElementUnderlyingType! : shape.ValueUnderlyingType!;

        binding.ExpectedTypeDisplay = valueTypeSymbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

        ReadOptionLikeFields(bindingAttribute, kind.Value, binding, location, model, property.Name);

        if (kind == BindingKind.Flag)
        {
            if (shape.IsCollection)
            {
                AddDiagnostic(model, GeneratorDiagnostics.UnsupportedProperty, location, $"flag property '{property.Name}' must not be a collection");
                return null;
            }

            if (!IsSpecialType(valueTypeSymbol, SpecialType.System_Boolean))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    location,
                    $"flag property '{property.Name}' must be bool or bool?");
                return null;
            }

            var flagConverters = FindTypeCandidates(bindingAttribute, "ValueConverter", propertyAttributes, parameterAttributes, "ValueConverterAttribute");

            if (flagConverters.Count > 0)
            {
                AddDiagnostic(model, GeneratorDiagnostics.InvalidConverter, location, $"flag property '{property.Name}' cannot declare a value converter");
                return null;
            }

            var explicitValueType = GetNamedString(bindingAttribute, "ValueType");

            if (explicitValueType is not null && !string.Equals(explicitValueType, KnownNames.Boolean, StringComparison.Ordinal))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    location,
                    $"flag property '{property.Name}' must use the 'bool' value type");
                return null;
            }

            binding.ValueKind = ValueKind.BuiltIn;
            binding.DescriptorValueType = KnownNames.Boolean;
            binding.RawTypeFq = FullyQualifiedForPattern(valueTypeSymbol);
            binding.ArityMin = 0;
            binding.ArityMax = 0;
            binding.Required = GetNamedBool(bindingAttribute, "Required", false);
            binding.Repeatable = false;
            binding.Negatable = GetNamedBool(bindingAttribute, "Negatable", false);
            binding.Recursive = GetNamedBool(bindingAttribute, "Recursive", false);
            binding.Hidden = GetNamedBool(bindingAttribute, "Hidden", false);
            binding.Secret = GetNamedBool(bindingAttribute, "Secret", false);
            binding.Effects = GetNamedInt(bindingAttribute, "Effects", 0);
            binding.DefaultValue = GetNamedString(bindingAttribute, "Default");

            if (!ResolveCompletion(model, commandSymbol, compilation, bindingAttribute, propertyAttributes, parameterAttributes, binding, location))
            {
                return null;
            }

            return binding;
        }

        // Option and argument value mapping.
        var converterCandidates = FindTypeCandidates(bindingAttribute, "ValueConverter", propertyAttributes, parameterAttributes, "ValueConverterAttribute");
        var converterSymbol = ResolveSingleTypeCandidate(
            model,
            converterCandidates,
            GeneratorDiagnostics.InvalidConverter,
            location,
            $"property '{property.Name}' declares more than one distinct value converter type");

        if (model.Diagnostics.Count > 0 && converterCandidates.Count > 1 && converterSymbol is null)
        {
            return null;
        }

        if (converterSymbol is not null)
        {
            if (!ValidateConverterType(model, commandSymbol, compilation, converterSymbol, out var converterTypeFq))
            {
                return null;
            }

            binding.ValueKind = ValueKind.CustomConverter;
            binding.ConverterFieldName = AddOrGetConverter(model, converterTypeFq);
            binding.DescriptorValueTypeIsConverterExpression = true;
            binding.RawTypeFq = FullyQualifiedForPattern(valueTypeSymbol);

            if (shape.IsCollection && shape.ElementIsNullableValue)
            {
                binding.RawTypeFq = FullyQualifiedForPattern(shape.ElementUnderlyingType!);
            }
        }
        else if (valueTypeSymbol.TypeKind == TypeKind.Enum)
        {
            if (!BuildEnumBinding(
                    model,
                    commandSymbol,
                    compilation,
                    property,
                    valueTypeSymbol,
                    bindingAttribute,
                    binding,
                    location))
            {
                return null;
            }
        }
        else
        {
            var explicitValueType = GetNamedString(bindingAttribute, "ValueType");

            if (explicitValueType is not null)
            {
                if (string.IsNullOrWhiteSpace(explicitValueType))
                {
                    AddDiagnostic(model, GeneratorDiagnostics.UnsupportedProperty, location, $"property '{property.Name}' declares an empty ValueType");
                    return null;
                }

                if (TryGetExpectedBuiltInType(compilation, explicitValueType, out var expectedType))
                {
                    if (!SymbolEqualityComparer.Default.Equals(valueTypeSymbol, expectedType))
                    {
                        AddDiagnostic(
                            model,
                            GeneratorDiagnostics.UnsupportedProperty,
                            location,
                            $"property '{property.Name}' has CLR type '{binding.ExpectedTypeDisplay}', which does not match value type '{explicitValueType}'");
                        return null;
                    }

                    binding.ValueKind = ValueKind.BuiltIn;
                    binding.DescriptorValueType = explicitValueType;
                    binding.RawTypeFq = FullyQualifiedForPattern(valueTypeSymbol);
                }
                else
                {
                    // An explicit unknown type name is intended for a converter registered by the
                    // host; the generated binder checks the property's CLR type directly.
                    binding.ValueKind = ValueKind.BuiltIn;
                    binding.DescriptorValueType = explicitValueType;
                    binding.RawTypeFq = FullyQualifiedForPattern(valueTypeSymbol);
                }
            }
            else if (TryGetBuiltInTypeName(valueTypeSymbol, out var builtInName))
            {
                binding.ValueKind = ValueKind.BuiltIn;
                binding.DescriptorValueType = builtInName;
                binding.RawTypeFq = FullyQualifiedForPattern(valueTypeSymbol);
            }
            else
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    location,
                    $"property '{property.Name}' has unsupported type '{binding.ExpectedTypeDisplay}'; use a built-in type, an enum, or [ValueConverter]");
                return null;
            }
        }

        if (kind == BindingKind.Option)
        {
            binding.ArityMin = 1;
            binding.ArityMax = 1;
            binding.Repeatable = shape.IsCollection;
            binding.Required = GetNamedBool(bindingAttribute, "Required", false);
            binding.Hidden = GetNamedBool(bindingAttribute, "Hidden", false);
            binding.Recursive = GetNamedBool(bindingAttribute, "Recursive", false);
            binding.Negatable = GetNamedBool(bindingAttribute, "Negatable", false);
            binding.Secret = GetNamedBool(bindingAttribute, "Secret", false);
            binding.Effects = GetNamedInt(bindingAttribute, "Effects", 0);
            binding.DefaultValue = GetNamedString(bindingAttribute, "Default");
            binding.EnvironmentVariable = GetNamedString(bindingAttribute, "EnvironmentVariable");
        }
        else if (kind == BindingKind.Argument)
        {
            var required = GetNamedBool(bindingAttribute, "Required", true);
            var variadicFlag = GetNamedBool(bindingAttribute, "Variadic", false);
            var maxValues = GetNamedInt(bindingAttribute, "MaxValues", 0);

            if (maxValues < 0)
            {
                AddDiagnostic(model, GeneratorDiagnostics.UnsupportedProperty, location, $"argument property '{property.Name}' has a negative MaxValues");
                return null;
            }

            if (shape.IsCollection)
            {
                var min = required ? 1 : 0;
                var max = maxValues == 0 ? int.MaxValue : maxValues;

                if (max < min)
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.UnsupportedProperty,
                        location,
                        $"argument property '{property.Name}' has MaxValues {max} below its minimum {min}");
                    return null;
                }

                binding.ArityMin = min;
                binding.ArityMax = max;
            }
            else
            {
                if (variadicFlag)
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.UnsupportedProperty,
                        location,
                        $"argument property '{property.Name}' declares Variadic but is not a collection");
                    return null;
                }

                if (maxValues != 0)
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.UnsupportedProperty,
                        location,
                        $"argument property '{property.Name}' declares MaxValues but is not a collection");
                    return null;
                }

                binding.ArityMin = required ? 1 : 0;
                binding.ArityMax = 1;
            }

            binding.Required = required;
            binding.Secret = GetNamedBool(bindingAttribute, "Secret", false);
            binding.Effects = GetNamedInt(bindingAttribute, "Effects", 0);
            binding.DefaultValue = GetNamedString(bindingAttribute, "Default");
        }

        if (!ResolveCompletion(model, commandSymbol, compilation, bindingAttribute, propertyAttributes, parameterAttributes, binding, location))
        {
            return null;
        }

        return binding;
    }

    private static BindingModel? BuildPassthrough(
        CommandModel model,
        IPropertySymbol property,
        ImmutableArray<AttributeData> propertyAttributes,
        ImmutableArray<AttributeData> parameterAttributes,
        Location location)
    {
        if (HasModifierAttribute(propertyAttributes) || HasModifierAttribute(parameterAttributes))
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidPassthrough,
                location,
                $"passthrough property '{property.Name}' cannot combine with completion or converter attributes");
            return null;
        }

        var type = property.Type;
        CollectionKind collectionKind;

        if (type is IArrayTypeSymbol array)
        {
            if (array.Rank != 1 || !IsSpecialType(array.ElementType, SpecialType.System_String))
            {
                AddDiagnostic(model, GeneratorDiagnostics.InvalidPassthrough, location, $"passthrough property '{property.Name}' must be string[], IReadOnlyList<string>, or ImmutableArray<string>");
                return null;
            }

            collectionKind = CollectionKind.Array;
        }
        else if (IsNamedType(type, "System.Collections.Generic", "IReadOnlyList", 1)
            && IsSpecialType(((INamedTypeSymbol)type).TypeArguments[0], SpecialType.System_String))
        {
            collectionKind = CollectionKind.ReadOnlyList;
        }
        else if (IsNamedType(type, "System.Collections.Immutable", "ImmutableArray", 1)
            && IsSpecialType(((INamedTypeSymbol)type).TypeArguments[0], SpecialType.System_String))
        {
            collectionKind = CollectionKind.ImmutableArray;
        }
        else
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidPassthrough, location, $"passthrough property '{property.Name}' must be string[], IReadOnlyList<string>, or ImmutableArray<string>");
            return null;
        }

        return new BindingModel
        {
            Kind = BindingKind.Passthrough,
            PropertyName = property.Name,
            IsCollection = true,
            CollectionKind = collectionKind,
            TargetTypeFq = FullyQualified(type),
            TargetIsReference = true,
            ElementTypeFq = FullyQualified(type),
            ElementIsReference = false,
            ValueKind = ValueKind.Passthrough,
            RawTypeFq = FullyQualified(type),
        };
    }

    private static bool BuildEnumBinding(
        CommandModel model,
        INamedTypeSymbol commandSymbol,
        Compilation compilation,
        IPropertySymbol property,
        ITypeSymbol enumValueType,
        AttributeData bindingAttribute,
        BindingModel binding,
        Location location)
    {
        if (enumValueType is not INamedTypeSymbol enumType)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidEnum, location, $"property '{property.Name}' uses an invalid enum type");
            return false;
        }

        if (enumType.GetAttributes().Any(static attribute => IsSystemAttribute(attribute, "System", "FlagsAttribute")))
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidEnum,
                location,
                $"enum '{enumType.ToDisplayString()}' is marked [Flags]; flags enums cannot be mapped to a single CLI token");
            return false;
        }

        if (!compilation.IsSymbolAccessibleWithin(enumType, commandSymbol))
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidEnum, location, $"enum '{enumType.ToDisplayString()}' is not accessible from the command type");
            return false;
        }

        var explicitValueType = GetNamedString(bindingAttribute, "ValueType");

        if (explicitValueType is not null && !string.Equals(explicitValueType, KnownNames.String, StringComparison.Ordinal))
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidEnum,
                location,
                $"enum property '{property.Name}' must use the 'string' descriptor value type");
            return false;
        }

        var allowedValues = GetNamedStringArray(bindingAttribute, "AllowedValues", out var allowedHadNull);

        if (allowedHadNull)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidEnum, location, $"enum property '{property.Name}' has a null AllowedValues entry");
            return false;
        }

        if (allowedValues.Count > 0)
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidEnum,
                location,
                $"enum property '{property.Name}' derives AllowedValues from its members and cannot also declare AllowedValues");
            return false;
        }

        var enumTypeFq = FullyQualified(enumType);
        var enumModel = model.Enums.FirstOrDefault(item => string.Equals(item.EnumTypeFq, enumTypeFq, StringComparison.Ordinal));

        if (enumModel is null)
        {
            enumModel = new EnumModel(enumTypeFq, $"__RespectTypedTryParseEnum{model.Enums.Count}");
            model.Enums.Add(enumModel);

            var seenTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var members = enumType.GetMembers().OfType<IFieldSymbol>().Where(static field => field.HasConstantValue).ToList();

            if (members.Count == 0)
            {
                AddDiagnostic(model, GeneratorDiagnostics.InvalidEnum, location, $"enum '{enumType.ToDisplayString()}' has no members");
                return false;
            }

            foreach (var member in members)
            {
                string? token = DefaultEnumToken(member);
                var valueAttribute = member.GetAttributes().FirstOrDefault(static attribute => IsAttribute(attribute, "ValueAttribute"));

                if (valueAttribute is not null)
                {
                    token = valueAttribute.ConstructorArguments.Length > 0
                        ? AsString(valueAttribute.ConstructorArguments[0])
                        : null;

                    if (string.IsNullOrWhiteSpace(token))
                    {
                        AddDiagnostic(
                            model,
                            GeneratorDiagnostics.InvalidEnum,
                            location,
                            $"enum member '{enumType.ToDisplayString()}.{member.Name}' has an empty [Value] token");
                        return false;
                    }
                }

                var tokenText = token!;

                if (!seenTokens.Add(tokenText))
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.InvalidEnum,
                        location,
                        $"enum '{enumType.ToDisplayString()}' has more than one member using token '{tokenText}'");
                    return false;
                }

                enumModel.Tokens.Add(new EnumTokenModel(tokenText, enumTypeFq + "." + EscapeIdentifier(member.Name)));
            }
        }

        binding.ValueKind = ValueKind.Enum;
        binding.Enum = enumModel;
        binding.DescriptorValueType = KnownNames.String;
        binding.RawTypeFq = FullyQualifiedForPattern(compilation.GetSpecialType(SpecialType.System_String));

        foreach (var token in enumModel.Tokens)
        {
            binding.AllowedValues.Add(token.Token);
        }

        return true;
    }

    private static string DefaultEnumToken(IFieldSymbol member)
        => ToKebabCase(member.Name);

    private static void ReadOptionLikeFields(
        AttributeData attribute,
        BindingKind kind,
        BindingModel binding,
        Location location,
        CommandModel model,
        string propertyName)
    {
        binding.Summary = GetNamedString(attribute, "Summary");
        binding.Description = GetNamedString(attribute, "Description");
        binding.ValueName = GetNamedString(attribute, "ValueName");
        binding.DefaultValue = GetNamedString(attribute, "Default");
        binding.Since = GetNamedString(attribute, "Since");
        binding.EnvironmentVariable = kind == BindingKind.Argument ? null : GetNamedString(attribute, "EnvironmentVariable");
        binding.Secret = GetNamedBool(attribute, "Secret", false);
        binding.Effects = GetNamedInt(attribute, "Effects", 0);

        if (kind == BindingKind.Option || kind == BindingKind.Flag)
        {
            var shortValue = GetNamedChar(attribute, "Short", '\0');

            if (shortValue != '\0')
            {
                if (!IsValidShortName(shortValue))
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.InvalidCommandShape,
                        location,
                        $"option property '{propertyName}' has invalid short name '{shortValue}'");
                }
                else
                {
                    binding.Short = shortValue;
                }
            }
        }

        var aliases = GetNamedStringArray(attribute, "Aliases", out var aliasHadNull);
        if (aliasHadNull)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, location, $"property '{propertyName}' has a null Aliases entry");
        }
        else
        {
            foreach (var alias in aliases)
            {
                if (!IsValidName(alias))
                {
                    AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, location, $"property '{propertyName}' has invalid alias '{alias}'");
                }
                else
                {
                    binding.Aliases.Add(alias);
                }
            }
        }

        var allowedValues = GetNamedStringArray(attribute, "AllowedValues", out var allowedHadNull);
        if (allowedHadNull)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, location, $"property '{propertyName}' has a null AllowedValues entry");
        }
        else
        {
            foreach (var value in allowedValues)
            {
                binding.AllowedValues.Add(value);
            }
        }

        var conflicts = GetNamedStringArray(attribute, "ConflictsWith", out var conflictHadNull);
        if (conflictHadNull)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, location, $"property '{propertyName}' has a null ConflictsWith entry");
        }
        else
        {
            foreach (var value in conflicts)
            {
                if (!IsValidName(value))
                {
                    AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, location, $"property '{propertyName}' has invalid ConflictsWith entry '{value}'");
                }
                else
                {
                    binding.ConflictsWith.Add(value);
                }
            }
        }

        var depends = GetNamedStringArray(attribute, "DependsOn", out var dependsHadNull);
        if (dependsHadNull)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, location, $"property '{propertyName}' has a null DependsOn entry");
        }
        else
        {
            foreach (var value in depends)
            {
                if (!IsValidName(value))
                {
                    AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, location, $"property '{propertyName}' has invalid DependsOn entry '{value}'");
                }
                else
                {
                    binding.DependsOn.Add(value);
                }
            }
        }
    }

    private static bool ResolveCompletion(
        CommandModel model,
        INamedTypeSymbol commandSymbol,
        Compilation compilation,
        AttributeData bindingAttribute,
        ImmutableArray<AttributeData> propertyAttributes,
        ImmutableArray<AttributeData> parameterAttributes,
        BindingModel binding,
        Location location)
    {
        var completionAttribute = FindAttribute(propertyAttributes, "CompletionAttribute")
            ?? FindAttribute(parameterAttributes, "CompletionAttribute");
        var completionKindFromBinding = GetNamedInt(bindingAttribute, "Completion", 0);
        var bindingHasCompletion = TryGetNamed(bindingAttribute, "Completion", out _);

        var kind = 0;

        if (completionAttribute is not null)
        {
            if (completionAttribute.ConstructorArguments.Length == 0)
            {
                AddDiagnostic(model, GeneratorDiagnostics.InvalidCompletion, location, "completion attribute has no completion kind");
                return false;
            }

            kind = ToInt32(completionAttribute.ConstructorArguments[0]);
        }

        if (bindingHasCompletion)
        {
            if (completionAttribute is not null && completionKindFromBinding != 0)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidCompletion,
                    location,
                    $"property '{binding.PropertyName}' declares completion both in the binding attribute and with [Completion]");
                return false;
            }

            if (completionAttribute is null)
            {
                kind = completionKindFromBinding;
            }
        }

        if (kind < 0 || kind > (int)CompletionKindValue.Custom)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCompletion, location, $"property '{binding.PropertyName}' has an unknown completion kind");
            return false;
        }

        var providerCandidates = FindTypeCandidates(bindingAttribute, "CompletionProvider", propertyAttributes, parameterAttributes, "CompletionProviderAttribute");
        var providerType = ResolveSingleTypeCandidate(
            model,
            providerCandidates,
            GeneratorDiagnostics.InvalidCompletion,
            location,
            $"property '{binding.PropertyName}' declares more than one distinct completion provider type");

        if (providerCandidates.Count > 1 && providerType is null)
        {
            return false;
        }

        if (providerType is not null)
        {
            if (!ValidateProviderType(model, commandSymbol, compilation, providerType, out var providerTypeFq))
            {
                return false;
            }

            if (kind != (int)CompletionKindValue.None && kind != (int)CompletionKindValue.Custom)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidCompletion,
                    location,
                    $"property '{binding.PropertyName}' combines a completion provider type with a non-custom completion kind");
                return false;
            }

            if (completionAttribute is not null)
            {
                var literalProvider = GetNamedString(completionAttribute, "Provider");

                if (!string.IsNullOrWhiteSpace(literalProvider))
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.InvalidCompletion,
                        location,
                        $"property '{binding.PropertyName}' declares both a provider type and a provider name");
                    return false;
                }
            }

            binding.Completion = new CompletionModel
            {
                Kind = (int)CompletionKindValue.Custom,
                ProviderFieldName = AddOrGetProvider(model, providerTypeFq),
            };

            return true;
        }

        if (kind == (int)CompletionKindValue.None)
        {
            return true;
        }

        var completion = new CompletionModel { Kind = kind };

        if (kind == (int)CompletionKindValue.Custom)
        {
            var providerName = completionAttribute is null ? null : GetNamedString(completionAttribute, "Provider");

            if (string.IsNullOrWhiteSpace(providerName))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidCompletion,
                    location,
                    $"property '{binding.PropertyName}' requests custom completion but names no provider");
                return false;
            }

            completion.ProviderLiteral = providerName!;
        }
        else if (kind == (int)CompletionKindValue.Values)
        {
            var completionHadNull = false;
            var values = completionAttribute is null
                ? new List<string>()
                : ReadCompletionValues(completionAttribute, out completionHadNull);

            if (completionAttribute is not null && completionHadNull)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidCompletion,
                    location,
                    $"property '{binding.PropertyName}' has a null completion value");
                return false;
            }

            if (values.Count == 0 || values.Any(static value => string.IsNullOrWhiteSpace(value)))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidCompletion,
                    location,
                    $"property '{binding.PropertyName}' requests value completion but supplies no values");
                return false;
            }

            completion.Values.AddRange(values);
        }
        else if (kind == (int)CompletionKindValue.File)
        {
            completion.FilePattern = completionAttribute is null ? null : GetNamedString(completionAttribute, "FilePattern");

            if (completion.FilePattern is { } filePattern
                && filePattern.Any(static character => char.IsControl(character) || character is '(' or ')'))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidCompletion,
                    location,
                    $"property '{binding.PropertyName}' has a completion file pattern containing a control character or parenthesis");
                return false;
            }
        }

        binding.Completion = completion;
        return true;
    }

    private static List<string> ReadCompletionValues(AttributeData attribute, out bool hadNull)
    {
        var named = GetNamedStringArray(attribute, "Values", out hadNull);

        if (named.Count > 0)
        {
            return named;
        }

        if (attribute.ConstructorArguments.Length > 1)
        {
            var values = ReadStringArray(attribute.ConstructorArguments[1], out var constructorHadNull);
            hadNull = hadNull || constructorHadNull;

            if (values.Count > 0)
            {
                return values;
            }
        }

        return named;
    }

    private static ITypeSymbol? ResolveSingleTypeCandidate(
        CommandModel model,
        List<ITypeSymbol> candidates,
        DiagnosticDescriptor descriptor,
        Location location,
        string conflictMessage)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        var first = candidates[0];

        for (var index = 1; index < candidates.Count; index++)
        {
            if (!SymbolEqualityComparer.Default.Equals(first, candidates[index]))
            {
                AddDiagnostic(model, descriptor, location, conflictMessage);
                return null;
            }
        }

        return first;
    }

    private static List<ITypeSymbol> FindTypeCandidates(
        AttributeData bindingAttribute,
        string namedProperty,
        ImmutableArray<AttributeData> propertyAttributes,
        ImmutableArray<AttributeData> parameterAttributes,
        string attributeName)
    {
        var candidates = new List<ITypeSymbol>();

        if (TryGetNamed(bindingAttribute, namedProperty, out var namedValue)
            && !namedValue.IsNull
            && namedValue.Value is ITypeSymbol namedType)
        {
            candidates.Add(namedType);
        }

        foreach (var attributes in new[] { propertyAttributes, parameterAttributes })
        {
            var attribute = FindAttribute(attributes, attributeName);

            if (attribute is not null
                && attribute.ConstructorArguments.Length > 0
                && !attribute.ConstructorArguments[0].IsNull
                && attribute.ConstructorArguments[0].Value is ITypeSymbol type)
            {
                candidates.Add(type);
            }
        }

        return candidates;
    }

    private static bool ValidateConverterType(
        CommandModel model,
        INamedTypeSymbol commandSymbol,
        Compilation compilation,
        ITypeSymbol converterSymbol,
        out string converterTypeFq)
    {
        converterTypeFq = string.Empty;

        if (converterSymbol is not INamedTypeSymbol converterType || converterType.IsUnboundGenericType)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidConverter, Location.None, $"converter type '{converterSymbol.ToDisplayString()}' must be a closed named type");
            return false;
        }

        var location = converterType.Locations.FirstOrDefault() ?? Location.None;

        if (!IsAccessibleType(converterType, commandSymbol, compilation))
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidConverter, location, $"converter type '{converterType.ToDisplayString()}' is not accessible from the command type");
            return false;
        }

        if (!ImplementsInterface(converterType, "Respect.CommandLine", "IValueConverter"))
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidConverter,
                location,
                $"converter type '{converterType.ToDisplayString()}' does not implement IValueConverter");
            return false;
        }

        if (converterType.IsAbstract || converterType.TypeKind == TypeKind.Interface || converterType.IsStatic)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidConverter, location, $"converter type '{converterType.ToDisplayString()}' must be instantiable");
            return false;
        }

        if (!HasAccessibleParameterlessConstructor(converterType, commandSymbol, compilation))
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidConverter,
                location,
                $"converter type '{converterType.ToDisplayString()}' must have an accessible parameterless constructor");
            return false;
        }

        converterTypeFq = FullyQualified(converterType);
        return true;
    }

    private static bool ValidateProviderType(
        CommandModel model,
        INamedTypeSymbol commandSymbol,
        Compilation compilation,
        ITypeSymbol providerSymbol,
        out string providerTypeFq)
    {
        providerTypeFq = string.Empty;

        if (providerSymbol is not INamedTypeSymbol providerType || providerType.IsUnboundGenericType)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCompletion, Location.None, $"completion provider type '{providerSymbol.ToDisplayString()}' must be a closed named type");
            return false;
        }

        var location = providerType.Locations.FirstOrDefault() ?? Location.None;

        if (!IsAccessibleType(providerType, commandSymbol, compilation))
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCompletion, location, $"completion provider type '{providerType.ToDisplayString()}' is not accessible from the command type");
            return false;
        }

        if (!ImplementsInterface(providerType, "Respect.CommandLine", "ICompletionProvider"))
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidCompletion,
                location,
                $"completion provider type '{providerType.ToDisplayString()}' does not implement ICompletionProvider");
            return false;
        }

        if (providerType.IsAbstract || providerType.TypeKind == TypeKind.Interface || providerType.IsStatic)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCompletion, location, $"completion provider type '{providerType.ToDisplayString()}' must be instantiable");
            return false;
        }

        if (!HasAccessibleParameterlessConstructor(providerType, commandSymbol, compilation))
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidCompletion,
                location,
                $"completion provider type '{providerType.ToDisplayString()}' must have an accessible parameterless constructor");
            return false;
        }

        providerTypeFq = FullyQualified(providerType);
        return true;
    }

    private static bool IsAccessibleType(INamedTypeSymbol type, INamedTypeSymbol within, Compilation compilation)
        => compilation.IsSymbolAccessibleWithin(type, within);

    private static bool HasAccessibleParameterlessConstructor(
        INamedTypeSymbol type,
        INamedTypeSymbol within,
        Compilation compilation)
    {
        if (type.IsValueType)
        {
            return true;
        }

        return type.InstanceConstructors.Any(
            ctor => ctor.Parameters.Length == 0 && compilation.IsSymbolAccessibleWithin(ctor, within));
    }

    private static string AddOrGetConverter(CommandModel model, string typeFq)
    {
        var existing = model.Converters.FirstOrDefault(item => string.Equals(item.TypeFq, typeFq, StringComparison.Ordinal));

        if (existing is not null)
        {
            return existing.FieldName;
        }

        var fieldName = $"__RespectTypedConverter{model.Converters.Count}";
        model.Converters.Add(new ConverterModel(typeFq, fieldName));
        return fieldName;
    }

    private static string AddOrGetProvider(CommandModel model, string typeFq)
    {
        var existing = model.Providers.FirstOrDefault(item => string.Equals(item.TypeFq, typeFq, StringComparison.Ordinal));

        if (existing is not null)
        {
            return existing.FieldName;
        }

        var fieldName = $"__RespectTypedProvider{model.Providers.Count}";
        model.Providers.Add(new ProviderModel(typeFq, fieldName));
        return fieldName;
    }

    private sealed class ShapeInfo
    {
        public bool IsCollection;

        public CollectionKind CollectionKind;

        public string TargetTypeFq = string.Empty;

        public bool TargetIsReference;

        public bool TargetIsNullableValue;

        public bool TargetIsNullableReference;

        public string ElementTypeFq = string.Empty;

        public bool ElementIsReference;

        public bool ElementIsNullableValue;

        public bool ElementIsNullableReference;

        public ITypeSymbol? ValueUnderlyingType;

        public ITypeSymbol? ElementUnderlyingType;

        public string? Error;
    }

    private static ShapeInfo AnalyzeShape(ITypeSymbol type)
    {
        var shape = new ShapeInfo();

        if (TryGetCollection(type, out var collectionKind, out var elementType, out var collectionError))
        {
            if (collectionError is not null)
            {
                shape.Error = collectionError;
                return shape;
            }

            shape.IsCollection = true;
            shape.CollectionKind = collectionKind;
            shape.TargetTypeFq = FullyQualified(type);
            shape.TargetIsReference = true;

            if (elementType is null)
            {
                shape.Error = "collection element type could not be determined";
                return shape;
            }

            if (TryGetCollection(elementType, out _, out _, out _))
            {
                shape.Error = "nested collections are not supported";
                return shape;
            }

            if (TryUnwrapNullable(elementType, out var elementUnderlying))
            {
                shape.ElementIsNullableValue = true;
                shape.ElementUnderlyingType = elementUnderlying;
                shape.ElementTypeFq = "global::System.Nullable<" + FullyQualified(elementUnderlying!) + ">";
                shape.ElementIsReference = false;
            }
            else
            {
                shape.ElementUnderlyingType = elementType;
                shape.ElementTypeFq = FullyQualified(elementType);
                shape.ElementIsReference = elementType.IsReferenceType;
                shape.ElementIsNullableReference = elementType.IsReferenceType
                    && elementType.NullableAnnotation == NullableAnnotation.Annotated;
            }

            return shape;
        }

        if (TryUnwrapNullable(type, out var underlying))
        {
            shape.TargetIsNullableValue = true;
            shape.TargetIsReference = false;
            shape.TargetTypeFq = "global::System.Nullable<" + FullyQualified(underlying!) + ">";
            shape.ValueUnderlyingType = underlying;
        }
        else
        {
            shape.TargetIsReference = type.IsReferenceType;
            shape.TargetIsNullableReference = type.IsReferenceType
                && type.NullableAnnotation == NullableAnnotation.Annotated;
            shape.TargetTypeFq = FullyQualified(type);
            shape.ValueUnderlyingType = type;
        }

        return shape;
    }

    private static bool TryGetCollection(
        ITypeSymbol type,
        out CollectionKind kind,
        out ITypeSymbol? elementType,
        out string? error)
    {
        kind = CollectionKind.None;
        elementType = null;
        error = null;

        if (type is IArrayTypeSymbol array)
        {
            if (array.Rank != 1)
            {
                error = "multi-dimensional arrays are not supported";
                return true;
            }

            kind = CollectionKind.Array;
            elementType = array.ElementType;
            return true;
        }

        if (type is INamedTypeSymbol named && named.Arity == 1)
        {
            var ns = named.ContainingNamespace?.ToDisplayString();

            if (ns == "System.Collections.Generic" && named.Name == "IReadOnlyList")
            {
                kind = CollectionKind.ReadOnlyList;
                elementType = named.TypeArguments[0];
                return true;
            }

            if (ns == "System.Collections.Generic" && named.Name == "List")
            {
                kind = CollectionKind.List;
                elementType = named.TypeArguments[0];
                return true;
            }

            if (ns == "System.Collections.Immutable" && named.Name == "ImmutableArray")
            {
                kind = CollectionKind.ImmutableArray;
                elementType = named.TypeArguments[0];
                return true;
            }
        }

        return false;
    }

    private static bool TryUnwrapNullable(ITypeSymbol type, out ITypeSymbol? underlying)
    {
        if (type is INamedTypeSymbol named
            && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
            && named.TypeArguments.Length == 1)
        {
            underlying = named.TypeArguments[0];
            return true;
        }

        underlying = null;
        return false;
    }

    private static bool TryGetBuiltInTypeName(ITypeSymbol type, out string name)
    {
        name = string.Empty;

        if (type.SpecialType == SpecialType.System_String)
        {
            name = KnownNames.String;
            return true;
        }

        if (type.SpecialType == SpecialType.System_Boolean)
        {
            name = KnownNames.Boolean;
            return true;
        }

        if (type.SpecialType == SpecialType.System_Int32)
        {
            name = KnownNames.Int32;
            return true;
        }

        if (type.SpecialType == SpecialType.System_Int64)
        {
            name = KnownNames.Int64;
            return true;
        }

        if (type.SpecialType == SpecialType.System_Char)
        {
            name = KnownNames.Char;
            return true;
        }

        if (type.SpecialType == SpecialType.System_SByte)
        {
            name = KnownNames.SByte;
            return true;
        }

        if (type.SpecialType == SpecialType.System_Byte)
        {
            name = KnownNames.Byte;
            return true;
        }

        if (type.SpecialType == SpecialType.System_Int16)
        {
            name = KnownNames.Int16;
            return true;
        }

        if (type.SpecialType == SpecialType.System_UInt16)
        {
            name = KnownNames.UInt16;
            return true;
        }

        if (type.SpecialType == SpecialType.System_UInt32)
        {
            name = KnownNames.UInt32;
            return true;
        }

        if (type.SpecialType == SpecialType.System_UInt64)
        {
            name = KnownNames.UInt64;
            return true;
        }

        if (type.SpecialType == SpecialType.System_Double)
        {
            name = KnownNames.Double;
            return true;
        }

        if (type.SpecialType == SpecialType.System_Single)
        {
            name = KnownNames.Single;
            return true;
        }

        if (type.SpecialType == SpecialType.System_Decimal)
        {
            name = KnownNames.Decimal;
            return true;
        }

        if (IsNamedType(type, "System", "Guid", 0))
        {
            name = KnownNames.Guid;
            return true;
        }

        if (IsNamedType(type, "System", "Uri", 0))
        {
            name = KnownNames.Uri;
            return true;
        }

        if (IsNamedType(type, "System", "Version", 0))
        {
            name = KnownNames.Version;
            return true;
        }

        if (IsNamedType(type, "System", "TimeSpan", 0))
        {
            name = KnownNames.TimeSpan;
            return true;
        }

        if (IsNamedType(type, "System", "DateTimeOffset", 0))
        {
            name = KnownNames.DateTimeOffset;
            return true;
        }

        if (IsNamedType(type, "System", "DateOnly", 0))
        {
            name = KnownNames.DateOnly;
            return true;
        }

        if (IsNamedType(type, "System", "TimeOnly", 0))
        {
            name = KnownNames.TimeOnly;
            return true;
        }

        return false;
    }

    private static bool TryGetExpectedBuiltInType(Compilation compilation, string name, out ITypeSymbol expectedType)
    {
        expectedType = null!;

        switch (name)
        {
            case KnownNames.String:
            case KnownNames.Path:
                expectedType = compilation.GetSpecialType(SpecialType.System_String);
                return true;
            case KnownNames.Boolean:
                expectedType = compilation.GetSpecialType(SpecialType.System_Boolean);
                return true;
            case KnownNames.Int32:
                expectedType = compilation.GetSpecialType(SpecialType.System_Int32);
                return true;
            case KnownNames.Int64:
                expectedType = compilation.GetSpecialType(SpecialType.System_Int64);
                return true;
            case KnownNames.Char:
                expectedType = compilation.GetSpecialType(SpecialType.System_Char);
                return true;
            case KnownNames.SByte:
                expectedType = compilation.GetSpecialType(SpecialType.System_SByte);
                return true;
            case KnownNames.Byte:
                expectedType = compilation.GetSpecialType(SpecialType.System_Byte);
                return true;
            case KnownNames.Int16:
                expectedType = compilation.GetSpecialType(SpecialType.System_Int16);
                return true;
            case KnownNames.UInt16:
                expectedType = compilation.GetSpecialType(SpecialType.System_UInt16);
                return true;
            case KnownNames.UInt32:
                expectedType = compilation.GetSpecialType(SpecialType.System_UInt32);
                return true;
            case KnownNames.UInt64:
                expectedType = compilation.GetSpecialType(SpecialType.System_UInt64);
                return true;
            case KnownNames.Double:
                expectedType = compilation.GetSpecialType(SpecialType.System_Double);
                return true;
            case KnownNames.Single:
                expectedType = compilation.GetSpecialType(SpecialType.System_Single);
                return true;
            case KnownNames.Decimal:
                expectedType = compilation.GetSpecialType(SpecialType.System_Decimal);
                return true;
            case KnownNames.Guid:
                return TryGetMetadataType(compilation, "System.Guid", out expectedType);
            case KnownNames.Uri:
                return TryGetMetadataType(compilation, "System.Uri", out expectedType);
            case KnownNames.Version:
                return TryGetMetadataType(compilation, "System.Version", out expectedType);
            case KnownNames.TimeSpan:
                return TryGetMetadataType(compilation, "System.TimeSpan", out expectedType);
            case KnownNames.DateTimeOffset:
                return TryGetMetadataType(compilation, "System.DateTimeOffset", out expectedType);
            case KnownNames.DateOnly:
                return TryGetMetadataType(compilation, "System.DateOnly", out expectedType);
            case KnownNames.TimeOnly:
                return TryGetMetadataType(compilation, "System.TimeOnly", out expectedType);
            default:
                return false;
        }
    }

    private static bool TryGetMetadataType(Compilation compilation, string metadataName, out ITypeSymbol type)
    {
        var found = compilation.GetTypeByMetadataName(metadataName);

        if (found is null)
        {
            type = null!;
            return false;
        }

        type = found;
        return true;
    }

    private static bool IsSpecialType(ITypeSymbol type, SpecialType specialType)
        => type.SpecialType == specialType;

    private static bool IsNamedType(ITypeSymbol type, string ns, string name, int arity)
    {
        if (type is not INamedTypeSymbol named)
        {
            return false;
        }

        return named.Arity == arity
            && string.Equals(named.Name, name, StringComparison.Ordinal)
            && string.Equals(named.ContainingNamespace?.ToDisplayString(), ns, StringComparison.Ordinal);
    }

    private static bool ImplementsInterface(INamedTypeSymbol type, string ns, string name)
    {
        foreach (var implemented in type.AllInterfaces)
        {
            if (string.Equals(implemented.Name, name, StringComparison.Ordinal)
                && string.Equals(implemented.ContainingNamespace?.ToDisplayString(), ns, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAttribute(AttributeData attribute, string name)
    {
        var attributeClass = attribute.AttributeClass;
        return attributeClass is not null
            && string.Equals(attributeClass.Name, name, StringComparison.Ordinal)
            && string.Equals(attributeClass.ContainingNamespace?.ToDisplayString(), TypedNamespace, StringComparison.Ordinal);
    }

    private static bool IsSystemAttribute(AttributeData attribute, string ns, string name)
    {
        var attributeClass = attribute.AttributeClass;
        return attributeClass is not null
            && string.Equals(attributeClass.Name, name, StringComparison.Ordinal)
            && string.Equals(attributeClass.ContainingNamespace?.ToDisplayString(), ns, StringComparison.Ordinal);
    }

    private static int CountBindingAttributes(ImmutableArray<AttributeData> attributes)
    {
        var count = 0;

        foreach (var attribute in attributes)
        {
            if (BindingKindOf(attribute) is not null)
            {
                count++;
            }
        }

        return count;
    }

    private static AttributeData? FindAttribute(ImmutableArray<AttributeData> attributes, string name)
    {
        foreach (var attribute in attributes)
        {
            if (IsAttribute(attribute, name))
            {
                return attribute;
            }
        }

        return null;
    }

    private static AttributeData? FindBindingAttribute(ImmutableArray<AttributeData> attributes)
    {
        foreach (var attribute in attributes)
        {
            if (BindingKindOf(attribute) is not null)
            {
                return attribute;
            }
        }

        return null;
    }

    private static BindingKind? BindingKindOf(AttributeData attribute)
    {
        if (IsAttribute(attribute, "OptionAttribute"))
        {
            return BindingKind.Option;
        }

        if (IsAttribute(attribute, "FlagAttribute"))
        {
            return BindingKind.Flag;
        }

        if (IsAttribute(attribute, "ArgumentAttribute"))
        {
            return BindingKind.Argument;
        }

        if (IsAttribute(attribute, "PassthroughAttribute"))
        {
            return BindingKind.Passthrough;
        }

        return null;
    }

    private static bool HasModifierAttribute(ImmutableArray<AttributeData> attributes)
    {
        foreach (var attribute in attributes)
        {
            if (IsAttribute(attribute, "CompletionAttribute")
                || IsAttribute(attribute, "CompletionProviderAttribute")
                || IsAttribute(attribute, "ValueConverterAttribute"))
            {
                return true;
            }
        }

        return false;
    }

    private static string? ReadDeclaredName(AttributeData attribute)
    {
        var named = GetNamedString(attribute, "Name");

        if (named is not null)
        {
            return named;
        }

        if (attribute.ConstructorArguments.Length > 0 && !attribute.ConstructorArguments[0].IsNull)
        {
            return AsString(attribute.ConstructorArguments[0]);
        }

        return null;
    }

    private static bool TryGetNamed(AttributeData attribute, string name, out TypedConstant value)
    {
        foreach (var pair in attribute.NamedArguments)
        {
            if (string.Equals(pair.Key, name, StringComparison.Ordinal))
            {
                value = pair.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? GetNamedString(AttributeData attribute, string name)
    {
        return TryGetNamed(attribute, name, out var value) ? AsString(value) : null;
    }

    private static bool GetNamedBool(AttributeData attribute, string name, bool fallback)
    {
        if (!TryGetNamed(attribute, name, out var value) || value.IsNull)
        {
            return fallback;
        }

        return value.Value is bool flag ? flag : fallback;
    }

    private static int GetNamedInt(AttributeData attribute, string name, int fallback)
    {
        if (!TryGetNamed(attribute, name, out var value) || value.IsNull)
        {
            return fallback;
        }

        return ToInt32(value);
    }

    private static char GetNamedChar(AttributeData attribute, string name, char fallback)
    {
        if (!TryGetNamed(attribute, name, out var value) || value.IsNull)
        {
            return fallback;
        }

        return value.Value is char character ? character : fallback;
    }

    private static List<string> GetNamedStringArray(AttributeData attribute, string name, out bool hadNull)
    {
        hadNull = false;

        if (!TryGetNamed(attribute, name, out var value) || value.IsNull)
        {
            return new List<string>();
        }

        return ReadStringArray(value, out hadNull);
    }

    private static List<string> ReadStringArray(TypedConstant value, out bool hadNull)
    {
        hadNull = false;
        var result = new List<string>();

        if (value.Kind == TypedConstantKind.Array)
        {
            foreach (var item in value.Values)
            {
                if (item.IsNull)
                {
                    hadNull = true;
                }
                else if (item.Value is string text)
                {
                    result.Add(text);
                }
            }
        }
        else if (!value.IsNull && value.Value is string single)
        {
            result.Add(single);
        }
        else if (!value.IsNull)
        {
            hadNull = true;
        }

        return result;
    }

    private static string? AsString(TypedConstant value)
    {
        return value.IsNull ? null : value.Value as string;
    }

    private static int ToInt32(TypedConstant value)
    {
        if (value.IsNull || value.Value is null)
        {
            return 0;
        }

        try
        {
            return Convert.ToInt32(value.Value, CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string FullyQualified(ITypeSymbol type)
        => type.ToDisplayString(TypeFormat);

    private static string FullyQualifiedForPattern(ITypeSymbol type)
        => type.ToDisplayString(RuntimeTypeFormat);

    private static string EscapeIdentifier(string identifier)
    {
        return SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None
            ? "@" + identifier
            : identifier;
    }

    private static bool IsValidShortName(char value)
        => (value >= 'a' && value <= 'z')
            || (value >= 'A' && value <= 'Z')
            || (value >= '0' && value <= '9');

    private static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        if (name![0] == '-' || name[name.Length - 1] == '-')
        {
            return false;
        }

        if (!IsLowerAsciiLetterOrDigit(name[0]))
        {
            return false;
        }

        for (var index = 0; index < name.Length; index++)
        {
            var character = name[index];

            if (IsLowerAsciiLetterOrDigit(character))
            {
                continue;
            }

            if (character == '-' && index > 0 && name[index - 1] != '-')
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool IsValidCommandId(string id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return false;
        }

        var segmentStart = true;

        foreach (var character in id)
        {
            if (character == '.')
            {
                if (segmentStart)
                {
                    return false;
                }

                segmentStart = true;
                continue;
            }

            if (segmentStart)
            {
                if (!IsLowerAsciiLetterOrDigit(character))
                {
                    return false;
                }
            }
            else if (!IsLowerAsciiLetterOrDigit(character) && character != '-')
            {
                return false;
            }

            segmentStart = false;
        }

        return !segmentStart;
    }

    private static bool IsLowerAsciiLetterOrDigit(char character)
        => (character >= 'a' && character <= 'z') || (character >= '0' && character <= '9');

    private static string ToKebabCase(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return string.Empty;
        }

        var builder = new System.Text.StringBuilder(name.Length + 4);
        var pendingSeparator = false;

        for (var index = 0; index < name.Length; index++)
        {
            var character = name[index];

            if (character is '_' or '-' or ' ')
            {
                pendingSeparator = builder.Length > 0;
                continue;
            }

            if (!char.IsLetterOrDigit(character))
            {
                continue;
            }

            if (char.IsUpper(character))
            {
                var previous = index > 0 ? name[index - 1] : '\0';
                var next = index + 1 < name.Length ? name[index + 1] : '\0';
                var boundary = builder.Length > 0
                    && (char.IsLower(previous)
                        || char.IsDigit(previous)
                        || (char.IsUpper(previous) && char.IsLower(next)));

                if ((pendingSeparator || boundary) && builder.Length > 0 && builder[builder.Length - 1] != '-')
                {
                    builder.Append('-');
                }
            }
            else if (pendingSeparator && builder.Length > 0 && builder[builder.Length - 1] != '-')
            {
                builder.Append('-');
            }

            builder.Append(char.ToLowerInvariant(character));
            pendingSeparator = false;
        }

        return builder.ToString();
    }
}
