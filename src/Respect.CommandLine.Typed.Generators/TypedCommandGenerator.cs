using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Respect.CommandLine.Typed.Generators;

/// <summary>
/// Generates <c>ITypedCommand&lt;TArgs&gt;</c> implementations from attributed partial types
/// and optional typed application entry points.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class TypedCommandGenerator : IIncrementalGenerator
{
    private const string CommandAttributeMetadataName = "Respect.CommandLine.Typed.CommandAttribute";
    private const string ApplicationAttributeMetadataName = "Respect.CommandLine.Typed.TypedApplicationAttribute";

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var models = context.SyntaxProvider.ForAttributeWithMetadataName(
            CommandAttributeMetadataName,
            static (node, _) => node is TypeDeclarationSyntax,
            static (attributeContext, cancellationToken) => CommandModelBuilder.Build(attributeContext, cancellationToken));

        context.RegisterSourceOutput(models, static (productionContext, model) =>
        {
            if (model is not null)
            {
                CommandEmitter.Emit(productionContext, model);
            }
        });

        var applications = context.SyntaxProvider.ForAttributeWithMetadataName(
            ApplicationAttributeMetadataName,
            static (node, _) => node is TypeDeclarationSyntax,
            static (attributeContext, cancellationToken) => TypedApplicationModelBuilder.Build(attributeContext, cancellationToken));

        context.RegisterSourceOutput(
            applications.Combine(models.Collect()),
            static (productionContext, pair) =>
            {
                if (pair.Left is not null)
                {
                    TypedApplicationEmitter.Emit(productionContext, pair.Left, pair.Right);
                }
            });
    }
}
