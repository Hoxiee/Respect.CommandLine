using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Respect.CommandLine.Analyzers;

/// <summary>
/// Converts the documented simple root-command program shape to Respect.CommandLine.
/// Anything outside that shape is left untouched so the analyzer remains diagnostic-only.
/// </summary>
internal static class SupportedProgramConverter
{
    private const string SystemCommandLineNamespace = "System.CommandLine";
    private const string RespectNamespace = "Respect.CommandLine";

    private static readonly CSharpParseOptions ParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);

    private static readonly HashSet<string> GetValueMethodNames = new(StringComparer.Ordinal)
    {
        "GetValue",
        "GetRequiredValue",
        "GetValueForOption",
        "GetValueForArgument",
    };

    internal static bool TryConvert(
        CompilationUnitSyntax unit,
        SemanticModel model,
        out string convertedSource)
    {
        convertedSource = string.Empty;

        if (unit.ContainsDirectives || unit.Members.Any(member => member is not GlobalStatementSyntax))
        {
            return false;
        }

        var statements = unit.Members
            .OfType<GlobalStatementSyntax>()
            .Select(global => global.Statement)
            .ToList();

        if (statements.Count < 3)
        {
            return false;
        }

        ILocalSymbol? rootSymbol = null;
        string? rootDescription = null;
        LambdaExpressionSyntax? actionLambda = null;
        var declared = new Dictionary<ISymbol, VariableInfo>(SymbolEqualityComparer.Default);
        var attached = new List<VariableInfo>();
        var attachedSymbols = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var sawFinal = false;
        var finalIsReturn = false;

        for (var index = 0; index < statements.Count; index++)
        {
            if (sawFinal)
            {
                return false;
            }

            var statement = statements[index];

            switch (statement)
            {
                case LocalDeclarationStatementSyntax local:
                    if (local.Declaration.Variables.Count != 1)
                    {
                        return false;
                    }

                    var declarator = local.Declaration.Variables[0];

                    if (declarator.Initializer?.Value is not BaseObjectCreationExpressionSyntax creation)
                    {
                        return false;
                    }

                    if (model.GetDeclaredSymbol(declarator) is not ILocalSymbol localSymbol)
                    {
                        return false;
                    }

                    var createdType = model.GetTypeInfo(creation).Type;

                    if (createdType is null)
                    {
                        return false;
                    }

                    if (IsSclType(createdType, "RootCommand"))
                    {
                        if (rootSymbol is not null
                            || !TryParseDescription(creation, out var description))
                        {
                            return false;
                        }

                        rootSymbol = localSymbol;
                        rootDescription = description;
                    }
                    else if (IsSclType(createdType, "Option"))
                    {
                        if (!TryParseVariable(creation, createdType, model, localSymbol, isOption: true, out var optionInfo))
                        {
                            return false;
                        }

                        declared.Add(localSymbol, optionInfo);
                    }
                    else if (IsSclType(createdType, "Argument"))
                    {
                        if (!TryParseVariable(creation, createdType, model, localSymbol, isOption: false, out var argumentInfo))
                        {
                            return false;
                        }

                        declared.Add(localSymbol, argumentInfo);
                    }
                    else
                    {
                        return false;
                    }

                    break;

                case ExpressionStatementSyntax expressionStatement:
                    if (expressionStatement.Expression is not InvocationExpressionSyntax invocation)
                    {
                        return false;
                    }

                    if (TryParseFinalInvocation(invocation, model, rootSymbol))
                    {
                        if (index != statements.Count - 1)
                        {
                            return false;
                        }

                        sawFinal = true;
                        break;
                    }

                    if (TryParseSetAction(invocation, model, rootSymbol, out var lambda))
                    {
                        if (actionLambda is not null)
                        {
                            return false;
                        }

                        actionLambda = lambda;
                        break;
                    }

                    if (TryParseAttachment(invocation, model, rootSymbol, declared, out var attachment))
                    {
                        if (!attachedSymbols.Add(attachment.Symbol))
                        {
                            return false;
                        }

                        attached.Add(attachment);
                        break;
                    }

                    return false;

                case ReturnStatementSyntax returnStatement:
                    if (returnStatement.Expression is not InvocationExpressionSyntax finalInvocation
                        || !TryParseFinalInvocation(finalInvocation, model, rootSymbol)
                        || index != statements.Count - 1)
                    {
                        return false;
                    }

                    sawFinal = true;
                    finalIsReturn = true;
                    break;

                default:
                    return false;
            }
        }

        if (rootSymbol is null
            || actionLambda is null
            || !sawFinal
            || declared.Count != attached.Count
            || declared.Keys.Any(symbol => !attachedSymbols.Contains(symbol)))
        {
            return false;
        }

        if (model.GetSymbolInfo(actionLambda).Symbol is not IMethodSymbol lambdaSymbol
            || lambdaSymbol.IsAsync)
        {
            return false;
        }

        var returnsVoid = lambdaSymbol.ReturnType.SpecialType == SpecialType.System_Void;
        var returnsInt = lambdaSymbol.ReturnType.SpecialType == SpecialType.System_Int32;

        if (!returnsVoid && !returnsInt)
        {
            return false;
        }

        var parameter = actionLambda switch
        {
            SimpleLambdaExpressionSyntax simple => simple.Parameter,
            ParenthesizedLambdaExpressionSyntax parenthesized when parenthesized.ParameterList.Parameters.Count == 1
                => parenthesized.ParameterList.Parameters[0],
            _ => null,
        };

        if (parameter is null
            || parameter.Modifiers.Count != 0
            || parameter.AttributeLists.Count != 0
            || parameter.Default is not null
            || model.GetDeclaredSymbol(parameter) is not IParameterSymbol parameterSymbol
            || parameterSymbol.RefKind != RefKind.None)
        {
            return false;
        }

        var body = actionLambda.Body;
        var contextName = ChooseContextName(body);
        var replacements = new Dictionary<InvocationExpressionSyntax, ExpressionSyntax>();

        foreach (var invocation in body.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>())
        {
            if (TryBuildGetValueReplacement(
                invocation,
                model,
                parameterSymbol,
                contextName,
                declared,
                out var replacement))
            {
                replacements[invocation] = replacement;
            }
            else if (IsParseResultValueInvocation(invocation, model))
            {
                return false;
            }
        }

        foreach (var name in body.DescendantNodesAndSelf().OfType<SimpleNameSyntax>())
        {
            var symbol = UnwrapAlias(model.GetSymbolInfo(name).Symbol);

            if (symbol is null)
            {
                continue;
            }

            var isParameter = SymbolEqualityComparer.Default.Equals(symbol, parameterSymbol);
            var isDeclared = SymbolEqualityComparer.Default.Equals(symbol, rootSymbol)
                || declared.ContainsKey(symbol);
            var isScl = IsSystemCommandLineSymbol(symbol);

            if (!isParameter && !isDeclared && !isScl)
            {
                continue;
            }

            if (IsInsideReplacement(name, replacements.Keys))
            {
                continue;
            }

            return false;
        }

        var rewrittenBody = body.ReplaceNodes(
            replacements.Keys,
            (original, _) => replacements[original].WithTriviaFrom(original));

        string handlerBodyText;

        if (rewrittenBody is BlockSyntax block)
        {
            if (returnsVoid)
            {
                var returns = block.DescendantNodes()
                    .OfType<ReturnStatementSyntax>()
                    .Where(returnStatement => returnStatement.Expression is null
                        && BelongsToLambda(returnStatement, block))
                    .ToList();

                if (returns.Count > 0)
                {
                    block = block.ReplaceNodes(
                        returns,
                        (original, _) => SyntaxFactory.ParseStatement("return 0;").WithTriviaFrom(original));
                }

                if (block.Statements.Count == 0
                    || !IsTerminatingStatement(block.Statements[block.Statements.Count - 1]))
                {
                    block = block.AddStatements(SyntaxFactory.ParseStatement("return 0;"));
                }
            }

            handlerBodyText = block.ToFullString();
        }
        else if (rewrittenBody is ExpressionSyntax expression)
        {
            if (returnsVoid)
            {
                handlerBodyText = "{ " + expression.ToFullString() + "; return 0; }";
            }
            else
            {
                handlerBodyText = expression.ToFullString();
            }
        }
        else
        {
            return false;
        }

        var builder = new StringBuilder();
        var renderedUsings = new List<string>();
        var removedUsingComments = new StringBuilder();
        var hasRespectUsing = false;
        var firstUsing = unit.Usings.FirstOrDefault();

        foreach (var usingDirective in unit.Usings)
        {
            var targetName = StripGlobalPrefix(usingDirective.NamespaceOrType.ToString());

            if (IsSystemCommandLineNamespaceName(targetName))
            {
                if (!ReferenceEquals(usingDirective, firstUsing))
                {
                    AppendCommentTrivia(removedUsingComments, usingDirective.GetLeadingTrivia());
                }

                AppendCommentTrivia(removedUsingComments, usingDirective.GetTrailingTrivia());
                continue;
            }

            if (usingDirective.Alias is null
                && usingDirective.StaticKeyword.IsKind(SyntaxKind.None)
                && string.Equals(targetName, RespectNamespace, StringComparison.Ordinal))
            {
                hasRespectUsing = true;
            }

            // File-leading trivia is emitted once as the header; keep comments on preserved
            // usings (leading lines and same-line trailing comments) attached to them.
            var usingText = ReferenceEquals(usingDirective, firstUsing)
                ? usingDirective.WithoutLeadingTrivia().ToFullString()
                : usingDirective.ToFullString();
            renderedUsings.Add(usingText);
        }

        var extraComments = new StringBuilder();
        CollectTopLevelComments(unit, actionLambda, extraComments);

        var headerText = unit.GetLeadingTrivia().ToFullString();

        if (headerText.Length > 0)
        {
            builder.Append(headerText);
            EnsureTrailingLineBreak(builder);
        }

        builder.Append(removedUsingComments);

        if (!hasRespectUsing)
        {
            builder.Append("using ").Append(RespectNamespace).AppendLine(";");
        }

        foreach (var usingText in renderedUsings)
        {
            builder.Append(usingText);
            EnsureTrailingLineBreak(builder);
        }

        if (extraComments.Length > 0)
        {
            builder.Append(extraComments);
            EnsureTrailingLineBreak(builder);
        }

        builder.AppendLine();
        builder.Append("var app = StaticCommandLineApplication.Create(\"app\")");

        if (rootDescription is not null)
        {
            builder.Append(".Summary(").Append(Quote(rootDescription)).Append(')');
        }

        builder.AppendLine();
        builder.Append("    .Command(\"app.run\", ");

        if (attached.Count == 0)
        {
            builder.Append("command => { }");
        }
        else
        {
            builder.Append("command => command");

            foreach (var variable in attached)
            {
                builder.AppendLine();
                builder.Append("        ").Append(BuildMemberCall(variable));
            }
        }

        builder.AppendLine(",");
        builder.Append("        ").Append(contextName).Append(" => ").Append(handlerBodyText);
        builder.AppendLine(")");
        builder.AppendLine("    .Build();");
        builder.Append(finalIsReturn ? "return await app.RunAsync(args);" : "await app.RunAsync(args);");

        var generated = builder.ToString();
        var parsed = SyntaxFactory.ParseCompilationUnit(generated, options: ParseOptions);

        if (parsed.ContainsDiagnostics)
        {
            return false;
        }

        convertedSource = generated;
        return true;
    }

    private static void CollectTopLevelComments(
        CompilationUnitSyntax unit,
        LambdaExpressionSyntax actionLambda,
        StringBuilder builder)
    {
        var firstToken = true;

        foreach (var token in unit.DescendantTokens())
        {
            var isFirstToken = firstToken;
            firstToken = false;

            if (IsInsideUsingDirective(token) || token.Span.IntersectsWith(actionLambda.Span))
            {
                continue;
            }

            // The first token's leading trivia is the file header, emitted separately.
            if (!isFirstToken)
            {
                AppendCommentTrivia(builder, token.LeadingTrivia);
            }

            AppendCommentTrivia(builder, token.TrailingTrivia);
        }
    }

    private static bool IsInsideUsingDirective(SyntaxToken token)
    {
        for (var node = token.Parent; node is not null; node = node.Parent)
        {
            if (node is UsingDirectiveSyntax)
            {
                return true;
            }
        }

        return false;
    }

    private static void AppendCommentTrivia(StringBuilder builder, SyntaxTriviaList triviaList)
    {
        foreach (var trivia in triviaList)
        {
            if (IsCommentTrivia(trivia))
            {
                builder.Append(trivia.ToFullString());
                EnsureTrailingLineBreak(builder);
            }
        }
    }

    private static bool IsCommentTrivia(SyntaxTrivia trivia)
        => trivia.IsKind(SyntaxKind.SingleLineCommentTrivia)
            || trivia.IsKind(SyntaxKind.MultiLineCommentTrivia)
            || trivia.IsKind(SyntaxKind.SingleLineDocumentationCommentTrivia)
            || trivia.IsKind(SyntaxKind.MultiLineDocumentationCommentTrivia);

    private static void EnsureTrailingLineBreak(StringBuilder builder)
    {
        if (builder.Length == 0)
        {
            return;
        }

        var last = builder[builder.Length - 1];

        if (last != '\n' && last != '\r')
        {
            builder.AppendLine();
        }
    }

    private static bool TryParseVariable(
        BaseObjectCreationExpressionSyntax creation,
        ITypeSymbol createdType,
        SemanticModel model,
        ILocalSymbol symbol,
        bool isOption,
        out VariableInfo info)
    {
        info = null!;

        if (createdType is not INamedTypeSymbol named
            || named.TypeArguments.Length != 1
            || !TryMapValueType(named.TypeArguments[0], out var valueTypeRef, out var valueTypeName)
            || creation.ArgumentList is null)
        {
            return false;
        }

        var arguments = creation.ArgumentList.Arguments;

        if (arguments.Count == 0
            || arguments.Any(argument => argument.NameColon is not null)
            || !TryGetStringLiteral(arguments[0].Expression, out var rawName))
        {
            return false;
        }

        if (isOption)
        {
            if (!rawName.StartsWith("--", StringComparison.Ordinal))
            {
                return false;
            }

            var name = rawName.Substring(2);

            if (!IsValidRespectName(name))
            {
                return false;
            }

            var option = new VariableInfo(symbol, name, isOption: true, valueTypeRef, valueTypeName);

            for (var index = 1; index < arguments.Count; index++)
            {
                if (!TryGetStringLiteral(arguments[index].Expression, out var alias))
                {
                    return false;
                }

                if (alias.StartsWith("--", StringComparison.Ordinal))
                {
                    var longAlias = alias.Substring(2);

                    if (!IsValidRespectName(longAlias))
                    {
                        return false;
                    }

                    option.Aliases.Add(longAlias);
                }
                else if (alias.Length == 2
                    && alias[0] == '-'
                    && IsAsciiLetterOrDigit(alias[1])
                    && option.ShortName is null)
                {
                    option.ShortName = alias[1];
                }
                else
                {
                    return false;
                }
            }

            if (creation.Initializer is not null
                && !TryApplyOptionInitializer(creation.Initializer, model, option))
            {
                return false;
            }

            info = option;
            return true;
        }

        if (arguments.Count != 1 || !IsValidRespectName(rawName))
        {
            return false;
        }

        var argument = new VariableInfo(symbol, rawName, isOption: false, valueTypeRef, valueTypeName);

        if (creation.Initializer is not null
            && !TryApplyArgumentInitializer(creation.Initializer, model, argument))
        {
            return false;
        }

        info = argument;
        return true;
    }

    private static bool TryApplyOptionInitializer(
        InitializerExpressionSyntax initializer,
        SemanticModel model,
        VariableInfo option)
    {
        if (!initializer.IsKind(SyntaxKind.ObjectInitializerExpression))
        {
            return false;
        }

        foreach (var expression in initializer.Expressions)
        {
            if (expression is not AssignmentExpressionSyntax assignment
                || assignment.Left is not IdentifierNameSyntax left)
            {
                return false;
            }

            var propertyName = left.Identifier.ValueText;

            switch (propertyName)
            {
                case "Description":
                    if (option.Description is not null
                        || !TryGetStringLiteral(assignment.Right, out var description))
                    {
                        return false;
                    }

                    option.Description = description;
                    break;

                case "Required":
                case "IsRequired":
                    if (!TryGetBoolLiteral(assignment.Right, out var required) || option.Required)
                    {
                        return false;
                    }

                    option.Required = required;
                    break;

                case "Recursive":
                    if (!TryGetBoolLiteral(assignment.Right, out var recursive) || option.Recursive)
                    {
                        return false;
                    }

                    option.Recursive = recursive;
                    break;

                default:
                    // Includes Arity, default value factories, validators, and completion hooks;
                    // those need a design decision and stay diagnostic-only.
                    return false;
            }
        }

        return true;
    }

    private static bool TryApplyArgumentInitializer(
        InitializerExpressionSyntax initializer,
        SemanticModel model,
        VariableInfo argument)
    {
        if (!initializer.IsKind(SyntaxKind.ObjectInitializerExpression))
        {
            return false;
        }

        foreach (var expression in initializer.Expressions)
        {
            if (expression is not AssignmentExpressionSyntax assignment
                || assignment.Left is not IdentifierNameSyntax left)
            {
                return false;
            }

            switch (left.Identifier.ValueText)
            {
                case "Description":
                    if (argument.Description is not null
                        || !TryGetStringLiteral(assignment.Right, out var description))
                    {
                        return false;
                    }

                    argument.Description = description;
                    break;

                case "Arity":
                    if (argument.ArityCall is not null
                        || !TryMapArgumentArity(assignment.Right, model, out var arityCall))
                    {
                        return false;
                    }

                    argument.ArityCall = arityCall;
                    break;

                default:
                    return false;
            }
        }

        return true;
    }

    private static bool TryMapArgumentArity(
        ExpressionSyntax expression,
        SemanticModel model,
        out string? arityCall)
    {
        arityCall = null;

        var symbol = UnwrapAlias(model.GetSymbolInfo(expression).Symbol);
        var containingType = symbol is IFieldSymbol field ? field.ContainingType
            : symbol is IPropertySymbol property ? property.ContainingType
            : null;

        if (symbol is null
            || !IsSclType(containingType, "ArgumentArity"))
        {
            return false;
        }

        switch (symbol.Name)
        {
            case "ExactlyOne":
                return true;

            case "ZeroOrOne":
                arityCall = "Optional()";
                return true;

            case "ZeroOrMore":
                arityCall = "Many(0)";
                return true;

            case "OneOrMore":
                arityCall = "Many(1)";
                return true;

            default:
                return false;
        }
    }

    private static bool TryParseDescription(
        BaseObjectCreationExpressionSyntax creation,
        out string? description)
    {
        description = null;

        if (creation.ArgumentList is null || creation.ArgumentList.Arguments.Count == 0)
        {
            return creation.Initializer is null;
        }

        if (creation.ArgumentList.Arguments.Count != 1
            || creation.ArgumentList.Arguments[0].NameColon is not null
            || !TryGetStringLiteral(creation.ArgumentList.Arguments[0].Expression, out var literal)
            || creation.Initializer is not null)
        {
            return false;
        }

        description = literal;
        return true;
    }

    private static bool TryParseSetAction(
        InvocationExpressionSyntax invocation,
        SemanticModel model,
        ILocalSymbol? rootSymbol,
        out LambdaExpressionSyntax lambda)
    {
        lambda = null!;

        if (rootSymbol is null
            || invocation.Expression is not MemberAccessExpressionSyntax memberAccess
            || !string.Equals(memberAccess.Name.Identifier.ValueText, "SetAction", StringComparison.Ordinal)
            || model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method
            || !IsSystemCommandLineSymbol(method)
            || !SymbolEquals(model.GetSymbolInfo(memberAccess.Expression).Symbol, rootSymbol)
            || invocation.ArgumentList.Arguments.Count != 1
            || invocation.ArgumentList.Arguments[0].Expression is not LambdaExpressionSyntax lambdaExpression)
        {
            return false;
        }

        lambda = lambdaExpression;
        return true;
    }

    private static bool TryParseAttachment(
        InvocationExpressionSyntax invocation,
        SemanticModel model,
        ILocalSymbol? rootSymbol,
        Dictionary<ISymbol, VariableInfo> declared,
        out VariableInfo info)
    {
        info = null!;

        if (rootSymbol is null
            || invocation.Expression is not MemberAccessExpressionSyntax memberAccess
            || invocation.ArgumentList.Arguments.Count != 1
            || invocation.ArgumentList.Arguments[0].NameColon is not null
            || TryGetIdentifier(invocation.ArgumentList.Arguments[0].Expression) is not { } identifier)
        {
            return false;
        }

        var argumentSymbol = UnwrapAlias(model.GetSymbolInfo(identifier).Symbol);

        if (argumentSymbol is not ILocalSymbol
            || !declared.TryGetValue(argumentSymbol, out var variable))
        {
            return false;
        }

        var method = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;

        if (method is null || !IsSystemCommandLineSymbol(method))
        {
            return false;
        }

        switch (method.Name)
        {
            case "AddOption":
                if (!variable.IsOption || !SymbolEquals(model.GetSymbolInfo(memberAccess.Expression).Symbol, rootSymbol))
                {
                    return false;
                }

                info = variable;
                return true;

            case "AddArgument":
                if (variable.IsOption || !SymbolEquals(model.GetSymbolInfo(memberAccess.Expression).Symbol, rootSymbol))
                {
                    return false;
                }

                info = variable;
                return true;

            case "Add":
                if (SymbolEquals(model.GetSymbolInfo(memberAccess.Expression).Symbol, rootSymbol))
                {
                    info = variable;
                    return true;
                }

                if (memberAccess.Expression is MemberAccessExpressionSyntax collection
                    && SymbolEquals(model.GetSymbolInfo(collection.Expression).Symbol, rootSymbol)
                    && model.GetSymbolInfo(collection).Symbol is IPropertySymbol property)
                {
                    if (property.Name == "Options" && variable.IsOption)
                    {
                        info = variable;
                        return true;
                    }

                    if (property.Name == "Arguments" && !variable.IsOption)
                    {
                        info = variable;
                        return true;
                    }
                }

                return false;

            default:
                return false;
        }
    }

    private static bool TryParseFinalInvocation(
        InvocationExpressionSyntax invocation,
        SemanticModel model,
        ILocalSymbol? rootSymbol)
    {
        if (rootSymbol is null
            || invocation.Expression is not MemberAccessExpressionSyntax invokeAccess
            || !string.Equals(invokeAccess.Name.Identifier.ValueText, "Invoke", StringComparison.Ordinal)
            || invocation.ArgumentList.Arguments.Count != 0
            || invokeAccess.Expression is not InvocationExpressionSyntax parseInvocation
            || parseInvocation.Expression is not MemberAccessExpressionSyntax parseAccess
            || !string.Equals(parseAccess.Name.Identifier.ValueText, "Parse", StringComparison.Ordinal)
            || parseInvocation.ArgumentList.Arguments.Count != 1
            || parseInvocation.ArgumentList.Arguments[0].NameColon is not null
            || TryGetIdentifier(parseInvocation.ArgumentList.Arguments[0].Expression) is not { } args
            || !string.Equals(args.Identifier.ValueText, "args", StringComparison.Ordinal)
            || !SymbolEquals(model.GetSymbolInfo(parseAccess.Expression).Symbol, rootSymbol))
        {
            return false;
        }

        return true;
    }

    private static bool TryBuildGetValueReplacement(
        InvocationExpressionSyntax invocation,
        SemanticModel model,
        IParameterSymbol lambdaParameter,
        string contextName,
        Dictionary<ISymbol, VariableInfo> declared,
        out ExpressionSyntax replacement)
    {
        replacement = null!;

        if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method
            || !IsParseResultType(method.ContainingType)
            || !GetValueMethodNames.Contains(method.Name)
            || invocation.Expression is not MemberAccessExpressionSyntax memberAccess
            || !IsParameterReceiver(memberAccess.Expression, model, lambdaParameter)
            || invocation.ArgumentList.Arguments.Count != 1
            || invocation.ArgumentList.Arguments[0].NameColon is not null)
        {
            return false;
        }

        var argumentExpression = invocation.ArgumentList.Arguments[0].Expression;
        VariableInfo? variable;

        if (TryGetStringLiteral(argumentExpression, out var literal))
        {
            if (!TryResolveStringKey(literal, declared, out variable))
            {
                return false;
            }
        }
        else if (UnwrapAlias(model.GetSymbolInfo(argumentExpression).Symbol) is ILocalSymbol local
            && declared.TryGetValue(local, out variable))
        {
            // Variable-based lookups always use the declaration's primary bare name, which is
            // what VariableInfo.Name stores; the C# variable name is irrelevant.
        }
        else
        {
            return false;
        }

        if (model.GetTypeInfo(invocation).Type is not { } resultType
            || !TryMapGetValueTypeName(resultType, out var typeName)
            || !string.Equals(typeName, variable.ValueTypeName, StringComparison.Ordinal))
        {
            return false;
        }

        var respectMethod = string.Equals(method.Name, "GetRequiredValue", StringComparison.Ordinal)
            ? "GetValue"
            : "GetValueOrDefault";

        replacement = SyntaxFactory.ParseExpression(
            contextName + ".Values." + respectMethod + "<" + typeName + ">(" + Quote(variable.Name) + ")");

        return true;
    }

    private static bool TryResolveStringKey(
        string literal,
        Dictionary<ISymbol, VariableInfo> declared,
        out VariableInfo variable)
    {
        variable = null!;

        if (literal.Length == 0)
        {
            return false;
        }

        VariableInfo? match = null;

        foreach (var candidate in declared.Values)
        {
            if (!MatchesStringKey(candidate, literal))
            {
                continue;
            }

            if (match is not null && !SymbolEquals(match.Symbol, candidate.Symbol))
            {
                return false;
            }

            match = candidate;
        }

        if (match is null)
        {
            return false;
        }

        variable = match;
        return true;
    }

    private static bool MatchesStringKey(VariableInfo variable, string literal)
    {
        if (variable.IsOption)
        {
            if (string.Equals(literal, "--" + variable.Name, StringComparison.Ordinal)
                || string.Equals(literal, variable.Name, StringComparison.Ordinal))
            {
                return true;
            }

            if (variable.ShortName is { } shortName
                && string.Equals(literal, "-" + shortName, StringComparison.Ordinal))
            {
                return true;
            }

            foreach (var alias in variable.Aliases)
            {
                if (string.Equals(literal, "--" + alias, StringComparison.Ordinal)
                    || string.Equals(literal, alias, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        return string.Equals(literal, variable.Name, StringComparison.Ordinal);
    }

    private static bool IsParseResultValueInvocation(
        InvocationExpressionSyntax invocation,
        SemanticModel model)
    {
        if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol method
            || !IsParseResultType(method.ContainingType)
            || !GetValueMethodNames.Contains(method.Name))
        {
            return false;
        }

        return invocation.Expression is MemberAccessExpressionSyntax memberAccess
            && memberAccess.Expression is IdentifierNameSyntax;
    }

    private static bool IsParameterReceiver(
        ExpressionSyntax expression,
        SemanticModel model,
        IParameterSymbol parameter)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        return SymbolEquals(model.GetSymbolInfo(expression).Symbol, parameter);
    }

    private static bool IsInsideReplacement(
        SyntaxNode node,
        IEnumerable<InvocationExpressionSyntax> replacements)
    {
        foreach (var replacement in replacements)
        {
            if (replacement.Span.Contains(node.Span))
            {
                return true;
            }
        }

        return false;
    }

    private static bool BelongsToLambda(ReturnStatementSyntax returnStatement, BlockSyntax block)
    {
        for (var current = returnStatement.Parent; current is not null; current = current.Parent)
        {
            if (current == block)
            {
                return true;
            }

            if (current is AnonymousFunctionExpressionSyntax || current is LocalFunctionStatementSyntax)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsTerminatingStatement(StatementSyntax statement)
        => statement is ReturnStatementSyntax || statement is ThrowStatementSyntax;

    private static string ChooseContextName(SyntaxNode body)
    {
        var usedNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var token in body.DescendantTokens())
        {
            if (token.IsKind(SyntaxKind.IdentifierToken))
            {
                usedNames.Add(token.ValueText);
            }
        }

        var candidate = "context";

        if (!usedNames.Contains(candidate))
        {
            return candidate;
        }

        candidate = "ctx";

        if (!usedNames.Contains(candidate))
        {
            return candidate;
        }

        for (var suffix = 1; ; suffix++)
        {
            candidate = "commandContext" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);

            if (!usedNames.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private static string BuildMemberCall(VariableInfo variable)
    {
        var builder = new StringBuilder();

        if (variable.IsOption)
        {
            builder.Append(".Option(").Append(Quote(variable.Name)).Append(", option => option");

            if (variable.ShortName is { } shortName)
            {
                builder.Append(".Short('").Append(shortName).Append("')");
            }

            foreach (var alias in variable.Aliases)
            {
                builder.Append(".Alias(").Append(Quote(alias)).Append(')');
            }

            if (!string.Equals(variable.ValueTypeRef, "Boolean", StringComparison.Ordinal))
            {
                builder.Append(".Takes(ValueTypeRef.").Append(variable.ValueTypeRef).Append(')');
            }

            if (variable.Description is not null)
            {
                builder.Append(".Summary(").Append(Quote(variable.Description)).Append(')');
            }

            if (variable.Required)
            {
                builder.Append(".Required()");
            }

            if (variable.Recursive)
            {
                builder.Append(".Recursive()");
            }

            builder.Append(')');
        }
        else
        {
            builder.Append(".Argument(").Append(Quote(variable.Name)).Append(", argument => argument")
                .Append(".OfType(ValueTypeRef.").Append(variable.ValueTypeRef).Append(')');

            if (variable.ArityCall is not null)
            {
                builder.Append('.').Append(variable.ArityCall);
            }

            if (variable.Description is not null)
            {
                builder.Append(".Summary(").Append(Quote(variable.Description)).Append(')');
            }

            builder.Append(')');
        }

        return builder.ToString();
    }

    private static bool TryMapValueType(
        ITypeSymbol type,
        out string valueTypeRef,
        out string typeName)
    {
        valueTypeRef = string.Empty;
        typeName = string.Empty;

        if (type is not INamedTypeSymbol named || named.ContainingType is not null)
        {
            return false;
        }

        switch (named.SpecialType)
        {
            case SpecialType.System_String:
                valueTypeRef = "String";
                typeName = "string";
                return true;

            case SpecialType.System_Boolean:
                valueTypeRef = "Boolean";
                typeName = "bool";
                return true;

            case SpecialType.System_Char:
                valueTypeRef = "Char";
                typeName = "char";
                return true;

            case SpecialType.System_SByte:
                valueTypeRef = "SByte";
                typeName = "sbyte";
                return true;

            case SpecialType.System_Byte:
                valueTypeRef = "Byte";
                typeName = "byte";
                return true;

            case SpecialType.System_Int16:
                valueTypeRef = "Int16";
                typeName = "short";
                return true;

            case SpecialType.System_UInt16:
                valueTypeRef = "UInt16";
                typeName = "ushort";
                return true;

            case SpecialType.System_Int32:
                valueTypeRef = "Int32";
                typeName = "int";
                return true;

            case SpecialType.System_UInt32:
                valueTypeRef = "UInt32";
                typeName = "uint";
                return true;

            case SpecialType.System_Int64:
                valueTypeRef = "Int64";
                typeName = "long";
                return true;

            case SpecialType.System_UInt64:
                valueTypeRef = "UInt64";
                typeName = "ulong";
                return true;

            case SpecialType.System_Single:
                valueTypeRef = "Single";
                typeName = "float";
                return true;

            case SpecialType.System_Double:
                valueTypeRef = "Double";
                typeName = "double";
                return true;

            case SpecialType.System_Decimal:
                valueTypeRef = "Decimal";
                typeName = "decimal";
                return true;
        }

        if (!string.Equals(named.ContainingNamespace?.ToDisplayString(), "System", StringComparison.Ordinal))
        {
            return false;
        }

        switch (named.Name)
        {
            case "Guid":
                valueTypeRef = "Guid";
                typeName = "global::System.Guid";
                return true;

            case "Uri":
                valueTypeRef = "Uri";
                typeName = "global::System.Uri";
                return true;

            case "Version":
                valueTypeRef = "Version";
                typeName = "global::System.Version";
                return true;

            case "TimeSpan":
                valueTypeRef = "TimeSpan";
                typeName = "global::System.TimeSpan";
                return true;

            case "DateTimeOffset":
                valueTypeRef = "DateTimeOffset";
                typeName = "global::System.DateTimeOffset";
                return true;

            case "DateOnly":
                valueTypeRef = "DateOnly";
                typeName = "global::System.DateOnly";
                return true;

            case "TimeOnly":
                valueTypeRef = "TimeOnly";
                typeName = "global::System.TimeOnly";
                return true;

            default:
                return false;
        }
    }

    private static bool TryMapGetValueTypeName(ITypeSymbol type, out string typeName)
    {
        if (TryMapValueType(type, out _, out typeName))
        {
            return true;
        }

        switch (type.SpecialType)
        {
            case SpecialType.System_String:
                typeName = "string";
                return true;

            case SpecialType.System_Boolean:
                typeName = "bool";
                return true;

            case SpecialType.System_Int32:
                typeName = "int";
                return true;

            case SpecialType.System_Int64:
                typeName = "long";
                return true;

            case SpecialType.System_Double:
                typeName = "double";
                return true;

            default:
                typeName = string.Empty;
                return false;
        }
    }

    private static bool TryGetStringLiteral(ExpressionSyntax expression, out string value)
    {
        value = string.Empty;

        if (expression is LiteralExpressionSyntax literal
            && literal.IsKind(SyntaxKind.StringLiteralExpression))
        {
            value = literal.Token.ValueText;
            return true;
        }

        return false;
    }

    private static bool TryGetBoolLiteral(ExpressionSyntax expression, out bool value)
    {
        if (expression is LiteralExpressionSyntax literal)
        {
            if (literal.IsKind(SyntaxKind.TrueLiteralExpression))
            {
                value = true;
                return true;
            }

            if (literal.IsKind(SyntaxKind.FalseLiteralExpression))
            {
                value = false;
                return true;
            }
        }

        value = false;
        return false;
    }

    private static IdentifierNameSyntax? TryGetIdentifier(ExpressionSyntax expression)
        => expression as IdentifierNameSyntax;

    private static bool IsValidRespectName(string name)
    {
        if (name.Length == 0)
        {
            return false;
        }

        for (var index = 0; index < name.Length; index++)
        {
            var character = name[index];

            if (character >= 'a' && character <= 'z')
            {
                continue;
            }

            if (character >= '0' && character <= '9')
            {
                continue;
            }

            if (character == '-' && index > 0)
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool IsAsciiLetterOrDigit(char character)
        => (character >= 'a' && character <= 'z')
            || (character >= 'A' && character <= 'Z')
            || (character >= '0' && character <= '9');

    private static bool IsSclType(ITypeSymbol? type, string metadataName)
        => type is INamedTypeSymbol named
            && string.Equals(named.OriginalDefinition.Name, metadataName, StringComparison.Ordinal)
            && IsSystemCommandLineSymbol(named);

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

    private static bool IsSystemCommandLineSymbol(ISymbol symbol)
    {
        var containingType = symbol as INamedTypeSymbol ?? symbol.ContainingType;

        if (containingType is not null)
        {
            return IsSystemCommandLineNamespace(containingType.ContainingNamespace?.ToDisplayString());
        }

        return IsSystemCommandLineNamespace(symbol.ContainingNamespace?.ToDisplayString());
    }

    private static bool IsSystemCommandLineNamespace(string? ns)
        => ns is not null
            && (string.Equals(ns, SystemCommandLineNamespace, StringComparison.Ordinal)
                || ns.StartsWith(SystemCommandLineNamespace + ".", StringComparison.Ordinal));

    private static bool IsSystemCommandLineNamespaceName(string name)
        => string.Equals(name, SystemCommandLineNamespace, StringComparison.Ordinal)
            || name.StartsWith(SystemCommandLineNamespace + ".", StringComparison.Ordinal);

    private static string StripGlobalPrefix(string name)
    {
        var trimmed = name.Trim();

        return trimmed.StartsWith("global::", StringComparison.Ordinal)
            ? trimmed.Substring("global::".Length)
            : trimmed;
    }

    private static ISymbol? UnwrapAlias(ISymbol? symbol)
        => symbol is IAliasSymbol alias ? alias.Target : symbol;

    private static bool SymbolEquals(ISymbol? left, ISymbol? right)
        => left is not null
            && right is not null
            && SymbolEqualityComparer.Default.Equals(UnwrapAlias(left), right);

    private static string Quote(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');

        foreach (var character in value)
        {
            switch (character)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;

                case '"':
                    builder.Append("\\\"");
                    break;

                case '\r':
                    builder.Append("\\r");
                    break;

                case '\n':
                    builder.Append("\\n");
                    break;

                case '\t':
                    builder.Append("\\t");
                    break;

                default:
                    builder.Append(character);
                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    private sealed class VariableInfo
    {
        internal VariableInfo(
            ILocalSymbol symbol,
            string name,
            bool isOption,
            string valueTypeRef,
            string valueTypeName)
        {
            Symbol = symbol;
            Name = name;
            IsOption = isOption;
            ValueTypeRef = valueTypeRef;
            ValueTypeName = valueTypeName;
        }

        internal ILocalSymbol Symbol { get; }

        internal string Name { get; }

        internal bool IsOption { get; }

        internal string ValueTypeRef { get; }

        internal string ValueTypeName { get; }

        internal string? Description { get; set; }

        internal char? ShortName { get; set; }

        internal List<string> Aliases { get; } = new();

        internal bool Required { get; set; }

        internal bool Recursive { get; set; }

        internal string? ArityCall { get; set; }
    }
}
