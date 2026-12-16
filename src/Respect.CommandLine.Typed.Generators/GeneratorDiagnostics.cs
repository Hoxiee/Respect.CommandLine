using Microsoft.CodeAnalysis;

namespace Respect.CommandLine.Typed.Generators;

internal static class GeneratorDiagnostics
{
    private const string Category = "Respect.CommandLine.Typed";

    public static readonly DiagnosticDescriptor InvalidCommandShape = Create(
        "RCLT001",
        "Invalid typed command declaration",
        "Typed command declaration is invalid: {0}");

    public static readonly DiagnosticDescriptor UnsupportedProperty = Create(
        "RCLT002",
        "Unsupported typed binding",
        "Typed binding is not supported: {0}");

    public static readonly DiagnosticDescriptor NameCollision = Create(
        "RCLT003",
        "Typed command name collision",
        "Typed command name collision: {0}");

    public static readonly DiagnosticDescriptor InvalidPassthrough = Create(
        "RCLT004",
        "Invalid passthrough binding",
        "Passthrough binding is invalid: {0}");

    public static readonly DiagnosticDescriptor InvalidCompletion = Create(
        "RCLT005",
        "Invalid completion configuration",
        "Completion configuration is invalid: {0}");

    public static readonly DiagnosticDescriptor InvalidConverter = Create(
        "RCLT006",
        "Invalid value converter",
        "Value converter is invalid: {0}");

    public static readonly DiagnosticDescriptor InvalidEnum = Create(
        "RCLT007",
        "Invalid enum binding",
        "Enum binding is invalid: {0}");

    public static readonly DiagnosticDescriptor GeneratedMemberCollision = Create(
        "RCLT008",
        "Generated member collision",
        "Generated member collision: {0}");

    public static readonly DiagnosticDescriptor InvalidAttributeUse = Create(
        "RCLT009",
        "Invalid typed command attribute use",
        "Typed command attribute use is invalid: {0}");

    public static readonly DiagnosticDescriptor InvalidOutputType = Create(
        "RCLT010",
        "Invalid typed command output type",
        "Typed command output type is invalid: {0}");

    public static readonly DiagnosticDescriptor InvalidHandler = Create(
        "RCLT011",
        "Invalid typed handler declaration",
        "Typed handler declaration is invalid: {0}");

    public static readonly DiagnosticDescriptor MissingHandler = Create(
        "RCLT012",
        "Missing typed handler declaration",
        "Typed application requires a handler: {0}");

    public static readonly DiagnosticDescriptor InvalidApplication = Create(
        "RCLT013",
        "Invalid typed application declaration",
        "Typed application declaration is invalid: {0}");

    private static DiagnosticDescriptor Create(string id, string title, string message)
        => new(id, title, message, Category, DiagnosticSeverity.Error, isEnabledByDefault: true);
}
