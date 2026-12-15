namespace Respect.CommandLine.Typed.Generators;

internal static class KnownNames
{
    public const string String = "string";
    public const string Boolean = "bool";
    public const string Int32 = "int";
    public const string Int64 = "long";
    public const string Char = "char";
    public const string SByte = "sbyte";
    public const string Byte = "byte";
    public const string Int16 = "short";
    public const string UInt16 = "ushort";
    public const string UInt32 = "uint";
    public const string UInt64 = "ulong";
    public const string Double = "double";
    public const string Single = "float";
    public const string Decimal = "decimal";
    public const string Guid = "guid";
    public const string Path = "path";
    public const string Uri = "uri";
    public const string Version = "version";
    public const string TimeSpan = "timespan";
    public const string DateTimeOffset = "datetime";
    public const string DateOnly = "dateonly";
    public const string TimeOnly = "timeonly";
}

internal enum CompletionKindValue
{
    None = 0,
    Values = 1,
    File = 2,
    Directory = 3,
    Command = 4,
    Custom = 5,
}
