using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Respect.CommandLine.Analyzers;

/// <summary>
/// Reports System.CommandLine constructs that have a Respect.CommandLine migration target.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SystemCommandLineMigrationAnalyzer : DiagnosticAnalyzer
{
    private const string SystemCommandLineNamespace = "System.CommandLine";

    private static readonly ImmutableHashSet<string> CompletionCollections =
        ImmutableHashSet.Create(StringComparer.Ordinal, "Completions", "CompletionSources");

    private static readonly ImmutableHashSet<string> ValidatorCollections =
        ImmutableHashSet.Create(StringComparer.Ordinal, "Validators");

    private static readonly ImmutableHashSet<string> AliasCollections =
        ImmutableHashSet.Create(StringComparer.Ordinal, "Aliases");

    private static readonly ImmutableHashSet<string> DirectiveCollections =
        ImmutableHashSet.Create(StringComparer.Ordinal, "Directives");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => DiagnosticDescriptors.All;

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterSyntaxNodeAction(AnalyzeUsingDirective, SyntaxKind.UsingDirective);
        context.RegisterSyntaxNodeAction(AnalyzeName, SyntaxKind.IdentifierName, SyntaxKind.GenericName);
        context.RegisterSyntaxNodeAction(AnalyzeInvocation, SyntaxKind.InvocationExpression);
    }

    private static void AnalyzeUsingDirective(SyntaxNodeAnalysisContext context)
    {
        var directive = (UsingDirectiveSyntax)context.Node;
        var name = directive.NamespaceOrType?.ToString();

        if (name is null)
        {
            return;
        }

        var normalized = StripGlobalPrefix(name);

        if (IsSystemCommandLineNamespaceName(normalized))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.UsingSystemCommandLine,
                directive.GetLocation()));
        }
    }

    private static void AnalyzeName(SyntaxNodeAnalysisContext context)
    {
        var name = (SimpleNameSyntax)context.Node;

        if (name.IsVar || IsInsideUsingDirective(name))
        {
            return;
        }

        var model = context.SemanticModel;
        var symbol = UnwrapAlias(model.GetSymbolInfo(name, context.CancellationToken).Symbol);

        switch (symbol)
        {
            case INamedTypeSymbol type:
                var typeDescriptor = ClassifyType(type);

                if (typeDescriptor is not null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        typeDescriptor,
                        name.Identifier.GetLocation()));
                }

                break;

            case IPropertySymbol property when IsSystemCommandLineSymbol(property.ContainingType):
                var propertyDescriptor = ClassifyProperty(property);

                if (propertyDescriptor is not null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        propertyDescriptor,
                        name.Identifier.GetLocation()));
                }

                break;
        }
    }

    private static void AnalyzeInvocation(SyntaxNodeAnalysisContext context)
    {
        var invocation = (InvocationExpressionSyntax)context.Node;
        var model = context.SemanticModel;
        var symbol = model.GetSymbolInfo(invocation, context.CancellationToken).Symbol as IMethodSymbol;

        if (symbol is null)
        {
            return;
        }

        var location = GetInvocationLocation(invocation);

        if (IsBuilderApi(symbol))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.ParserConfigurationOrBuilder,
                location));
            return;
        }

        if (!IsSystemCommandLineSymbol(symbol.ContainingType))
        {
            if (string.Equals(symbol.Name, "Add", StringComparison.Ordinal)
                && TryGetCollectionName(invocation, model, context.CancellationToken, out var collectionName))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    ClassifyCollectionAdd(collectionName),
                    location));
            }

            return;
        }

        switch (symbol.Name)
        {
            case "SetAction":
            case "SetHandler":
                Report(context, DiagnosticDescriptors.SetActionOrSetHandler, location);
                break;

            case "AddOption":
            case "AddArgument":
                Report(context, DiagnosticDescriptors.AddOptionOrAddArgument, location);
                break;

            case "AddCommand":
                Report(context, DiagnosticDescriptors.AddCommand, location);
                break;

            case "AddValidator":
                Report(context, DiagnosticDescriptors.Validator, location);
                break;

            case "AddCompletions":
                Report(context, DiagnosticDescriptors.Completion, location);
                break;

            case "AddAlias":
                Report(context, DiagnosticDescriptors.Alias, location);
                break;

            case "AcceptOnlyFromAmong":
            case "FromAmong":
                Report(context, DiagnosticDescriptors.AllowedValues, location);
                break;

            case "GetValue":
            case "GetRequiredValue":
            case "GetValueForOption":
            case "GetValueForArgument":
                if (IsParseResultType(symbol.ContainingType))
                {
                    Report(context, DiagnosticDescriptors.GetValue, location);
                }

                break;

            case "Parse":
            case "Invoke":
            case "InvokeAsync":
                Report(context, DiagnosticDescriptors.ParseOrInvoke, location);
                break;

            case "SplitCommandLine":
                Report(context, DiagnosticDescriptors.SplitCommandLine, location);
                break;

            case "Add":
                Report(context, DiagnosticDescriptors.AddOrCollectionAdd, location);
                break;
        }
    }

    private static DiagnosticDescriptor? ClassifyType(INamedTypeSymbol type)
    {
        if (!IsSystemCommandLineSymbol(type))
        {
            return null;
        }

        var name = type.OriginalDefinition.Name;

        switch (name)
        {
            case "RootCommand":
                return DiagnosticDescriptors.RootCommand;

            case "Command":
                return DiagnosticDescriptors.Command;

            case "Option":
                return DiagnosticDescriptors.Option;

            case "Argument":
                return DiagnosticDescriptors.Argument;

            case "ParseResult":
                return DiagnosticDescriptors.ParseResultType;

            case "ParserConfiguration":
            case "CommandLineBuilder":
                return DiagnosticDescriptors.ParserConfigurationOrBuilder;

            case "ResponseFileTokenReplacer":
                return DiagnosticDescriptors.ResponseFileTokenReplacer;

            case "InvocationConfiguration":
            case "InvocationContext":
                return DiagnosticDescriptors.InvocationConfigurationOrContext;

            case "ArgumentArity":
                return DiagnosticDescriptors.Arity;

            default:
                return IsDirectiveType(type)
                    ? DiagnosticDescriptors.Directive
                    : null;
        }
    }

    private static DiagnosticDescriptor? ClassifyProperty(IPropertySymbol property)
    {
        switch (property.Name)
        {
            case "Recursive":
                return DiagnosticDescriptors.Recursive;

            case "TreatUnmatchedTokensAsErrors":
                return DiagnosticDescriptors.TreatUnmatchedTokensAsErrors;

            case "Arity":
                return DiagnosticDescriptors.Arity;

            case "EnablePosixBundling":
                return DiagnosticDescriptors.ParserConfigurationOrBuilder;

            case "ResponseFileTokenReplacer":
                return DiagnosticDescriptors.ResponseFileTokenReplacer;

            default:
                return null;
        }
    }

    private static DiagnosticDescriptor ClassifyCollectionAdd(string collectionName)
    {
        if (CompletionCollections.Contains(collectionName))
        {
            return DiagnosticDescriptors.Completion;
        }

        if (ValidatorCollections.Contains(collectionName))
        {
            return DiagnosticDescriptors.Validator;
        }

        if (AliasCollections.Contains(collectionName))
        {
            return DiagnosticDescriptors.Alias;
        }

        if (DirectiveCollections.Contains(collectionName))
        {
            return DiagnosticDescriptors.Directive;
        }

        return DiagnosticDescriptors.AddOrCollectionAdd;
    }

    private static bool TryGetCollectionName(
        InvocationExpressionSyntax invocation,
        SemanticModel model,
        System.Threading.CancellationToken cancellationToken,
        out string collectionName)
    {
        collectionName = string.Empty;

        if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return false;
        }

        var receiver = memberAccess.Expression;

        while (receiver is ParenthesizedExpressionSyntax parenthesized)
        {
            receiver = parenthesized.Expression;
        }

        var symbol = UnwrapAlias(model.GetSymbolInfo(receiver, cancellationToken).Symbol);

        if (symbol is not IPropertySymbol property
            || !IsSystemCommandLineSymbol(property.ContainingType))
        {
            return false;
        }

        collectionName = property.Name;
        return true;
    }

    private static bool IsBuilderApi(IMethodSymbol symbol)
    {
        var containingType = symbol.ContainingType;

        if (containingType is null)
        {
            return false;
        }

        if (string.Equals(containingType.Name, "CommandLineBuilder", StringComparison.Ordinal)
            && IsSystemCommandLineSymbol(containingType))
        {
            return true;
        }

        var ns = containingType.ContainingNamespace?.ToDisplayString();

        return ns is not null
            && (string.Equals(ns, "System.CommandLine.Builder", StringComparison.Ordinal)
                || ns.StartsWith("System.CommandLine.Builder.", StringComparison.Ordinal));
    }

    private static bool IsParseResultType(INamedTypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        var name = type.OriginalDefinition.Name;
        return IsSystemCommandLineSymbol(type)
            && (string.Equals(name, "ParseResult", StringComparison.Ordinal)
                || string.Equals(name, "SymbolResult", StringComparison.Ordinal));
    }

    private static bool IsDirectiveType(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (string.Equals(current.OriginalDefinition.Name, "Directive", StringComparison.Ordinal)
                && IsSystemCommandLineSymbol(current))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSystemCommandLineSymbol(INamedTypeSymbol? type)
    {
        if (type is null)
        {
            return false;
        }

        var ns = type.ContainingNamespace?.ToDisplayString();

        return ns is not null
            && (string.Equals(ns, SystemCommandLineNamespace, StringComparison.Ordinal)
                || ns.StartsWith(SystemCommandLineNamespace + ".", StringComparison.Ordinal));
    }

    private static ISymbol? UnwrapAlias(ISymbol? symbol)
        => symbol is IAliasSymbol alias ? alias.Target : symbol;

    private static bool IsInsideUsingDirective(SyntaxNode node)
    {
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is UsingDirectiveSyntax)
            {
                return true;
            }
        }

        return false;
    }

    private static string StripGlobalPrefix(string name)
    {
        var trimmed = name.Trim();

        return trimmed.StartsWith("global::", StringComparison.Ordinal)
            ? trimmed.Substring("global::".Length)
            : trimmed;
    }

    private static bool IsSystemCommandLineNamespaceName(string name)
        => string.Equals(name, SystemCommandLineNamespace, StringComparison.Ordinal)
            || name.StartsWith(SystemCommandLineNamespace + ".", StringComparison.Ordinal);

    private static Location GetInvocationLocation(InvocationExpressionSyntax invocation)
        => invocation.Expression is MemberAccessExpressionSyntax memberAccess
            ? memberAccess.Name.GetLocation()
            : invocation.Expression.GetLocation();

    private static void Report(
        SyntaxNodeAnalysisContext context,
        DiagnosticDescriptor descriptor,
        Location location)
        => context.ReportDiagnostic(Diagnostic.Create(descriptor, location));
}
