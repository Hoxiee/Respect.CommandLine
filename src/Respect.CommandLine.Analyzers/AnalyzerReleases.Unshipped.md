; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
RCLM001 | Respect.CommandLine.Migration | Info | System.CommandLine using directive
RCLM002 | Respect.CommandLine.Migration | Info | RootCommand usage
RCLM003 | Respect.CommandLine.Migration | Info | Command usage
RCLM004 | Respect.CommandLine.Migration | Info | Option usage
RCLM005 | Respect.CommandLine.Migration | Info | Argument usage
RCLM006 | Respect.CommandLine.Migration | Warning | SetAction/SetHandler usage
RCLM007 | Respect.CommandLine.Migration | Info | AddOption/AddArgument usage
RCLM008 | Respect.CommandLine.Migration | Info | AddCommand usage
RCLM009 | Respect.CommandLine.Migration | Info | Add/collection Add usage
RCLM010 | Respect.CommandLine.Migration | Warning | Parse/Invoke usage
RCLM011 | Respect.CommandLine.Migration | Warning | ParseResult.GetValue usage
RCLM012 | Respect.CommandLine.Migration | Warning | ParseResult type usage
RCLM013 | Respect.CommandLine.Migration | Warning | ParserConfiguration/CommandLineBuilder usage
RCLM014 | Respect.CommandLine.Migration | Info | SplitCommandLine usage
RCLM015 | Respect.CommandLine.Migration | Warning | Validator usage
RCLM016 | Respect.CommandLine.Migration | Info | Completion usage
RCLM017 | Respect.CommandLine.Migration | Info | Alias usage
RCLM018 | Respect.CommandLine.Migration | Warning | Directive usage
RCLM019 | Respect.CommandLine.Migration | Info | ArgumentArity/Arity usage
RCLM020 | Respect.CommandLine.Migration | Warning | ResponseFileTokenReplacer usage
RCLM021 | Respect.CommandLine.Migration | Info | InvocationConfiguration/InvocationContext usage
RCLM022 | Respect.CommandLine.Migration | Info | AllowedValues usage
RCLM023 | Respect.CommandLine.Migration | Info | Recursive usage
RCLM024 | Respect.CommandLine.Migration | Info | TreatUnmatchedTokensAsErrors usage
