using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Respect.CommandLine.Typed.Generators;

internal sealed class TypedApplicationModel
{
    public string HintName = string.Empty;

    public string TargetTypeFq = string.Empty;

    public string? Namespace;

    public Location? Location;

    public string Name = string.Empty;

    public string? Version;

    public string? Summary;

    public string? Description;

    public List<TypeScopeModel> Scopes = new();

    public List<Diagnostic> Diagnostics = new();

    public bool CanGenerate = true;
}

internal static class TypedApplicationModelBuilder
{
    private const string TypedNamespace = "Respect.CommandLine.Typed";

    public static TypedApplicationModel? Build(
        GeneratorAttributeSyntaxContext context,
        System.Threading.CancellationToken cancellationToken)
    {
        if (context.TargetSymbol is not INamedTypeSymbol symbol)
        {
            return null;
        }

        var location = context.TargetNode.GetLocation();
        var model = new TypedApplicationModel
        {
            HintName = CommandModelBuilder.MakeHintName(symbol, ".TypedApplication.g.cs"),
            TargetTypeFq = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            Location = location,
        };

        try
        {
            BuildCore(model, symbol, location, cancellationToken);
        }
        catch (Exception exception)
        {
            AddDiagnostic(
                model,
                GeneratorDiagnostics.InvalidApplication,
                location,
                $"the generator could not analyze '{symbol.ToDisplayString()}': {exception.Message}");
        }

        if (model.Diagnostics.Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            model.CanGenerate = false;
        }

        return model;
    }

    private static void BuildCore(
        TypedApplicationModel model,
        INamedTypeSymbol symbol,
        Location location,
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
                    GeneratorDiagnostics.InvalidApplication,
                    location,
                    $"'{type.Name}' is generic; typed applications and their containing types must be non-generic");
                return;
            }

            if (type.TypeKind != TypeKind.Class)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidApplication,
                    location,
                    $"'{type.Name}' must be a class or record");
                return;
            }

            if (type.IsFileLocal)
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidApplication,
                    location,
                    $"'{type.Name}' is file-local and cannot be completed by a source generator");
                return;
            }

            if (!AllDeclarationsArePartial(type, cancellationToken))
            {
                AddDiagnostic(
                    model,
                    GeneratorDiagnostics.InvalidApplication,
                    location,
                    $"'{type.Name}' must be declared partial in every declaration");
                return;
            }

            model.Scopes.Add(new TypeScopeModel
            {
                Accessibility = AccessibilityText(type.DeclaredAccessibility),
                Modifiers = TypeModifiers(type),
                Keyword = type.IsRecord ? "record" : "class",
                Name = EscapeIdentifier(type.Name),
            });
        }

        model.Namespace = symbol.ContainingNamespace.IsGlobalNamespace
            ? null
            : symbol.ContainingNamespace.ToDisplayString();

        var attribute = symbol.GetAttributes().FirstOrDefault(
            candidate => IsAttribute(candidate, "TypedApplicationAttribute"));

        if (attribute is null)
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidApplication, location, "the type has no [TypedApplication] attribute");
            return;
        }

        var name = attribute.ConstructorArguments.Length > 0
            ? attribute.ConstructorArguments[0].Value as string
            : null;

        if (string.IsNullOrWhiteSpace(name))
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidApplication, location, "[TypedApplication] requires a non-empty program name");
            return;
        }

        if (name!.Any(char.IsControl))
        {
            AddDiagnostic(model, GeneratorDiagnostics.InvalidApplication, location, "[TypedApplication] program name cannot contain control characters");
            return;
        }

        model.Name = name!;
        model.Version = GetNamedString(attribute, "Version");
        model.Summary = GetNamedString(attribute, "Summary");
        model.Description = GetNamedString(attribute, "Description");

        var memberNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var member in symbol.GetMembers())
        {
            if (!member.IsImplicitlyDeclared)
            {
                memberNames.Add(member.Name);
            }
        }

        foreach (var coreName in new[] { "CreateBuilder", "Build", "RunAsync", "__RespectTypedOptions" })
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

    private static bool IsAttribute(AttributeData attribute, string name)
    {
        var attributeClass = attribute.AttributeClass;
        return attributeClass is not null
            && string.Equals(attributeClass.Name, name, StringComparison.Ordinal)
            && string.Equals(attributeClass.ContainingNamespace?.ToDisplayString(), TypedNamespace, StringComparison.Ordinal);
    }

    private static string? GetNamedString(AttributeData attribute, string name)
    {
        foreach (var pair in attribute.NamedArguments)
        {
            if (string.Equals(pair.Key, name, StringComparison.Ordinal)
                && !pair.Value.IsNull
                && pair.Value.Value is string value)
            {
                return value;
            }
        }

        return null;
    }

    private static string AccessibilityText(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Public => "public",
        Accessibility.Internal => "internal",
        Accessibility.Private => "private",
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

    private static string EscapeIdentifier(string identifier)
        => SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None ? "@" + identifier : identifier;

    private static void AddDiagnostic(
        TypedApplicationModel model,
        DiagnosticDescriptor descriptor,
        Location? location,
        string message)
    {
        model.Diagnostics.Add(Diagnostic.Create(descriptor, location ?? Location.None, message));
    }
}
