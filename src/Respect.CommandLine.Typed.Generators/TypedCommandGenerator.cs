using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Respect.CommandLine.Typed.Generators;

/// <summary>
/// Generates <c>ITypedCommand&lt;TArgs&gt;</c> implementations from attributed partial types.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class TypedCommandGenerator : IIncrementalGenerator
{
    private const string CommandAttributeMetadataName = "Respect.CommandLine.Typed.CommandAttribute";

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
    }
}
