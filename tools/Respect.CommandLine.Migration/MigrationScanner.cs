using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Respect.CommandLine.Migration;

internal static class MigrationScanner
{
    internal const long MaxFileBytes = 16 * 1024 * 1024;

    private const int MaxSnippetLength = 140;
    private const int SnippetSourceLength = MaxSnippetLength * 4;

    private static readonly CSharpParseOptions ParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);

    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin",
        "obj",
        ".git",
        ".vs",
        "node_modules",
        "artifacts",
        "TestResults",
    };

    internal static MigrationReport Scan(string targetPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        cancellationToken.ThrowIfCancellationRequested();

        var fullTarget = Path.GetFullPath(targetPath);
        var isFile = File.Exists(fullTarget);
        var isDirectory = Directory.Exists(fullTarget);

        if (!isFile && !isDirectory)
        {
            throw new FileNotFoundException($"Path not found: '{targetPath}'.", fullTarget);
        }

        if ((File.GetAttributes(fullTarget) & FileAttributes.ReparsePoint) != 0)
        {
            throw new IOException($"Refusing to scan a symbolic link or reparse point: '{targetPath}'.");
        }

        var rootDirectory = isFile
            ? Path.GetDirectoryName(fullTarget) ?? Directory.GetCurrentDirectory()
            : fullTarget;
        var files = new List<string>();

        if (isFile)
        {
            if (!string.Equals(Path.GetExtension(fullTarget), ".cs", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Target file is not a C# source file: '{targetPath}'.", nameof(targetPath));
            }

            files.Add(fullTarget);
        }
        else
        {
            CollectFiles(fullTarget, files, cancellationToken);
        }

        files.Sort(StringComparer.Ordinal);

        var findings = ImmutableArray.CreateBuilder<MigrationFinding>();
        var skippedFiles = ImmutableArray.CreateBuilder<MigrationSkippedFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var filesScanned = 0;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = isFile
                ? Path.GetFileName(file)
                : Path.GetRelativePath(rootDirectory, file).Replace('\\', '/');

            try
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                {
                    if (isFile)
                    {
                        throw new IOException($"Refusing to scan a symbolic link or reparse point: '{targetPath}'.");
                    }

                    skippedFiles.Add(new MigrationSkippedFile(relativePath, "symbolic link or reparse point"));
                    continue;
                }

                var fileInfo = new FileInfo(file);

                if (fileInfo.Length > MaxFileBytes)
                {
                    var reason = $"file exceeds {MaxFileBytes / (1024 * 1024)} MiB limit";

                    if (isFile)
                    {
                        throw new IOException(reason);
                    }

                    skippedFiles.Add(new MigrationSkippedFile(relativePath, reason));
                    continue;
                }

                var source = ReadSource(file, cancellationToken);
                var sourceText = SourceText.From(source, Encoding.UTF8);
                var tree = CSharpSyntaxTree.ParseText(
                    sourceText,
                    ParseOptions,
                    path: file,
                    cancellationToken: cancellationToken);
                var root = tree.GetRoot(cancellationToken) as CompilationUnitSyntax;

                filesScanned++;

                if (root is not null)
                {
                    ScanFile(root, relativePath, seen, findings, sourceText);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException
                or UnauthorizedAccessException
                or NotSupportedException)
            {
                if (isFile)
                {
                    throw new IOException($"Cannot read '{targetPath}': {exception.Message}", exception);
                }

                skippedFiles.Add(new MigrationSkippedFile(relativePath, exception.Message));
            }
        }

        var ordered = findings
            .OrderBy(finding => finding.File, StringComparer.Ordinal)
            .ThenBy(finding => finding.Line)
            .ThenBy(finding => finding.Column)
            .ThenBy(finding => finding.RuleId, StringComparer.Ordinal)
            .ThenBy(finding => finding.Construct, StringComparer.Ordinal)
            .ToImmutableArray();

        return new MigrationReport(
            targetPath,
            filesScanned,
            ordered,
            skippedFiles
                .OrderBy(skipped => skipped.File, StringComparer.Ordinal)
                .ThenBy(skipped => skipped.Reason, StringComparer.Ordinal)
                .ToImmutableArray());
    }

    private static string ReadSource(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            FileOptions.SequentialScan);

        if (stream.CanSeek && stream.Length > MaxFileBytes)
        {
            throw new IOException($"file exceeds {MaxFileBytes / (1024 * 1024)} MiB limit");
        }

        using var reader = new StreamReader(
            stream,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 4096);

        var builder = new StringBuilder();
        var buffer = new char[4096];

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = reader.Read(buffer, 0, buffer.Length);

            if (read == 0)
            {
                break;
            }

            if (builder.Length + read > MaxFileBytes)
            {
                throw new IOException($"file exceeds {MaxFileBytes / (1024 * 1024)} MiB limit");
            }

            builder.Append(buffer, 0, read);
        }

        return builder.ToString();
    }

    private static void CollectFiles(string directory, List<string> files, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (string.Equals(Path.GetExtension(file), ".cs", StringComparison.OrdinalIgnoreCase))
                {
                    files.Add(file);
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        string[] subdirectories;

        try
        {
            subdirectories = Directory.GetDirectories(directory);
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        Array.Sort(subdirectories, StringComparer.Ordinal);

        foreach (var subdirectory in subdirectories)
        {
            if (ExcludedDirectoryNames.Contains(Path.GetFileName(subdirectory)))
            {
                continue;
            }

            try
            {
                if ((File.GetAttributes(subdirectory) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }

            CollectFiles(subdirectory, files, cancellationToken);
        }
    }

    private static void ScanFile(
        CompilationUnitSyntax root,
        string file,
        HashSet<string> seen,
        ImmutableArray<MigrationFinding>.Builder findings,
        SourceText sourceText)
    {
        if (!ReferencesSystemCommandLine(root))
        {
            return;
        }

        var symbols = CollectSymbols(root);

        void Add(
            string ruleId,
            string construct,
            MigrationSeverity severity,
            SyntaxNode node,
            string respectEquivalent,
            string note)
        {
            var start = node.GetLocation().GetLineSpan().StartLinePosition;
            var line = start.Line + 1;
            var column = start.Character + 1;

            if (!seen.Add($"{file}|{line}|{column}|{ruleId}|{construct}"))
            {
                return;
            }

            findings.Add(new MigrationFinding(
                ruleId,
                construct,
                severity,
                file,
                line,
                column,
                Snippet(node, sourceText),
                respectEquivalent,
                note));
        }

        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case ObjectCreationExpressionSyntax creation:
                    ScanCreation(SimpleTypeName(creation.Type), creation, Add);
                    break;

                case ImplicitObjectCreationExpressionSyntax implicitCreation:
                    ScanCreation(TargetTypeName(implicitCreation), implicitCreation, Add);
                    break;

                case InvocationExpressionSyntax invocation:
                    ScanInvocation(invocation, symbols, Add);
                    break;

                case AssignmentExpressionSyntax assignment:
                    ScanAssignment(assignment, symbols, Add);
                    break;

                case MemberAccessExpressionSyntax member
                    when IsNamed(member.Expression, "CompletionSources")
                    && member.Parent is not InvocationExpressionSyntax:
                    if (!IsArgumentOfInvocationNamed(member, "AddCompletions"))
                    {
                        AddCompletionFinding(member, "CompletionSources", Add);
                    }

                    break;

                case MemberAccessExpressionSyntax member when IsNamed(member.Expression, "ArgumentArity"):
                    if (!IsRightSideOfAssignment(member, "Arity"))
                    {
                        AddArityFinding(member, "ArgumentArity", Add);
                    }

                    break;

                case ParameterSyntax parameter when SimpleTypeName(parameter.Type) is "ParseResult":
                    AddParseResultType(parameter, Add);
                    break;

                case VariableDeclarationSyntax declaration when SimpleTypeName(declaration.Type) is "ParseResult":
                    if (!declaration.Variables.Any(variable =>
                        variable.Initializer?.Value is InvocationExpressionSyntax invocation
                        && InvokedMethodName(invocation) == "Parse"))
                    {
                        AddParseResultType(declaration, Add);
                    }

                    break;

                case PropertyDeclarationSyntax property when SimpleTypeName(property.Type) is "ParseResult":
                    AddParseResultType(property, Add);
                    break;

                case ParameterSyntax parameter when SimpleTypeName(parameter.Type) is "InvocationContext":
                    AddInvocationContextFinding(parameter, Add);
                    break;

                case VariableDeclarationSyntax declaration when SimpleTypeName(declaration.Type) is "InvocationContext":
                    AddInvocationContextFinding(declaration, Add);
                    break;

                case ParameterSyntax parameter when SimpleTypeName(parameter.Type) is "CommandLineBuilder":
                    AddBuilderFinding(parameter, "CommandLineBuilder", Add);
                    break;

                case VariableDeclarationSyntax declaration when SimpleTypeName(declaration.Type) is "CommandLineBuilder":
                    if (!declaration.Variables.Any(variable =>
                        variable.Initializer?.Value is ExpressionSyntax value
                        && TypeNameOfCreation(value) is "CommandLineBuilder"))
                    {
                        AddBuilderFinding(declaration, "CommandLineBuilder", Add);
                    }

                    break;
            }
        }

        ScanDirectives(root, Add);
    }

    private static void ScanDirectives(
        CompilationUnitSyntax root,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
    {
        foreach (var node in root.DescendantNodes())
        {
            var text = node switch
            {
                LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression)
                    => literal.Token.ValueText,
                InterpolatedStringExpressionSyntax interpolated
                    => string.Concat(interpolated.Contents
                        .OfType<InterpolatedStringTextSyntax>()
                        .Select(part => part.TextToken.ValueText)),
                _ => null,
            };

            if (string.IsNullOrWhiteSpace(text) || IsDescriptiveLiteral(node))
            {
                continue;
            }

            foreach (var directive in ParseDirectiveTokens(text))
            {
                AddDirectiveFinding(node, directive, add);
            }
        }
    }

    private static List<string> ParseDirectiveTokens(string text)
    {
        var tokens = text.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        if (tokens.Length == 0)
        {
            return [];
        }

        var directives = new List<string>(tokens.Length);

        foreach (var token in tokens)
        {
            if (string.Equals(token, "[parse]", StringComparison.OrdinalIgnoreCase))
            {
                directives.Add("Directive [parse]");
            }
            else if (string.Equals(token, "[suggest]", StringComparison.OrdinalIgnoreCase))
            {
                directives.Add("Directive [suggest]");
            }
            else if (string.Equals(token, "[diagram]", StringComparison.OrdinalIgnoreCase))
            {
                directives.Add("Directive [diagram]");
            }
            else if (IsValidEnvironmentDirective(token))
            {
                directives.Add("Directive [env:...]");
            }
            else
            {
                return [];
            }
        }

        return directives;
    }

    private static bool IsValidEnvironmentDirective(string token)
    {
        if (!token.StartsWith("[env:", StringComparison.OrdinalIgnoreCase)
            || !token.EndsWith(']')
            || token.Length <= 7)
        {
            return false;
        }

        var inner = token[5..^1];

        if (inner.Contains(']')
            || inner.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var equals = inner.IndexOf('=');
        return equals > 0 && equals < inner.Length - 1;
    }

    private static bool IsDescriptiveLiteral(SyntaxNode node)
    {
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            switch (parent)
            {
                case ArgumentSyntax argument:
                    if (argument.Parent is ArgumentListSyntax { Parent: ObjectCreationExpressionSyntax creation }
                        && IsSclCreationType(SimpleTypeName(creation.Type)))
                    {
                        return true;
                    }

                    if (argument.Parent is ArgumentListSyntax { Parent: ImplicitObjectCreationExpressionSyntax implicitCreation }
                        && IsSclCreationType(TargetTypeName(implicitCreation)))
                    {
                        return true;
                    }

                    break;

                case AssignmentExpressionSyntax assignment
                    when assignment.Right.Span.Contains(node.Span)
                    && LeftName(assignment.Left) is "Description" or "Summary" or "Name":
                    return true;

                case StatementSyntax:
                case MemberDeclarationSyntax:
                    return false;
            }
        }

        return false;
    }

    private static void ScanCreation(
        string? typeName,
        SyntaxNode creation,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
    {
        switch (typeName)
        {
            case "RootCommand":
                add(
                    "SCL001",
                    "RootCommand",
                    MigrationSeverity.Info,
                    creation,
                    "StaticCommandLineApplication.Create(name, version) or new CommandLineApplication(registry, options)",
                    "Respect models the executable as a dispatcher plus named commands; move RootCommand.SetAction to a named command.");
                break;

            case "Command":
                add(
                    "SCL002",
                    "Command",
                    MigrationSeverity.Info,
                    creation,
                    "CommandBuilder.Create(\"app.name\", \"name\") / .Subcommand(...)",
                    "Use a stable CommandId; rename the user-facing command without changing handler resolution.");
                break;

            case "Option":
                add(
                    "SCL003",
                    "Option<T>",
                    MigrationSeverity.Info,
                    creation,
                    "CommandBuilder.Option(name, o => o.Takes(ValueTypeRef.String)) or OptionDescriptor",
                    "Map the CLR type to ValueTypeRef; use .Repeatable(), .Recursive(), .Negatable(), .Alias(), .Default(), and .AllowedValues() as needed.");
                break;

            case "Argument":
                add(
                    "SCL004",
                    "Argument<T>",
                    MigrationSeverity.Info,
                    creation,
                    "CommandBuilder.Argument(name, a => a.OfType(...).Required()) or ArgumentDescriptor",
                    "Use .Optional()/.Many() for arity; bind values by name from context.Values.");
                break;

            case "ResponseFileTokenReplacer":
                add(
                    "SCL014",
                    "ResponseFileTokenReplacer",
                    MigrationSeverity.Warning,
                    creation,
                    "ResponseFileExpander / ApplicationOptions.ResponseFiles",
                    "Respect expands @file response files with bounded UTF-8 parsing; arbitrary token replacer delegates must be preprocessed by the host.");
                break;

            case "ParserConfiguration":
                add(
                    "SCL024",
                    "ParserConfiguration",
                    MigrationSeverity.Info,
                    creation,
                    "ApplicationOptions.Parser (ParserOptions) / ApplicationOptions.ResponseFiles",
                    "Respect reads parser settings from ParserOptions and response-file settings from ApplicationOptions; verify POSIX/GNU grammar expectations.");
                break;

            case "InvocationConfiguration":
                add(
                    "SCL015",
                    "InvocationConfiguration",
                    MigrationSeverity.Info,
                    creation,
                    "CommandContext / ApplicationOptions / captured CommandExecutionResult",
                    "Configure writers, services, terminal, and invocation through ApplicationOptions; handlers receive CommandContext; no middleware pipeline.");
                break;

            case "InvocationContext":
                AddInvocationContextFinding(creation, add);
                break;

            case "CommandLineBuilder":
                AddBuilderFinding(creation, "CommandLineBuilder", add);
                break;

            case "DiagramDirective":
            case "EnvironmentVariablesDirective":
            case "SuggestDirective":
            case "Directive":
                AddDirectiveFinding(creation, typeName, add);
                break;
        }
    }

    private static void ScanInvocation(
        InvocationExpressionSyntax invocation,
        SymbolNames symbols,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
    {
        var method = InvokedMethodName(invocation);

        if (method is null)
        {
            return;
        }

        var receiver = ReceiverOf(invocation);

        if (IsBuilderMethod(method)
            || (method.StartsWith("Use", StringComparison.Ordinal) && IsBuilderExpression(receiver, symbols)))
        {
            AddBuilderFinding(invocation, method, add);
            return;
        }

        switch (method)
        {
            case "SetAction":
            case "SetHandler":
                if (IsRootCommandReceiver(invocation, symbols))
                {
                    add(
                        "SCL005",
                        "RootCommand." + method,
                        MigrationSeverity.Blocker,
                        invocation,
                        "CommandBuilder.Create(\"...\", \"...\") + .Command(...) / .Handler(...)",
                        "Respect's root is a dispatcher and has no root action; move the handler to a named command.");
                }
                else
                {
                    add(
                        "SCL005",
                        method,
                        MigrationSeverity.Warning,
                        invocation,
                        "StaticCommandLineApplicationBuilder.Handler(id, handler) / .Command(descriptor, handler) or CommandLineApplication.Handlers.Add(id, handler)",
                        "Handlers receive CommandContext, not ParseResult/InvocationContext; read values from context.Values and write through context.Output.");
                }

                break;

            case "AddCommand":
                add(
                    "SCL006",
                    "AddCommand",
                    MigrationSeverity.Info,
                    invocation,
                    "CommandBuilder.Subcommand(id, name, ...) or CommandContribution.ParentPath",
                    "Declare an inline tree with .Subcommand(...) or mount a contribution under a parent path.");
                break;

            case "AddOption":
            case "AddArgument":
                add(
                    "SCL007",
                    method,
                    MigrationSeverity.Info,
                    invocation,
                    ".Option(name, ...) / .Argument(name, ...) or .Options(...) / .Arguments(...)",
                    "Attach options and arguments while building the command descriptor.");
                break;

            case "AddValidator":
                AddValidatorFinding(invocation, add);
                break;

            case "AcceptOnlyFromAmong":
            case "FromAmong":
                add(
                    "SCL009",
                    method,
                    MigrationSeverity.Info,
                    invocation,
                    ".AllowedValues(\"value\", ...)",
                    "Declare the closed set on the option or argument; matching is case-insensitive and binds the declared spelling.");
                break;

            case "AddCompletions":
                AddCompletionFinding(invocation, "AddCompletions", add);
                break;

            case "GetValue":
            case "GetRequiredValue":
            case "GetValueForOption":
            case "GetValueForArgument":
                if (LooksLikeParseResultReceiver(invocation, symbols))
                {
                    add(
                        "SCL011",
                        method,
                        MigrationSeverity.Warning,
                        invocation,
                        "context.Values.GetValue<T>(\"name\") / TryGetValue / GetValueOrDefault / GetValues<T>",
                        "Handlers read CommandContext, not ParseResult; keys are bare declared names without dashes.");
                }

                break;

            case "Parse":
                if (LooksLikeCommandReceiver(invocation, symbols)
                    || IsBuilderExpression(receiver, symbols)
                    || IsNamed(receiver, "CommandLineParser"))
                {
                    AddInvocationFinding(invocation, "Parse", add);
                }

                break;

            case "Invoke":
            case "InvokeAsync":
                if (LooksLikeCommandReceiver(invocation, symbols)
                    || IsParseResultExpression(receiver, symbols)
                    || IsBuilderExpression(receiver, symbols))
                {
                    AddInvocationFinding(invocation, method, add);
                }

                break;

            case "SplitCommandLine":
                add(
                    "SCL013",
                    "SplitCommandLine",
                    MigrationSeverity.Info,
                    invocation,
                    "CommandLineTokenizer.Tokenize(...) / Split(...) / RunAsync(string)",
                    "The tokenizer never evaluates variables, globs, backticks, or shell operators.");
                break;

            case "AddAlias":
                AddAliasFinding(invocation, "AddAlias", add);
                break;

            case "Add":
                ScanAddInvocation(invocation, symbols, add);
                break;
        }
    }

    private static void ScanAddInvocation(
        InvocationExpressionSyntax invocation,
        SymbolNames symbols,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
    {
        var receiver = ReceiverOf(invocation);
        var receiverTail = ReceiverTail(receiver);

        switch (receiverTail)
        {
            case "Aliases":
                AddAliasFinding(invocation, "Aliases.Add", add);
                return;

            case "Validators":
                AddValidatorFinding(invocation, add);
                return;

            case "Completions":
            case "CompletionSources":
                AddCompletionFinding(invocation, receiverTail + ".Add", add);
                return;

            case "Options":
                add(
                    "SCL007",
                    "Options.Add",
                    MigrationSeverity.Info,
                    invocation,
                    ".Option(name, ...) or .Options(...)",
                    "Attach options while building the command descriptor.");
                return;

            case "Arguments":
                add(
                    "SCL007",
                    "Arguments.Add",
                    MigrationSeverity.Info,
                    invocation,
                    ".Argument(name, ...) or .Arguments(...)",
                    "Attach arguments while building the command descriptor.");
                return;

            case "Subcommands":
                add(
                    "SCL006",
                    "Subcommands.Add",
                    MigrationSeverity.Info,
                    invocation,
                    "CommandBuilder.Subcommand(id, name, ...) or CommandContribution.ParentPath",
                    "Declare an inline tree with .Subcommand(...) or mount a contribution under a parent path.");
                return;

            case "Directives":
                AddDirectiveFinding(invocation, "Directives.Add", add);
                return;
        }

        if (receiverTail is null
            || !(symbols.ContainsCommand(receiverTail)
                || receiverTail.Contains("command", StringComparison.OrdinalIgnoreCase)
                || receiverTail.Contains("root", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var argument = invocation.ArgumentList.Arguments.FirstOrDefault()?.Expression;
        var addedKind = ClassifyExpression(argument, symbols);

        switch (addedKind)
        {
            case "Directive":
                if (argument is not null && TypeNameOfCreation(argument) is not null)
                {
                    return;
                }

                AddDirectiveFinding(invocation, "Add", add);
                break;

            case "Option":
                add(
                    "SCL007",
                    "AddOption",
                    MigrationSeverity.Info,
                    invocation,
                    ".Option(name, ...) or .Options(...)",
                    "Attach options while building the command descriptor.");
                break;

            case "Argument":
                add(
                    "SCL007",
                    "AddArgument",
                    MigrationSeverity.Info,
                    invocation,
                    ".Argument(name, ...) or .Arguments(...)",
                    "Attach arguments while building the command descriptor.");
                break;

            default:
                add(
                    "SCL006",
                    "AddCommand",
                    MigrationSeverity.Info,
                    invocation,
                    "CommandBuilder.Subcommand(id, name, ...) or CommandContribution.ParentPath",
                    "Attach child commands with .Subcommand(...) or mount a contribution under a parent path.");
                break;
        }
    }

    private static void ScanAssignment(
        AssignmentExpressionSyntax assignment,
        SymbolNames symbols,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
    {
        var propertyName = LeftName(assignment.Left);

        if (propertyName is null)
        {
            return;
        }

        var targetKind = ResolveAssignmentTargetKind(assignment, symbols);

        if (targetKind == SclTargetKind.None)
        {
            return;
        }

        switch (propertyName)
        {
            case "Recursive" when targetKind == SclTargetKind.Option:
                add(
                    "SCL018",
                    "Recursive",
                    MigrationSeverity.Info,
                    assignment,
                    "OptionBuilder.Recursive()",
                    "Recursive options are inherited by descendants and shown under inherited options in help and --help --json.");
                break;

            case "Arity" when targetKind is SclTargetKind.Option or SclTargetKind.Argument:
                AddArityFinding(assignment, "Arity", add);
                break;

            case "TreatUnmatchedTokensAsErrors" when targetKind == SclTargetKind.Command:
                add(
                    "SCL022",
                    "TreatUnmatchedTokensAsErrors",
                    MigrationSeverity.Info,
                    assignment,
                    ".AllowUnmatchedTokens()",
                    "Unknown options and excess operands join context.Values.UnparsedTokens in source order; the root-level setting is not applicable because Respect's root is a dispatcher.");
                break;

            case "DefaultValue":
            case "DefaultValueFactory"
                when targetKind is SclTargetKind.Option or SclTargetKind.Argument:
                add(
                    "SCL021",
                    propertyName,
                    MigrationSeverity.Info,
                    assignment,
                    ".Default(value) or .Default<T>(value)",
                    "Descriptor defaults are serializable data, not delegates; compute dynamic default values in the host or preprocess arguments.");
                break;

            case "Aliases" when targetKind is SclTargetKind.Option or SclTargetKind.Argument or SclTargetKind.Command:
                AddAliasFinding(assignment, "Aliases", add);
                break;

            case "Validators":
                AddValidatorFinding(assignment, add);
                break;

            case "Completions"
                when targetKind is SclTargetKind.Option or SclTargetKind.Argument:
                AddCompletionFinding(assignment, "Completions", add);
                break;

            case "AllowMultipleArgumentsPerToken"
                when targetKind is SclTargetKind.Option or SclTargetKind.Argument:
                add(
                    "SCL023",
                    "AllowMultipleArgumentsPerToken",
                    MigrationSeverity.Info,
                    assignment,
                    ".TakesMany(ValueTypeRef, ...) / .Repeatable()",
                    "Map multi-value arguments per token and repeated options to the matching arity/repeatable shape; POSIX/GNU grammar applies.");
                break;

            case "Required" when targetKind is SclTargetKind.Option or SclTargetKind.Argument:
                add(
                    targetKind == SclTargetKind.Option ? "SCL003" : "SCL004",
                    "Required",
                    MigrationSeverity.Info,
                    assignment,
                    ".Required()",
                    "Required option and argument declarations are validated before the handler runs.");
                break;

            case "CaptureRemainingTokens"
                when targetKind is SclTargetKind.Option or SclTargetKind.Argument or SclTargetKind.Command:
                add(
                    "SCL022",
                    "CaptureRemainingTokens",
                    MigrationSeverity.Info,
                    assignment,
                    ".AllowUnmatchedTokens()",
                    "Respect has no CaptureRemainingTokens flag; a command with AllowUnmatchedTokens receives unknown options and excess operands in context.Values.UnparsedTokens.");
                break;

            case "CustomParser" when targetKind is SclTargetKind.Option or SclTargetKind.Argument:
                add(
                    "SCL025",
                    "CustomParser",
                    MigrationSeverity.Warning,
                    assignment,
                    "IValueConverter / ApplicationOptions.Converters / host preprocessing",
                    "Descriptors do not store parser delegates; register a converter for a domain type or validate in a host validator.");
                break;

            case "ResponseFileTokenReplacer":
                add(
                    "SCL014",
                    "ResponseFileTokenReplacer",
                    MigrationSeverity.Warning,
                    assignment,
                    "ResponseFileExpander / ApplicationOptions.ResponseFiles",
                    "Respect expands @file response files with bounded UTF-8 parsing; arbitrary token replacer delegates must be preprocessed by the host.");
                break;

            case "EnablePosixBundling" when targetKind == SclTargetKind.ParserConfiguration:
                add(
                    "SCL024",
                    "EnablePosixBundling",
                    MigrationSeverity.Info,
                    assignment,
                    "ParserOptions / ApplicationOptions.Parser",
                    "Respect always accepts POSIX/GNU short-option bundling; there is no switch to disable it. Verify strict POSIX expectations.");
                break;

            case "Options" when targetKind == SclTargetKind.Command:
                add(
                    "SCL007",
                    "Options",
                    MigrationSeverity.Info,
                    assignment,
                    ".Option(name, ...) or .Options(...)",
                    "Attach options while building the command descriptor.");
                break;

            case "Arguments" when targetKind == SclTargetKind.Command:
                add(
                    "SCL007",
                    "Arguments",
                    MigrationSeverity.Info,
                    assignment,
                    ".Argument(name, ...) or .Arguments(...)",
                    "Attach arguments while building the command descriptor.");
                break;

            case "Subcommands" when targetKind == SclTargetKind.Command:
                add(
                    "SCL006",
                    "Subcommands",
                    MigrationSeverity.Info,
                    assignment,
                    "CommandBuilder.Subcommand(id, name, ...) or CommandContribution.ParentPath",
                    "Declare an inline tree with .Subcommand(...) or mount a contribution under a parent path.");
                break;

            case "Directives" when targetKind == SclTargetKind.Command:
                AddDirectiveFinding(assignment, "Directives", add);
                break;
        }
    }

    private static void AddParseResultType(
        SyntaxNode node,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
        => add(
            "SCL012",
            "ParseResult",
            MigrationSeverity.Warning,
            node,
            "CommandContext / application.RunAsync(args) / captured ExecuteAsync(args)",
            "RunAsync performs parsing, routing, validation, and invocation; use ArgumentParser.Parse/CommandRouter.Route only for low-level introspection; no middleware pipeline.");

    private static void AddInvocationFinding(
        InvocationExpressionSyntax invocation,
        string construct,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
        => add(
            "SCL012",
            construct,
            MigrationSeverity.Warning,
            invocation,
            "application.RunAsync(args) or captured application.ExecuteAsync(args)",
            "RunAsync performs parsing, routing, validation, and invocation; use ArgumentParser.Parse/CommandRouter.Route only for low-level introspection; no middleware pipeline.");

    private static void AddValidatorFinding(
        SyntaxNode node,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
        => add(
            "SCL008",
            "Validator",
            MigrationSeverity.Warning,
            node,
            "StaticCommandLineApplicationBuilder.Validator(id, ...) or ICommandValidator; AllowedValues/ConflictsWith/DependsOn/arity",
            "Descriptors stay data and do not store parser/validator delegates; run cross-value checks as a host validator.");

    private static void AddCompletionFinding(
        SyntaxNode node,
        string construct,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
        => add(
            "SCL010",
            construct,
            MigrationSeverity.Info,
            node,
            "CompletionHint / .CompletesFiles() / .CompletesDirectories() / .CompletesWith(provider) + AddCompletion(provider)",
            "Completion hints live in the descriptor; dynamic providers are registered on the host through Respect.CommandLine.Completion.");

    private static void AddAliasFinding(
        SyntaxNode node,
        string construct,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
        => add(
            "SCL020",
            construct,
            MigrationSeverity.Info,
            node,
            ".Alias(...) / OptionBuilder.Short('x')",
            "Aliases are declared on the descriptor; short options use the Short(...) builder method.");

    private static void AddArityFinding(
        SyntaxNode node,
        string construct,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
        => add(
            "SCL019",
            construct,
            MigrationSeverity.Info,
            node,
            "Arity / .WithArity(...) / ArgumentBuilder.Optional()/Many() / OptionBuilder.TakesMany()/Repeatable()",
            "Respect uses POSIX/GNU grammar; map argument and option arity explicitly and verify --name:value or /name spellings.");

    private static void AddInvocationContextFinding(
        SyntaxNode node,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
        => add(
            "SCL015",
            "InvocationContext",
            MigrationSeverity.Warning,
            node,
            "CommandContext / ApplicationOptions / captured CommandExecutionResult",
            "Configure writers, services, terminal, and invocation through ApplicationOptions; handlers receive CommandContext; no middleware pipeline.");

    private static void AddBuilderFinding(
        SyntaxNode node,
        string construct,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
        => add(
            "SCL016",
            construct,
            MigrationSeverity.Warning,
            node,
            "StaticCommandLineApplication.Create(...) + ApplicationOptions / AddCompletion(...)",
            "Help, version, JSON output, completion, and diagnostics are built in; middleware directives and custom builder wiring do not map one-to-one.");

    private static void AddDirectiveFinding(
        SyntaxNode node,
        string construct,
        Action<string, string, MigrationSeverity, SyntaxNode, string, string> add)
        => add(
            "SCL017",
            construct,
            MigrationSeverity.Blocker,
            node,
            "--help --json / Respect.CommandLine.Completion / ApplicationOptions + IConfigurationSource",
            "Respect never executes command-line tokens as directives; inspect help/JSON or configure parsing through the host.");

    private static bool ReferencesSystemCommandLine(CompilationUnitSyntax root)
    {
        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case UsingDirectiveSyntax directive when IsSystemCommandLineName(directive.Name?.ToString()):
                    return true;

                case QualifiedNameSyntax qualified when IsSystemCommandLinePair(qualified.Left, qualified.Right):
                    return true;

                case MemberAccessExpressionSyntax member when IsSystemCommandLinePair(member.Expression, member.Name):
                    return true;
            }
        }

        return false;
    }

    private static bool IsSystemCommandLineName(string? name)
        => name is not null
            && (string.Equals(name, "System.CommandLine", StringComparison.Ordinal)
                || name.StartsWith("System.CommandLine.", StringComparison.Ordinal));

    private static bool IsSystemCommandLinePair(SyntaxNode left, SimpleNameSyntax right)
        => left is IdentifierNameSyntax { Identifier.ValueText: "System" }
            && NameText(right) == "CommandLine";

    private sealed class SymbolNames
    {
        internal HashSet<string> RootCommands { get; } = new(StringComparer.Ordinal);

        internal HashSet<string> Commands { get; } = new(StringComparer.Ordinal);

        internal HashSet<string> Options { get; } = new(StringComparer.Ordinal);

        internal HashSet<string> Arguments { get; } = new(StringComparer.Ordinal);

        internal HashSet<string> Directives { get; } = new(StringComparer.Ordinal);

        internal HashSet<string> ParseResults { get; } = new(StringComparer.Ordinal);

        internal HashSet<string> Builders { get; } = new(StringComparer.Ordinal);

        internal HashSet<string> ParserConfigurations { get; } = new(StringComparer.Ordinal);

        internal bool ContainsCommand(string? name)
            => name is not null && (RootCommands.Contains(name) || Commands.Contains(name));
    }

    private enum SclTargetKind
    {
        None,
        Option,
        Argument,
        Command,
        ParserConfiguration,
    }

    private static SymbolNames CollectSymbols(CompilationUnitSyntax root)
    {
        var symbols = new SymbolNames();

        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case ParameterSyntax parameter:
                    AddByDeclaredType(symbols, SimpleTypeName(parameter.Type), parameter.Identifier.ValueText);
                    break;

                case VariableDeclarationSyntax declaration:
                    var declaredType = SimpleTypeName(declaration.Type);

                    foreach (var variable in declaration.Variables)
                    {
                        AddByDeclaredType(symbols, declaredType, variable.Identifier.ValueText);
                    }

                    break;

                case PropertyDeclarationSyntax property:
                    AddByDeclaredType(symbols, SimpleTypeName(property.Type), property.Identifier.ValueText);
                    break;

                case ForEachStatementSyntax forEach:
                    AddByDeclaredType(symbols, SimpleTypeName(forEach.Type), forEach.Identifier.ValueText);
                    break;

                case VariableDeclaratorSyntax declarator
                    when declarator.Initializer?.Value is ExpressionSyntax value:
                    AddByCreation(symbols, declarator.Identifier.ValueText, value);
                    break;

                case AssignmentExpressionSyntax assignment
                    when assignment.Left is IdentifierNameSyntax identifier:
                    AddByCreation(symbols, identifier.Identifier.ValueText, assignment.Right);
                    break;
            }
        }

        foreach (var node in root.DescendantNodes())
        {
            if (node is VariableDeclaratorSyntax declarator
                && declarator.Initializer?.Value is InvocationExpressionSyntax invocation)
            {
                var method = InvokedMethodName(invocation);
                var receiver = ReceiverOf(invocation);

                if (method == "Parse"
                    && (IsCommandExpression(receiver, symbols)
                        || IsNamed(receiver, "CommandLineParser")))
                {
                    symbols.ParseResults.Add(declarator.Identifier.ValueText);
                }
                else if (method == "Build" && IsBuilderExpression(receiver, symbols))
                {
                    symbols.Builders.Add(declarator.Identifier.ValueText);
                }
            }

            if (node is LambdaExpressionSyntax lambda && IsSetActionLambda(lambda))
            {
                switch (lambda)
                {
                    case SimpleLambdaExpressionSyntax simple:
                        symbols.ParseResults.Add(simple.Parameter.Identifier.ValueText);
                        break;

                    case ParenthesizedLambdaExpressionSyntax parenthesized:
                        foreach (var parameter in parenthesized.ParameterList.Parameters)
                        {
                            symbols.ParseResults.Add(parameter.Identifier.ValueText);
                        }

                        break;
                }
            }
            else if (node is AnonymousMethodExpressionSyntax anonymous && IsSetActionLambda(anonymous))
            {
                if (anonymous.ParameterList is { } parameters)
                {
                    foreach (var parameter in parameters.Parameters)
                    {
                        symbols.ParseResults.Add(parameter.Identifier.ValueText);
                    }
                }
            }
        }

        return symbols;
    }

    private static void AddByDeclaredType(SymbolNames symbols, string? typeName, string name)
    {
        switch (typeName)
        {
            case "RootCommand":
                symbols.RootCommands.Add(name);
                break;

            case "Command":
                symbols.Commands.Add(name);
                break;

            case "Option":
                symbols.Options.Add(name);
                break;

            case "Argument":
                symbols.Arguments.Add(name);
                break;

            case "ParseResult":
                symbols.ParseResults.Add(name);
                break;

            case "CommandLineBuilder":
                symbols.Builders.Add(name);
                break;

            case "ParserConfiguration":
                symbols.ParserConfigurations.Add(name);
                break;

            case "DiagramDirective":
            case "EnvironmentVariablesDirective":
            case "SuggestDirective":
            case "Directive":
                symbols.Directives.Add(name);
                break;
        }
    }

    private static void AddByCreation(SymbolNames symbols, string name, ExpressionSyntax expression)
    {
        if (TypeNameOfCreation(expression) is { } typeName)
        {
            AddByDeclaredType(symbols, typeName, name);
        }
    }

    private static bool IsSetActionLambda(SyntaxNode lambda)
    {
        if (lambda.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax invocation } })
        {
            return InvokedMethodName(invocation) is "SetAction" or "SetHandler";
        }

        return false;
    }

    private static bool IsRootCommandReceiver(InvocationExpressionSyntax invocation, SymbolNames symbols)
    {
        var receiver = ReceiverOf(invocation);

        if (receiver is null)
        {
            return false;
        }

        if (TypeNameOfCreation(receiver) == "RootCommand")
        {
            return true;
        }

        var tail = ReceiverTail(receiver);
        return tail is not null && symbols.RootCommands.Contains(tail);
    }

    private static bool IsParseResultExpression(ExpressionSyntax? expression, SymbolNames symbols)
    {
        if (expression is InvocationExpressionSyntax invocation
            && InvokedMethodName(invocation) == "Parse")
        {
            var receiver = ReceiverOf(invocation);

            if (IsCommandExpression(receiver, symbols) || IsNamed(receiver, "CommandLineParser"))
            {
                return true;
            }
        }

        var tail = ReceiverTail(expression);
        return tail is not null
            && (symbols.ParseResults.Contains(tail)
                || tail.Contains("parseResult", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsCommandExpression(ExpressionSyntax? expression, SymbolNames symbols)
    {
        if (expression is null)
        {
            return false;
        }

        if (TypeNameOfCreation(expression) is "RootCommand" or "Command")
        {
            return true;
        }

        var tail = ReceiverTail(expression);

        return tail is not null
            && (symbols.ContainsCommand(tail)
                || string.Equals(tail, "CommandLineParser", StringComparison.Ordinal)
                || tail.Contains("command", StringComparison.OrdinalIgnoreCase)
                || tail.Contains("root", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsBuilderExpression(ExpressionSyntax? expression, SymbolNames symbols)
    {
        while (expression is not null)
        {
            if (TypeNameOfCreation(expression) == "CommandLineBuilder")
            {
                return true;
            }

            if (expression is InvocationExpressionSyntax invocation)
            {
                var method = InvokedMethodName(invocation);

                if (method == "Build"
                    || (method is not null && method.StartsWith("Use", StringComparison.Ordinal)))
                {
                    expression = ReceiverOf(invocation);
                    continue;
                }

                return false;
            }

            var tail = ReceiverTail(expression);

            return tail is not null
                && (symbols.Builders.Contains(tail)
                    || tail.Contains("builder", StringComparison.OrdinalIgnoreCase));
        }

        return false;
    }

    private static bool IsBuilderMethod(string method)
        => method is "UseHelp"
            or "UseVersionOption"
            or "UseParseDirective"
            or "UseSuggestDirective"
            or "UseCompletion"
            or "UseExceptionHandler"
            or "UseTypedExceptionHandler"
            or "UseParseErrorReporting"
            or "UseMiddleware"
            or "EnablePosixBundling"
            or "UsePrettyApp"
            or "UseDefaults"
            or "CancelOnProcessTermination"
            or "UseLocalizationResources";

    private static bool LooksLikeParseResultReceiver(
        InvocationExpressionSyntax invocation,
        SymbolNames symbols)
        => IsParseResultExpression(ReceiverOf(invocation), symbols);

    private static bool LooksLikeCommandReceiver(
        InvocationExpressionSyntax invocation,
        SymbolNames symbols)
    {
        var receiver = ReceiverOf(invocation);

        if (receiver is null)
        {
            return false;
        }

        return IsCommandExpression(receiver, symbols)
            || IsParseResultExpression(receiver, symbols)
            || IsBuilderExpression(receiver, symbols);
    }

    private static string? ClassifyExpression(ExpressionSyntax? expression, SymbolNames symbols)
    {
        if (expression is null)
        {
            return null;
        }

        if (TypeNameOfCreation(expression) is { } typeName)
        {
            var classified = ClassifyTypeName(typeName);

            if (classified is not null)
            {
                return classified;
            }
        }

        if (expression is IdentifierNameSyntax identifier)
        {
            var name = identifier.Identifier.ValueText;

            if (symbols.ContainsCommand(name))
            {
                return "Command";
            }

            if (symbols.Options.Contains(name))
            {
                return "Option";
            }

            if (symbols.Arguments.Contains(name))
            {
                return "Argument";
            }

            if (symbols.Directives.Contains(name))
            {
                return "Directive";
            }
        }

        return null;
    }

    private static string? ClassifyTypeName(string typeName) => typeName switch
    {
        "RootCommand" or "Command" => "Command",
        "Option" => "Option",
        "Argument" => "Argument",
        "DiagramDirective" or "EnvironmentVariablesDirective" or "SuggestDirective" or "Directive" => "Directive",
        _ => null,
    };

    private static SclTargetKind ResolveAssignmentTargetKind(
        AssignmentExpressionSyntax assignment,
        SymbolNames symbols)
    {
        var initializerType = EnclosingObjectInitializerTypeName(assignment);

        if (initializerType is not null)
        {
            return initializerType switch
            {
                "Option" => SclTargetKind.Option,
                "Argument" => SclTargetKind.Argument,
                "Command" or "RootCommand" => SclTargetKind.Command,
                "ParserConfiguration" => SclTargetKind.ParserConfiguration,
                _ => SclTargetKind.None,
            };
        }

        if (assignment.Left is not MemberAccessExpressionSyntax member)
        {
            return SclTargetKind.None;
        }

        var receiver = ReceiverTail(member.Expression);

        if (receiver is null)
        {
            return SclTargetKind.None;
        }

        if (symbols.Options.Contains(receiver))
        {
            return SclTargetKind.Option;
        }

        if (symbols.Arguments.Contains(receiver))
        {
            return SclTargetKind.Argument;
        }

        if (symbols.ContainsCommand(receiver))
        {
            return SclTargetKind.Command;
        }

        if (symbols.ParserConfigurations.Contains(receiver))
        {
            return SclTargetKind.ParserConfiguration;
        }

        return SclTargetKind.None;
    }

    private static string? EnclosingObjectInitializerTypeName(SyntaxNode node)
    {
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is InitializerExpressionSyntax initializer)
            {
                return initializer.Parent switch
                {
                    ObjectCreationExpressionSyntax creation => SimpleTypeName(creation.Type),
                    ImplicitObjectCreationExpressionSyntax implicitCreation => TargetTypeName(implicitCreation),
                    _ => null,
                };
            }

            if (parent is StatementSyntax or MemberDeclarationSyntax)
            {
                return null;
            }
        }

        return null;
    }

    private static bool IsRightSideOfAssignment(SyntaxNode node, string propertyName)
    {
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is AssignmentExpressionSyntax assignment
                && LeftName(assignment.Left) == propertyName
                && assignment.Right.Span.Contains(node.Span))
            {
                return true;
            }

            if (parent is StatementSyntax or MemberDeclarationSyntax)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsNamed(ExpressionSyntax? expression, string name)
        => string.Equals(ReceiverTail(expression), name, StringComparison.Ordinal);

    private static bool IsArgumentOfInvocationNamed(SyntaxNode node, string methodName)
    {
        for (var current = node.Parent; current is not null; current = current.Parent)
        {
            if (current is ArgumentListSyntax { Parent: InvocationExpressionSyntax invocation })
            {
                return string.Equals(InvokedMethodName(invocation), methodName, StringComparison.Ordinal);
            }

            if (current is MemberDeclarationSyntax)
            {
                return false;
            }
        }

        return false;
    }

    private static string? LeftName(ExpressionSyntax expression) => expression switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        MemberAccessExpressionSyntax member => NameText(member.Name),
        _ => null,
    };

    private static string? InvokedMethodName(InvocationExpressionSyntax invocation)
        => invocation.Expression switch
        {
            MemberAccessExpressionSyntax member => NameText(member.Name),
            MemberBindingExpressionSyntax binding => NameText(binding.Name),
            IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            GenericNameSyntax generic => generic.Identifier.ValueText,
            _ => null,
        };

    private static string? NameText(SimpleNameSyntax? name) => name switch
    {
        IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
        GenericNameSyntax generic => generic.Identifier.ValueText,
        _ => null,
    };

    private static string? SimpleTypeName(TypeSyntax? type)
    {
        while (type is not null)
        {
            switch (type)
            {
                case IdentifierNameSyntax identifier:
                    return identifier.Identifier.ValueText;

                case GenericNameSyntax generic:
                    return generic.Identifier.ValueText;

                case QualifiedNameSyntax qualified:
                    type = qualified.Right;
                    break;

                case AliasQualifiedNameSyntax alias:
                    type = alias.Name;
                    break;

                case NullableTypeSyntax nullable:
                    type = nullable.ElementType;
                    break;

                default:
                    return null;
            }
        }

        return null;
    }

    private static string? TypeNameOfCreation(ExpressionSyntax expression) => expression switch
    {
        ObjectCreationExpressionSyntax creation => SimpleTypeName(creation.Type),
        ImplicitObjectCreationExpressionSyntax implicitCreation => TargetTypeName(implicitCreation),
        _ => null,
    };

    private static string? TargetTypeName(ImplicitObjectCreationExpressionSyntax creation)
    {
        switch (creation.Parent)
        {
            case EqualsValueClauseSyntax equals:
                return SimpleTypeName(TargetTypeSyntaxOfEquals(equals));

            case ArrowExpressionClauseSyntax arrow:
                return ReturnTypeNameOf(arrow.Parent);

            case ReturnStatementSyntax returnStatement:
                return ReturnTypeNameOf(EnclosingFunction(returnStatement));

            case InitializerExpressionSyntax initializer:
                return CollectionElementTypeNameFromInitializer(initializer);

            case CollectionExpressionSyntax collection:
                return ElementTypeNameFromEnclosing(collection);

            case ExpressionElementSyntax { Parent: CollectionExpressionSyntax collectionExpression }:
                return ElementTypeNameFromEnclosing(collectionExpression);

            case ArgumentSyntax argument:
                return TargetTypeNameFromArgument(argument);

            default:
                return null;
        }
    }

    private static TypeSyntax? TargetTypeSyntaxOfEquals(EqualsValueClauseSyntax equals)
        => equals.Parent switch
        {
            VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => declaration.Type,
            PropertyDeclarationSyntax property => property.Type,
            ParameterSyntax parameter => parameter.Type,
            _ => null,
        };

    private static string? CollectionElementTypeNameFromInitializer(InitializerExpressionSyntax initializer)
        => initializer.Parent switch
        {
            ArrayCreationExpressionSyntax arrayCreation => ElementTypeName(arrayCreation.Type),
            ObjectCreationExpressionSyntax objectCreation => ElementTypeName(objectCreation.Type),
            ImplicitObjectCreationExpressionSyntax implicitCreation => ElementTypeNameFromEnclosing(implicitCreation),
            EqualsValueClauseSyntax equals => ElementTypeName(TargetTypeSyntaxOfEquals(equals)),
            _ => null,
        };

    private static string? ElementTypeNameFromEnclosing(SyntaxNode node)
    {
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            switch (parent)
            {
                case EqualsValueClauseSyntax equals:
                    return ElementTypeName(TargetTypeSyntaxOfEquals(equals));

                case ArrowExpressionClauseSyntax arrow:
                    return ElementTypeName(ReturnTypeSyntaxOf(arrow.Parent));

                case ReturnStatementSyntax returnStatement:
                    return ElementTypeName(ReturnTypeSyntaxOf(EnclosingFunction(returnStatement)));

                case StatementSyntax:
                case MemberDeclarationSyntax:
                    return null;
            }
        }

        return null;
    }

    private static string? ElementTypeName(TypeSyntax? collectionType) => collectionType switch
    {
        ArrayTypeSyntax array => SimpleTypeName(array.ElementType),
        GenericNameSyntax generic when generic.TypeArgumentList.Arguments.Count == 1
            => SimpleTypeName(generic.TypeArgumentList.Arguments[0]),
        NullableTypeSyntax nullable => ElementTypeName(nullable.ElementType),
        QualifiedNameSyntax qualified => ElementTypeName(qualified.Right),
        _ => null,
    };

    private static string? TargetTypeNameFromArgument(ArgumentSyntax argument)
    {
        if (argument.Parent is not ArgumentListSyntax { Parent: InvocationExpressionSyntax invocation })
        {
            return null;
        }

        var method = InvokedMethodName(invocation);
        var receiverTail = ReceiverTail(ReceiverOf(invocation));

        return method switch
        {
            "AddOption" => "Option",
            "AddArgument" => "Argument",
            "AddCommand" => "Command",
            "Add" when receiverTail == "Options" => "Option",
            "Add" when receiverTail == "Arguments" => "Argument",
            "Add" when receiverTail == "Subcommands" => "Command",
            _ => null,
        };
    }

    private static SyntaxNode? EnclosingFunction(SyntaxNode node)
    {
        for (var parent = node.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent is MethodDeclarationSyntax
                or LocalFunctionStatementSyntax
                or PropertyDeclarationSyntax
                or OperatorDeclarationSyntax
                or ConversionOperatorDeclarationSyntax)
            {
                return parent;
            }
        }

        return null;
    }

    private static string? ReturnTypeNameOf(SyntaxNode? node)
        => SimpleTypeName(ReturnTypeSyntaxOf(node));

    private static TypeSyntax? ReturnTypeSyntaxOf(SyntaxNode? node) => node switch
    {
        MethodDeclarationSyntax method => method.ReturnType,
        LocalFunctionStatementSyntax localFunction => localFunction.ReturnType,
        PropertyDeclarationSyntax property => property.Type,
        OperatorDeclarationSyntax operatorDeclaration => operatorDeclaration.ReturnType,
        ConversionOperatorDeclarationSyntax conversion => conversion.Type,
        _ => null,
    };

    private static bool IsSclCreationType(string? typeName)
        => typeName is "RootCommand"
            or "Command"
            or "Option"
            or "Argument"
            or "CommandLineBuilder"
            or "ParserConfiguration"
            or "InvocationConfiguration";

    private static ExpressionSyntax? ReceiverOf(InvocationExpressionSyntax invocation)
        => invocation.Expression is MemberAccessExpressionSyntax member
            ? member.Expression
            : null;

    private static string? ReceiverTail(ExpressionSyntax? expression)
    {
        while (expression is not null)
        {
            switch (expression)
            {
                case IdentifierNameSyntax identifier:
                    return identifier.Identifier.ValueText;

                case GenericNameSyntax generic:
                    return generic.Identifier.ValueText;

                case MemberAccessExpressionSyntax member:
                    if (NameText(member.Name) is { } name)
                    {
                        return name;
                    }

                    expression = member.Expression;
                    break;

                case ParenthesizedExpressionSyntax parenthesized:
                    expression = parenthesized.Expression;
                    break;

                default:
                    return null;
            }
        }

        return null;
    }

    private static string Snippet(SyntaxNode node, SourceText sourceText)
    {
        var span = node.Span;

        if (span.Length == 0)
        {
            return string.Empty;
        }

        var raw = sourceText.ToString(new TextSpan(span.Start, Math.Min(span.Length, SnippetSourceLength)));
        var builder = new StringBuilder(Math.Min(raw.Length, MaxSnippetLength));
        var pendingSpace = false;
        var truncated = raw.Length < span.Length;

        foreach (var character in raw)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                if (builder.Length >= MaxSnippetLength)
                {
                    truncated = true;
                    break;
                }

                builder.Append(' ');
                pendingSpace = false;
            }

            if (builder.Length >= MaxSnippetLength)
            {
                truncated = true;
                break;
            }

            builder.Append(character);
        }

        var text = builder.ToString();

        if (!truncated)
        {
            return text;
        }

        var cut = Math.Min(text.Length, MaxSnippetLength - 3);

        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return text[..cut] + "...";
    }
}
