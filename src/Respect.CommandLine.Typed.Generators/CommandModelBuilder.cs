using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Respect.CommandLine.Typed.Generators;

internal static partial class CommandModelBuilder
{
    private const string TypedNamespace = "Respect.CommandLine.Typed";

    private static readonly SymbolDisplayFormat TypeFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private static readonly SymbolDisplayFormat RuntimeTypeFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    public static CommandModel? Build(GeneratorAttributeSyntaxContext context, System.Threading.CancellationToken cancellationToken)
    {
        if (context.TargetSymbol is not INamedTypeSymbol symbol)
        {
            return null;
        }

        var targetLocation = context.TargetNode.GetLocation();
        var model = new CommandModel
        {
            CommandName = symbol.Name,
        };

        try
        {
            BuildCore(model, symbol, context.SemanticModel.Compilation, targetLocation, cancellationToken);
        }
        catch (Exception exception)
        {
            // A generator exception aborts the entire compilation. Turn an unexpected symbol shape
            // into an ordinary diagnostic instead; the message stays short and deterministic.
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidCommandShape,
                targetLocation,
                $"the generator could not analyze '{symbol.ToDisplayString()}': {exception.Message}");
        }

        if (model.Diagnostics.Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            model.CanGenerate = false;
        }

        return model;
    }

    private static void BuildCore(
        CommandModel model,
        INamedTypeSymbol symbol,
        Compilation compilation,
        Location targetLocation,
        System.Threading.CancellationToken cancellationToken)
    {
        model.TargetTypeFq = FullyQualified(symbol);
        model.HintName = MakeHintName(symbol);
        model.TargetLocation = targetLocation;

        if (symbol.Arity > 0)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, targetLocation, "generic typed commands are not supported");
            return;
        }

        if (symbol.TypeKind != TypeKind.Class)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, targetLocation, "a typed command must be a partial class or record");
            return;
        }

        if (symbol.IsAbstract || symbol.IsStatic)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, targetLocation, "a typed command must be instantiable");
            return;
        }

        if (!ValidateTypeChain(model, symbol, cancellationToken))
        {
            return;
        }

        var commandAttributes = symbol.GetAttributes()
            .Where(attribute => IsAttribute(attribute, "CommandAttribute"))
            .ToList();

        if (commandAttributes.Count != 1)
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidCommandShape,
                targetLocation,
                commandAttributes.Count == 0
                    ? "the type has no [Command] attribute"
                    : "the type has more than one [Command] attribute");
            return;
        }

        if (!ReadCommandAttribute(model, symbol, commandAttributes[0], compilation, targetLocation))
        {
            return;
        }

        ReadHandlerAttribute(model, symbol, targetLocation);

        model.Namespace = symbol.ContainingNamespace.IsGlobalNamespace
            ? null
            : symbol.ContainingNamespace.ToDisplayString();

        CheckTypedCommandInterface(model, symbol, targetLocation);

        var primaryCtor = FindPrimaryConstructor(symbol, compilation, cancellationToken);
        var parameterByPropertyName = new Dictionary<string, IParameterSymbol>(StringComparer.Ordinal);

        if (primaryCtor is not null)
        {
            foreach (var parameter in primaryCtor.Parameters)
            {
                if (!parameterByPropertyName.ContainsKey(parameter.Name))
                {
                    parameterByPropertyName.Add(parameter.Name, parameter);
                }
            }
        }

        var bindingLocations = new Dictionary<BindingModel, Location>();
        var properties = symbol.GetMembers().OfType<IPropertySymbol>().ToList();

        foreach (var property in properties)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var propertyAttributes = property.GetAttributes();
            IParameterSymbol? parameter = null;

            if (primaryCtor is not null)
            {
                parameter = FindParameterForProperty(primaryCtor, property.Name);
            }

            var parameterAttributes = parameter is null
                ? ImmutableArray<AttributeData>.Empty
                : parameter.GetAttributes();
            var propertyLocation = property.Locations.FirstOrDefault() ?? targetLocation;

            var bindingAttributeCount = CountBindingAttributes(propertyAttributes) + CountBindingAttributes(parameterAttributes);

            if (bindingAttributeCount > 1)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidAttributeUse,
                    propertyLocation,
                    $"property '{property.Name}' has more than one binding attribute");
                continue;
            }

            var bindingAttribute = FindBindingAttribute(propertyAttributes) ?? FindBindingAttribute(parameterAttributes);

            if (bindingAttribute is null)
            {
                if (HasModifierAttribute(propertyAttributes) || HasModifierAttribute(parameterAttributes))
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.InvalidAttributeUse,
                        propertyLocation,
                        $"property '{property.Name}' has a completion, provider, or converter attribute but no Option, Flag, Argument, or Passthrough attribute");
                }

                continue;
            }

            if (property.IsStatic)
            {
                AddDiagnostic(model, GeneratorDiagnostics.UnsupportedProperty, propertyLocation, $"property '{property.Name}' must not be static");
                continue;
            }

            if (property.IsIndexer || property.Parameters.Length != 0)
            {
                AddDiagnostic(model, GeneratorDiagnostics.UnsupportedProperty, propertyLocation, $"property '{property.Name}' must not be an indexer");
                continue;
            }

            if (property.SetMethod is null)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    propertyLocation,
                    $"property '{property.Name}' must have an init or set accessor");
                continue;
            }

            var binding = BuildBinding(
                model,
                symbol,
                compilation,
                property,
                bindingAttribute,
                propertyAttributes,
                parameterAttributes,
                propertyLocation);

            if (binding is null)
            {
                continue;
            }

            binding.BindingIndex = model.Bindings.Count;
            model.Bindings.Add(binding);
            bindingLocations.Add(binding, propertyLocation);
        }

        ConfigureConstruction(model, symbol, compilation, primaryCtor, targetLocation, bindingLocations);
        ValidateBindings(model, symbol, bindingLocations);
        CheckGeneratedMemberCollisions(model, symbol, targetLocation);
    }

    private static IMethodSymbol? FindPrimaryConstructor(
        INamedTypeSymbol symbol,
        Compilation compilation,
        System.Threading.CancellationToken cancellationToken)
    {
        foreach (var reference in symbol.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(cancellationToken) is not TypeDeclarationSyntax declaration)
            {
                continue;
            }

            var parameterList = declaration switch
            {
                RecordDeclarationSyntax record => record.ParameterList,
                ClassDeclarationSyntax @class => @class.ParameterList,
                _ => null,
            };

            if (parameterList is null || parameterList.Parameters.Count == 0)
            {
                continue;
            }

            var semanticModel = compilation.GetSemanticModel(declaration.SyntaxTree);
            var parameter = semanticModel.GetDeclaredSymbol(parameterList.Parameters[0], cancellationToken) as IParameterSymbol;

            if (parameter?.ContainingSymbol is IMethodSymbol constructor)
            {
                return constructor;
            }
        }

        return null;
    }

    private static bool ReadCommandAttribute(
        CommandModel model,
        INamedTypeSymbol symbol,
        AttributeData attribute,
        Compilation compilation,
        Location targetLocation)
    {
        _ = symbol;

        var arguments = attribute.ConstructorArguments;
        var id = arguments.Length > 0 ? AsString(arguments[0]) : null;
        var name = GetNamedString(attribute, "Name");

        if (name is null && arguments.Length > 1)
        {
            name = AsString(arguments[1]);
        }

        if (string.IsNullOrEmpty(id))
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, targetLocation, "[Command] requires a non-empty command id");
            return false;
        }

        var commandId = id!;

        if (!IsValidCommandId(commandId))
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, targetLocation, $"command id '{commandId}' is not a valid dot-separated lower-case identifier");
            return false;
        }

        var commandName = name ?? (commandId.LastIndexOf('.') < 0
            ? commandId
            : commandId.Substring(commandId.LastIndexOf('.') + 1));

        if (string.IsNullOrEmpty(commandName) || !IsValidName(commandName))
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, targetLocation, $"command name '{commandName}' is not valid");
            return false;
        }

        model.CommandId = commandId;
        model.CommandName = commandName!;
        model.Summary = GetNamedString(attribute, "Summary");
        model.Description = GetNamedString(attribute, "Description");
        model.Since = GetNamedString(attribute, "Since");
        model.Group = GetNamedString(attribute, "Group");
        model.Order = GetNamedInt(attribute, "Order", 0);
        model.PayloadType = GetNamedString(attribute, "PayloadType");
        model.AllowUnmatchedTokens = GetNamedBool(attribute, "AllowUnmatchedTokens", false);
        model.Hidden = GetNamedBool(attribute, "Hidden", false);
        model.Deprecated = GetNamedString(attribute, "Deprecated");
        model.ReadOnly = GetNamedBool(attribute, "ReadOnly", false);
        model.Effects = GetNamedInt(attribute, "Effects", 0);

        var outputTypeArgument = attribute.NamedArguments.FirstOrDefault(
            static pair => string.Equals(pair.Key, "OutputType", StringComparison.Ordinal));

        if (outputTypeArgument.Key is not null)
        {
            if (outputTypeArgument.Value.Kind == TypedConstantKind.Type
                && outputTypeArgument.Value.Value is ITypeSymbol outputType)
            {
                model.OutputSchema = OutputSchemaEmitter.Build(outputType, out var outputError);

                if (model.OutputSchema is null)
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.InvalidOutputType,
                        targetLocation,
                        outputError ?? "the output type could not be converted to a JSON Schema");
                    return false;
                }
            }
            else if (outputTypeArgument.Value.Value is not null)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidOutputType,
                    targetLocation,
                    "OutputType must be a non-void type");
                return false;
            }
        }

        if (model.Hidden && model.Deprecated is not null)
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidAttributeUse,
                targetLocation,
                "Hidden and Deprecated cannot both be set on a command; the descriptor has one visibility value");
            return false;
        }

        var aliases = GetNamedStringArray(attribute, "Aliases", out var aliasHadNull);
        if (aliasHadNull)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, targetLocation, "Aliases cannot contain null entries");
            return false;
        }

        var seenNames = new HashSet<string>(StringComparer.Ordinal) { commandName! };
        foreach (var alias in aliases)
        {
            if (!IsValidName(alias))
            {
                AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, targetLocation, $"command alias '{alias}' is not valid");
                return false;
            }

            if (!seenNames.Add(alias))
            {
                AddDiagnostic(model, GeneratorDiagnostics.NameCollision, targetLocation, $"command name '{alias}' is declared more than once as a name or alias");
                return false;
            }

            model.CommandAliases.Add(alias);
        }

        var examples = GetNamedStringArray(attribute, "Examples", out var exampleHadNull);
        if (exampleHadNull)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, targetLocation, "Examples cannot contain null entries");
            return false;
        }

        foreach (var example in examples)
        {
            if (string.IsNullOrWhiteSpace(example))
            {
                AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, targetLocation, "[Command] Examples entries cannot be empty");
                return false;
            }

            model.Examples.Add(new ExampleModel(example, null));
        }

        foreach (var exampleAttribute in symbol.GetAttributes().Where(attributeData => IsAttribute(attributeData, "ExampleAttribute")))
        {
            var commandLine = exampleAttribute.ConstructorArguments.Length > 0
                ? AsString(exampleAttribute.ConstructorArguments[0])
                : null;

            if (string.IsNullOrWhiteSpace(commandLine))
            {
                AddDiagnostic(model, GeneratorDiagnostics.InvalidCommandShape, targetLocation, "[Example] requires a non-empty command line");
                return false;
            }

            model.Examples.Add(new ExampleModel(commandLine!, GetNamedString(exampleAttribute, "Description")));
        }

        _ = compilation;
        return true;
    }

    private static void CheckTypedCommandInterface(CommandModel model, INamedTypeSymbol symbol, Location location)
    {
        var hasExpected = false;

        foreach (var implemented in symbol.AllInterfaces)
        {
            var definition = implemented.OriginalDefinition;

            if (definition.Name != "ITypedCommand"
                || definition.ContainingNamespace?.ToDisplayString() != TypedNamespace
                || definition.Arity != 1)
            {
                continue;
            }

            if (SymbolEqualityComparer.Default.Equals(implemented.TypeArguments[0], symbol))
            {
                hasExpected = true;
            }
            else
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidCommandShape,
                    location,
                    $"'{symbol.Name}' implements ITypedCommand<{implemented.TypeArguments[0].ToDisplayString()}>, but a command must implement ITypedCommand<{symbol.Name}>");
                return;
            }
        }

        model.AddInterface = !hasExpected;
    }

    private static void ReadHandlerAttribute(CommandModel model, INamedTypeSymbol symbol, Location location)
    {
        var attribute = symbol.GetAttributes().FirstOrDefault(
            candidate => IsAttribute(candidate, "TypedHandlerAttribute"));

        if (attribute is null)
        {
            return;
        }

        if (attribute.ConstructorArguments.Length != 1
            || attribute.ConstructorArguments[0].Kind != TypedConstantKind.Type
            || attribute.ConstructorArguments[0].Value is not INamedTypeSymbol declaredType)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidHandler, location, "[TypedHandler] requires a handler type");
            return;
        }

        INamedTypeSymbol handlerType = declaredType;

        if (declaredType.IsUnboundGenericType)
        {
            if (declaredType.Arity != 1)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidHandler,
                    location,
                    $"open handler type '{declaredType.ToDisplayString()}' must have exactly one type parameter");
                return;
            }

            handlerType = declaredType.OriginalDefinition.Construct(symbol);
        }

        if (handlerType.TypeKind != TypeKind.Class || handlerType.IsAbstract || handlerType.IsStatic)
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidHandler,
                location,
                $"handler type '{handlerType.ToDisplayString()}' must be a concrete class");
            return;
        }

        if (!IsAccessibleHandlerType(handlerType))
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidHandler,
                location,
                $"handler type '{handlerType.ToDisplayString()}' must be accessible to generated code (public or internal)");
            return;
        }

        var constructor = handlerType.InstanceConstructors.FirstOrDefault(
            candidate => candidate.Parameters.Length == 0
                && candidate.DeclaredAccessibility is Accessibility.Public
                    or Accessibility.Internal
                    or Accessibility.ProtectedOrInternal);

        if (constructor is null)
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidHandler,
                location,
                $"handler type '{handlerType.ToDisplayString()}' must have an accessible parameterless constructor");
            return;
        }

        var handlesCommand = false;

        foreach (var implemented in handlerType.AllInterfaces)
        {
            var definition = implemented.OriginalDefinition;

            if (definition.Name == "ITypedCommandHandler"
                && definition.ContainingNamespace?.ToDisplayString() == TypedNamespace
                && definition.Arity == 1
                && SymbolEqualityComparer.Default.Equals(implemented.TypeArguments[0], symbol))
            {
                handlesCommand = true;
                break;
            }
        }

        if (!handlesCommand)
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidHandler,
                location,
                $"handler type '{handlerType.ToDisplayString()}' must implement ITypedCommandHandler<{symbol.Name}>");
            return;
        }

        model.HandlerTypeFq = FullyQualifiedForPattern(handlerType);
    }

    private static bool IsAccessibleHandlerType(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility is not
                (Accessibility.Public
                    or Accessibility.Internal
                    or Accessibility.ProtectedOrInternal))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ValidateTypeChain(
        CommandModel model,
        INamedTypeSymbol symbol,
        System.Threading.CancellationToken cancellationToken)
    {
        var chain = new List<INamedTypeSymbol>();

        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            chain.Add(current);
        }

        chain.Reverse();

        foreach (var type in chain)
        {
            if (type.Arity > 0)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidCommandShape,
                    type.Locations.FirstOrDefault() ?? Location.None,
                    $"'{type.Name}' is generic; typed commands and their containing types must be non-generic");
                return false;
            }

            if (type.TypeKind != TypeKind.Class)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidCommandShape,
                    type.Locations.FirstOrDefault() ?? Location.None,
                    $"'{type.Name}' must be a class or record");
                return false;
            }

            if (type.IsFileLocal)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidCommandShape,
                    type.Locations.FirstOrDefault() ?? Location.None,
                    $"'{type.Name}' is file-local and cannot be completed by a source generator");
                return false;
            }

            if (!AllDeclarationsArePartial(type, cancellationToken))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidCommandShape,
                    type.Locations.FirstOrDefault() ?? Location.None,
                    $"'{type.Name}' must be declared partial in every declaration");
                return false;
            }

            model.Scopes.Add(new TypeScopeModel
            {
                Accessibility = AccessibilityText(type.DeclaredAccessibility),
                Modifiers = TypeModifiers(type),
                Keyword = type.IsRecord ? "record" : "class",
                Name = EscapeIdentifier(type.Name),
            });
        }

        return true;
    }

    private static bool AllDeclarationsArePartial(INamedTypeSymbol symbol, System.Threading.CancellationToken cancellationToken)
    {
        var sawDeclaration = false;

        foreach (var reference in symbol.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(cancellationToken) is not TypeDeclarationSyntax declaration)
            {
                continue;
            }

            sawDeclaration = true;

            if (!declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                return false;
            }
        }

        return sawDeclaration;
    }

    private static string AccessibilityText(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Public => "public",
        Accessibility.Private => "private",
        Accessibility.Internal => "internal",
        Accessibility.Protected => "protected",
        Accessibility.ProtectedOrInternal => "protected internal",
        Accessibility.ProtectedAndInternal => "private protected",
        _ => "internal",
    };

    private static string TypeModifiers(INamedTypeSymbol symbol)
    {
        if (symbol.IsStatic)
        {
            return "static ";
        }

        if (symbol.IsAbstract)
        {
            return "abstract ";
        }

        if (symbol.IsSealed)
        {
            return "sealed ";
        }

        return string.Empty;
    }

    private static void ConfigureConstruction(
        CommandModel model,
        INamedTypeSymbol symbol,
        Compilation compilation,
        IMethodSymbol? primaryCtor,
        Location targetLocation,
        Dictionary<BindingModel, Location> bindingLocations)
    {
        if (primaryCtor is not null && primaryCtor.Parameters.Length > 0)
        {
            if (!compilation.IsSymbolAccessibleWithin(primaryCtor, symbol))
            {
                AddDiagnostic(model, GeneratorDiagnostics.UnsupportedProperty, targetLocation, "the primary constructor is not accessible to generated code");
                return;
            }

            model.UsePrimaryConstructor = true;

            foreach (var parameter in primaryCtor.Parameters)
            {
                var binding = FindBindingForParameter(model.Bindings, parameter.Name);

                if (binding is not null)
                {
                    binding.IsCtorBound = true;
                }
                else if (FindBindingAttribute(parameter.GetAttributes()) is not null)
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.InvalidAttributeUse,
                        parameter.Locations.FirstOrDefault() ?? targetLocation,
                        $"primary constructor parameter '{parameter.Name}' has a binding attribute but no corresponding property");
                }

                model.CtorParameters.Add(new CtorParamModel
                {
                    Name = parameter.Name,
                    TypeFq = FullyQualified(parameter.Type),
                    TypeIsReference = parameter.Type.IsReferenceType,
                    IsOptional = parameter.IsOptional || parameter.HasExplicitDefaultValue,
                    BindingIndex = binding?.BindingIndex ?? -1,
                });
            }

            return;
        }

        var parameterless = symbol.InstanceConstructors.FirstOrDefault(
            ctor => ctor.Parameters.Length == 0 && compilation.IsSymbolAccessibleWithin(ctor, symbol));

        if (parameterless is null)
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.UnsupportedProperty,
                targetLocation,
                $"'{symbol.Name}' must have an accessible parameterless constructor or a primary constructor");
        }
    }

    private static BindingModel? FindBindingForParameter(List<BindingModel> bindings, string parameterName)
    {
        BindingModel? caseInsensitive = null;
        var caseInsensitiveCount = 0;

        foreach (var binding in bindings)
        {
            if (string.Equals(binding.PropertyName, parameterName, StringComparison.Ordinal))
            {
                return binding;
            }

            if (string.Equals(binding.PropertyName, parameterName, StringComparison.OrdinalIgnoreCase))
            {
                caseInsensitive = binding;
                caseInsensitiveCount++;
            }
        }

        return caseInsensitiveCount == 1 ? caseInsensitive : null;
    }

    private static IParameterSymbol? FindParameterForProperty(IMethodSymbol primaryCtor, string propertyName)
    {
        IParameterSymbol? caseInsensitive = null;
        var caseInsensitiveCount = 0;

        foreach (var parameter in primaryCtor.Parameters)
        {
            if (string.Equals(parameter.Name, propertyName, StringComparison.Ordinal))
            {
                return parameter;
            }

            if (string.Equals(parameter.Name, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                caseInsensitive = parameter;
                caseInsensitiveCount++;
            }
        }

        return caseInsensitiveCount == 1 ? caseInsensitive : null;
    }

    private static void ValidateBindings(
        CommandModel model,
        INamedTypeSymbol symbol,
        Dictionary<BindingModel, Location> locations)
    {
        var longNames = new Dictionary<string, BindingModel>(StringComparer.Ordinal);
        var shortNames = new Dictionary<char, BindingModel>();
        var argumentNames = new HashSet<string>(StringComparer.Ordinal);
        BindingModel? lastArgument = null;

        foreach (var binding in model.Bindings.Where(static item => item.Kind == BindingKind.Argument))
        {
            lastArgument = binding;
        }

        var sawOptionalArgument = false;
        var hasOptionName = new HashSet<string>(StringComparer.Ordinal);

        foreach (var binding in model.Bindings)
        {
            var location = locations[binding];

            if (binding.Kind == BindingKind.Passthrough)
            {
                continue;
            }

            if (binding.Kind == BindingKind.Option || binding.Kind == BindingKind.Flag)
            {
                var name = binding.DescriptorName!;

                if (!AddLongName(model, longNames, binding, name, location))
                {
                    continue;
                }

                if (binding.Short is { } shortName)
                {
                    if (shortNames.TryGetValue(shortName, out var existing))
                    {
                        AddDiagnostic(
                            model,
                            GeneratorDiagnostics.NameCollision,
                            location,
                            $"options '{existing.DescriptorName}' and '{name}' both use short name '-{shortName}'");
                    }
                    else
                    {
                        shortNames.Add(shortName, binding);
                    }
                }

                foreach (var alias in binding.Aliases)
                {
                    AddLongName(model, longNames, binding, alias, location);
                }

                if (binding.Negatable)
                {
                    AddLongName(model, longNames, binding, "no-" + name, location);
                }

                hasOptionName.Add(name);
            }
            else if (binding.Kind == BindingKind.Argument)
            {
                var name = binding.DescriptorName!;

                if (!argumentNames.Add(name))
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.NameCollision,
                        location,
                        $"argument name '{name}' is declared more than once");
                }

                if (hasOptionName.Contains(name))
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.NameCollision,
                        location,
                        $"option and argument both use the bound name '{name}'");
                }

                var required = binding.ArityMin >= 1;

                if (required && sawOptionalArgument)
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.UnsupportedProperty,
                        location,
                        $"required argument '{name}' follows an optional argument");
                }

                if (!required)
                {
                    sawOptionalArgument = true;
                }

                if (binding.IsCollection && !ReferenceEquals(binding, lastArgument))
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.UnsupportedProperty,
                        location,
                        $"variadic argument '{name}' must be the last argument");
                }
            }
        }

        // An argument may duplicate an option name declared later in member order.
        foreach (var binding in model.Bindings)
        {
            if (binding.Kind == BindingKind.Argument && hasOptionName.Contains(binding.DescriptorName!))
            {
                var location = locations[binding];

                // The first pass already reported arguments that preceded their option; only report
                // the remaining orderings once here.
                var alreadyReported = model.Diagnostics.Any(diagnostic =>
                    diagnostic.Id == GeneratorDiagnostics.NameCollision.Id
                    && diagnostic.Location == location
                    && diagnostic.GetMessage(CultureInfo.InvariantCulture).Contains("option and argument", StringComparison.Ordinal));

                if (!alreadyReported)
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.NameCollision,
                        location,
                        $"option and argument both use the bound name '{binding.DescriptorName}'");
                }
            }
        }

        var optionNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var binding in model.Bindings)
        {
            if (binding.Kind != BindingKind.Option && binding.Kind != BindingKind.Flag)
            {
                continue;
            }

            optionNames.Add(binding.DescriptorName!);

            foreach (var alias in binding.Aliases)
            {
                optionNames.Add(alias);
            }
        }

        foreach (var binding in model.Bindings)
        {
            if (binding.Kind == BindingKind.Passthrough)
            {
                continue;
            }

            ValidateBindingInvariants(model, binding, locations[binding], optionNames);
        }

        _ = symbol;
    }

    private static void ValidateBindingInvariants(
        CommandModel model,
        BindingModel binding,
        Location location,
        HashSet<string> optionNames)
    {
        var name = binding.DescriptorName!;

        if (binding.Kind == BindingKind.Option || binding.Kind == BindingKind.Flag)
        {
            if (string.Equals(name, "help", StringComparison.Ordinal)
                || string.Equals(name, "version", StringComparison.Ordinal))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    location,
                    $"option property '{binding.PropertyName}' uses reserved option name '--{name}'");
            }

            if (binding.Kind == BindingKind.Option && binding.Negatable)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    location,
                    $"option property '{binding.PropertyName}' cannot declare Negatable; only [Flag] may be negated");
            }

            if (binding.Kind == BindingKind.Flag && binding.Required)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    location,
                    $"flag property '{binding.PropertyName}' cannot be required");
            }

            if (binding.Kind == BindingKind.Flag && binding.AllowedValues.Count > 0)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    location,
                    $"flag property '{binding.PropertyName}' cannot declare AllowedValues");
            }

            if (binding.Required && binding.DefaultValue is not null)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    location,
                    $"option property '{binding.PropertyName}' cannot be both required and declare a default");
            }
        }

        if (binding.AllowedValues.Count > 0)
        {
            var seenAllowedValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var allowed in binding.AllowedValues)
            {
                if (!seenAllowedValues.Add(allowed))
                {
                    AddDiagnostic(
                        model,
                        GeneratorDiagnostics.UnsupportedProperty,
                        location,
                        $"property '{binding.PropertyName}' lists '{allowed}' more than once in AllowedValues");
                }
            }

            if (binding.DefaultValue is not null
                && !binding.AllowedValues.Any(
                    value => string.Equals(value, binding.DefaultValue, StringComparison.OrdinalIgnoreCase)))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    location,
                    $"property '{binding.PropertyName}' defaults to '{binding.DefaultValue}', which is not among its allowed values");
            }
        }

        if (binding.Kind != BindingKind.Option && binding.Kind != BindingKind.Flag)
        {
            return;
        }

        foreach (var other in binding.ConflictsWith)
        {
            if (string.Equals(other, name, StringComparison.Ordinal))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    location,
                    $"option property '{binding.PropertyName}' lists itself in ConflictsWith");
            }
            else if (!optionNames.Contains(other))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    location,
                    $"option property '{binding.PropertyName}' conflicts with '{other}', which this command does not declare");
            }
        }

        foreach (var other in binding.DependsOn)
        {
            if (string.Equals(other, name, StringComparison.Ordinal))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    location,
                    $"option property '{binding.PropertyName}' lists itself in DependsOn");
            }
            else if (!optionNames.Contains(other))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.UnsupportedProperty,
                    location,
                    $"option property '{binding.PropertyName}' depends on '{other}', which this command does not declare");
            }
        }
    }

    private static bool AddLongName(
        CommandModel model,
        Dictionary<string, BindingModel> names,
        BindingModel binding,
        string name,
        Location location)
    {
        if (names.TryGetValue(name, out var existing))
        {
            if (!ReferenceEquals(existing, binding))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.NameCollision,
                    location,
                    $"options '{existing.DescriptorName}' and '{binding.DescriptorName}' both answer to '--{name}'");
            }
            else
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.NameCollision,
                    location,
                    $"option '{binding.DescriptorName}' declares '--{name}' more than once");
            }

            return false;
        }

        names.Add(name, binding);
        return true;
    }

    private static void CheckGeneratedMemberCollisions(CommandModel model, INamedTypeSymbol symbol, Location location)
    {
        var memberNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var member in symbol.GetMembers())
        {
            if (!member.IsImplicitlyDeclared)
            {
                memberNames.Add(member.Name);
            }
        }

        foreach (var coreName in new[] { "Descriptor", "Converters", "CompletionProviders", "TryBind" })
        {
            if (memberNames.Contains(coreName))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.GeneratedMemberCollision,
                    location,
                    $"'{symbol.Name}' already declares '{coreName}', which the generator needs to emit");
            }
        }

        foreach (var converter in model.Converters)
        {
            if (memberNames.Contains(converter.FieldName))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.GeneratedMemberCollision,
                    location,
                    $"'{symbol.Name}' already declares generated member '{converter.FieldName}'");
            }
        }

        foreach (var provider in model.Providers)
        {
            if (memberNames.Contains(provider.FieldName))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.GeneratedMemberCollision,
                    location,
                    $"'{symbol.Name}' already declares generated member '{provider.FieldName}'");
            }
        }

        foreach (var enumModel in model.Enums)
        {
            if (memberNames.Contains(enumModel.MethodName))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.GeneratedMemberCollision,
                    location,
                    $"'{symbol.Name}' already declares generated member '{enumModel.MethodName}'");
            }
        }
    }

    internal static string MakeHintName(INamedTypeSymbol symbol, string suffix = ".TypedCommand.g.cs")
    {
        // The hint name has to be unique per compiled type, not just per spelling: a namespace
        // A.B containing C and a namespace A containing a nested B.C both render as A.B.C, and
        // sanitizing identifier characters can collapse distinct names as well. Include the
        // metadata-shaped identity (which distinguishes '+' containing types from '.' namespace
        // segments) and a stable hash of it.
        var identity = new System.Text.StringBuilder();

        var namespaceParts = new List<string>();

        for (var ns = symbol.ContainingNamespace; ns is not null && !ns.IsGlobalNamespace; ns = ns.ContainingNamespace)
        {
            namespaceParts.Add(ns.Name);
        }

        namespaceParts.Reverse();

        foreach (var part in namespaceParts)
        {
            identity.Append(part).Append('.');
        }

        var chain = new List<INamedTypeSymbol>();

        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            chain.Add(current);
        }

        chain.Reverse();

        for (var index = 0; index < chain.Count; index++)
        {
            if (index > 0)
            {
                identity.Append('+');
            }

            identity.Append(chain[index].MetadataName);
        }

        var fullName = identity.ToString();
        var sanitized = new System.Text.StringBuilder(fullName.Length);

        foreach (var character in fullName)
        {
            sanitized.Append((character >= 'a' && character <= 'z')
                || (character >= 'A' && character <= 'Z')
                || (character >= '0' && character <= '9')
                || character is '.' or '+' or '_'
                    ? character
                    : '_');
        }

        if (sanitized.Length > 120)
        {
            sanitized.Length = 120;
        }

        var hash = StableHash(fullName).ToString("x16", CultureInfo.InvariantCulture);
        return sanitized.Append('.').Append(hash).Append(suffix).ToString();
    }

    private static ulong StableHash(string text)
    {
        const ulong Offset = 14695981039346656037UL;
        const ulong Prime = 1099511628211UL;

        unchecked
        {
            var hash = Offset;

            foreach (var character in text)
            {
                hash ^= character;
                hash *= Prime;
            }

            return hash;
        }
    }

    private static void AddDiagnostic(CommandModel model, DiagnosticDescriptor descriptor, Location? location, string message)
    {
        model.Diagnostics.Add(Diagnostic.Create(descriptor, location ?? Location.None, message));
    }
}
