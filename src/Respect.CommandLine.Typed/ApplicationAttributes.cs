namespace Respect.CommandLine.Typed;

/// <summary>
/// Marks a partial class as the entry point for a source-generated typed application.
/// </summary>
/// <remarks>
/// The generator collects every <see cref="CommandAttribute"/> type in the compilation, requires
/// each one to declare a <see cref="TypedHandlerAttribute"/>, and emits
/// <c>CreateBuilder</c>, <c>Build</c>, and <c>RunAsync</c> members on the marked partial class.
/// A normal invocation routes to the selected command without materializing descriptors for
/// unrelated commands; help, version, JSON, and other full-pipeline paths fall back to the full
/// <see cref="StaticCommandLineApplication"/>.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class TypedApplicationAttribute : Attribute
{
    /// <summary>Initializes the attribute with the program name shown in help and used as the source id.</summary>
    /// <param name="name">The program name.</param>
    public TypedApplicationAttribute(string name)
    {
        Name = name;
    }

    /// <summary>Gets the program name.</summary>
    public string Name { get; }

    /// <summary>Gets or sets the version reported by <c>--version</c>.</summary>
    public string? Version { get; set; }

    /// <summary>Gets or sets the one-line summary shown in root help.</summary>
    public string? Summary { get; set; }

    /// <summary>Gets or sets the longer description shown in root help.</summary>
    public string? Description { get; set; }
}

/// <summary>
/// Names the handler a generated typed application constructs for a command.
/// </summary>
/// <remarks>
/// The handler type must have an accessible parameterless constructor and implement
/// <see cref="ITypedCommandHandler{TArgs}"/> for the marked command. An unbound generic handler
/// with one type parameter is closed over the command arguments type by the generator.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class TypedHandlerAttribute : Attribute
{
    /// <summary>Initializes the attribute with the handler type.</summary>
    /// <param name="handlerType">The handler type, either closed or an unbound generic definition with one parameter.</param>
    public TypedHandlerAttribute(Type handlerType)
    {
        HandlerType = handlerType;
    }

    /// <summary>Gets the handler type.</summary>
    public Type HandlerType { get; }
}
