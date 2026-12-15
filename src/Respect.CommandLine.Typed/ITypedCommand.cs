using System.Collections.Immutable;

namespace Respect.CommandLine.Typed;

/// <summary>
/// The static contract a typed command partial type implements through the source generator.
/// </summary>
/// <typeparam name="TArgs">The generated arguments type itself.</typeparam>
/// <remarks>
/// The members are static so that a host can read a declaration and create a handler without
/// allocating an argument instance. A <see cref="CommandDescriptor"/> stays pure data: no
/// delegates, no <see cref="Type"/> references, and no reflection-based conversion.
/// </remarks>
public interface ITypedCommand<TArgs>
    where TArgs : class, ITypedCommand<TArgs>
{
    /// <summary>Gets the generated descriptor for this command.</summary>
    static abstract CommandDescriptor Descriptor { get; }

    /// <summary>Gets the custom value converters declared by this command.</summary>
    static abstract ImmutableArray<IValueConverter> Converters { get; }

    /// <summary>Gets the completion providers declared by this command.</summary>
    static abstract ImmutableArray<ICompletionProvider> CompletionProviders { get; }

    /// <summary>
    /// Attempts to bind parsed values into a typed argument instance.
    /// </summary>
    /// <param name="values">The parsed and converted values for this invocation.</param>
    /// <param name="arguments">The bound arguments on success, or <see langword="null"/> on failure.</param>
    /// <param name="diagnostic">The reason binding failed, or <see langword="null"/> on success.</param>
    /// <returns><see langword="true"/> when every declared value matched the generated binder.</returns>
    static abstract bool TryBind(IParsedValues values, out TArgs arguments, out Diagnostic? diagnostic);
}
