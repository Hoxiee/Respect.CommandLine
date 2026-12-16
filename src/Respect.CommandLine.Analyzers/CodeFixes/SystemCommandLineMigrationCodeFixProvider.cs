using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Respect.CommandLine.Analyzers;

/// <summary>
/// Offers the two compile-safe migrations this package implements:
/// a direct replacement for <c>CommandLineParser.SplitCommandLine</c>, and conversion of the
/// documented simple root-command program shape to Respect.CommandLine.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(SystemCommandLineMigrationCodeFixProvider))]
[Shared]
public sealed class SystemCommandLineMigrationCodeFixProvider : CodeFixProvider
{
    private const string SplitCommandLineEquivalenceKey = "RCLM014.SplitCommandLine";
    private const string ConvertProgramEquivalenceKey = "RCLM.ConvertSupportedProgram";

    public override ImmutableArray<string> FixableDiagnosticIds { get; } =
    [
        DiagnosticIds.UsingSystemCommandLine,
        DiagnosticIds.RootCommand,
        DiagnosticIds.Command,
        DiagnosticIds.Option,
        DiagnosticIds.Argument,
        DiagnosticIds.SetActionOrSetHandler,
        DiagnosticIds.AddOptionOrAddArgument,
        DiagnosticIds.AddCommand,
        DiagnosticIds.AddOrCollectionAdd,
        DiagnosticIds.ParseOrInvoke,
        DiagnosticIds.GetValue,
        DiagnosticIds.ParseResultType,
        DiagnosticIds.ParserConfigurationOrBuilder,
        DiagnosticIds.SplitCommandLine,
        DiagnosticIds.Validator,
        DiagnosticIds.Completion,
        DiagnosticIds.Alias,
        DiagnosticIds.Directive,
        DiagnosticIds.Arity,
        DiagnosticIds.ResponseFileTokenReplacer,
        DiagnosticIds.InvocationConfigurationOrContext,
        DiagnosticIds.AllowedValues,
        DiagnosticIds.Recursive,
        DiagnosticIds.TreatUnmatchedTokensAsErrors,
    ];

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var document = context.Document;
        var root = await document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);

        if (root is null)
        {
            return;
        }

        var diagnostic = context.Diagnostics[0];

        if (string.Equals(diagnostic.Id, DiagnosticIds.SplitCommandLine, StringComparison.Ordinal))
        {
            var invocation = FindSplitCommandLineInvocation(root, diagnostic.Location.SourceSpan);

            if (invocation is not null)
            {
                context.RegisterCodeFix(
                    CodeAction.Create(
                        "Replace SplitCommandLine with Respect CommandLineTokenizer.Split",
                        cancellationToken => ReplaceSplitCommandLineAsync(document, invocation, cancellationToken),
                        SplitCommandLineEquivalenceKey),
                    diagnostic);
            }
        }

        var semanticModel = await document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);

        if (semanticModel is not null
            && root is CompilationUnitSyntax unit
            && SupportedProgramConverter.TryConvert(unit, semanticModel, out var convertedSource))
        {
            context.RegisterCodeFix(
                CodeAction.Create(
                    "Convert supported root command program to Respect.CommandLine",
                    _ => Task.FromResult(document.WithText(
                        SourceText.From(convertedSource, System.Text.Encoding.UTF8))),
                    ConvertProgramEquivalenceKey),
                diagnostic);
        }
    }

    private static InvocationExpressionSyntax? FindSplitCommandLineInvocation(
        SyntaxNode root,
        TextSpan span)
    {
        var node = root.FindNode(span, getInnermostNodeForTie: true);

        for (var current = node; current is not null; current = current.Parent)
        {
            if (current is InvocationExpressionSyntax invocation
                && IsSplitCommandLineInvocation(invocation))
            {
                return invocation;
            }
        }

        return null;
    }

    private static bool IsSplitCommandLineInvocation(InvocationExpressionSyntax invocation)
    {
        var name = invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.ValueText,
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            _ => null,
        };

        return string.Equals(name, "SplitCommandLine", StringComparison.Ordinal)
            && invocation.ArgumentList.Arguments.Count == 1;
    }

    private static async Task<Document> ReplaceSplitCommandLineAsync(
        Document document,
        InvocationExpressionSyntax invocation,
        CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        var semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);

        if (root is null || semanticModel is null || invocation.ArgumentList.Arguments.Count != 1)
        {
            return document;
        }

        var argumentList = invocation.ArgumentList;
        var argument = argumentList.Arguments[0].Expression;
        var argumentText = argumentList.OpenParenToken.TrailingTrivia.ToFullString()
            + argument.ToFullString()
            + argumentList.CloseParenToken.LeadingTrivia.ToFullString();
        var replacement = SyntaxFactory.ParseExpression(
            $"global::System.Linq.Enumerable.ToArray<string>(global::Respect.CommandLine.CommandLineTokenizer.Split({argumentText}))")
            .WithTriviaFrom(invocation);

        var newRoot = root.ReplaceNode(invocation, replacement);

        if (newRoot is CompilationUnitSyntax unit && !HasRemainingSystemCommandLineReference(root, invocation, semanticModel, cancellationToken))
        {
            newRoot = RemoveSystemCommandLineUsings(unit);
        }

        return document.WithSyntaxRoot(newRoot);
    }

    private static bool HasRemainingSystemCommandLineReference(
        SyntaxNode root,
        InvocationExpressionSyntax replaced,
        SemanticModel semanticModel,
        CancellationToken cancellationToken)
    {
        foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>())
        {
            // Only the callee expression is removed by the replacement. The argument expression
            // is preserved verbatim, so any System.CommandLine symbols it references still need
            // their using directives.
            if (name.Span.IntersectsWith(replaced.Expression.Span)
                || name.Ancestors().Any(ancestor => ancestor is UsingDirectiveSyntax))
            {
                continue;
            }

            var symbol = semanticModel.GetSymbolInfo(name, cancellationToken).Symbol;

            if (symbol is IAliasSymbol alias)
            {
                symbol = alias.Target;
            }

            if (symbol is null)
            {
                continue;
            }

            var ns = symbol switch
            {
                INamedTypeSymbol type => type.ContainingNamespace?.ToDisplayString(),
                _ => symbol.ContainingNamespace?.ToDisplayString(),
            };

            if (ns is not null
                && (string.Equals(ns, "System.CommandLine", StringComparison.Ordinal)
                    || ns.StartsWith("System.CommandLine.", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    private static CompilationUnitSyntax RemoveSystemCommandLineUsings(CompilationUnitSyntax unit)
    {
        var keptUsings = new List<UsingDirectiveSyntax>();
        var pendingLeadingTrivia = new List<SyntaxTrivia>();

        foreach (var usingDirective in unit.Usings)
        {
            if (!IsSystemCommandLineUsing(usingDirective))
            {
                var kept = usingDirective;

                if (pendingLeadingTrivia.Count > 0)
                {
                    kept = kept.WithLeadingTrivia(pendingLeadingTrivia.Concat(kept.GetLeadingTrivia()));
                    pendingLeadingTrivia.Clear();
                }

                keptUsings.Add(kept);
                continue;
            }

            // Preserve file headers and comments attached to the removed using. The trivia is
            // transferred to the next preserved using, or to the first member when no usings
            // remain.
            pendingLeadingTrivia.AddRange(usingDirective.GetLeadingTrivia());

            foreach (var trivia in usingDirective.GetTrailingTrivia())
            {
                if (IsCommentTrivia(trivia))
                {
                    pendingLeadingTrivia.Add(trivia);
                    pendingLeadingTrivia.Add(SyntaxFactory.LineFeed);
                }
            }
        }

        var updated = unit.WithUsings(SyntaxFactory.List(keptUsings));

        if (pendingLeadingTrivia.Count == 0)
        {
            return updated;
        }

        if (updated.Members.Count > 0)
        {
            var firstMember = updated.Members[0];
            updated = updated.WithMembers(updated.Members.Replace(
                firstMember,
                firstMember.WithLeadingTrivia(pendingLeadingTrivia.Concat(firstMember.GetLeadingTrivia()))));
        }
        else
        {
            var endOfFile = updated.EndOfFileToken;
            updated = updated.WithEndOfFileToken(
                endOfFile.WithLeadingTrivia(pendingLeadingTrivia.Concat(endOfFile.LeadingTrivia)));
        }

        return updated;
    }

    private static bool IsCommentTrivia(SyntaxTrivia trivia)
        => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
            || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)
            || trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
            || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia);

    private static bool IsSystemCommandLineUsing(UsingDirectiveSyntax usingDirective)
    {
        var name = usingDirective.NamespaceOrType?.ToString() ?? string.Empty;
        var trimmed = name.Trim();

        if (trimmed.StartsWith("global::", StringComparison.Ordinal))
        {
            trimmed = trimmed.Substring("global::".Length);
        }

        return string.Equals(trimmed, "System.CommandLine", StringComparison.Ordinal)
            || trimmed.StartsWith("System.CommandLine.", StringComparison.Ordinal);
    }
}
