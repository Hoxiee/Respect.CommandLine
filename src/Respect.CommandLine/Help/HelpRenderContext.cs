namespace Respect.CommandLine;

/// <summary>
/// Renders an application's human-readable help instead of the built-in text renderer.
/// </summary>
/// <param name="context">The resolved request, its model, and the output destination.</param>
/// <returns>
/// <see langword="true"/> when the renderer wrote the page; <see langword="false"/> to let the
/// built-in text renderer produce it instead.
/// </returns>
/// <remarks>
/// The hook runs only for prose help. Machine-readable help (<c>--help --json</c>) remains the
/// engine's JSON document and never calls a custom renderer. Routing, standard-option ownership,
/// diagnostics, exit codes, and the bare-invocation rule stay with the application; the renderer
/// owns presentation only.
/// </remarks>
public delegate bool HelpRenderer(HelpRenderContext context);

/// <summary>
/// What a custom <see cref="HelpRenderer"/> receives for one help request.
/// </summary>
/// <remarks>
/// The context is a snapshot of the run that asked for help. A renderer that returns
/// <see langword="false"/> must not have written to <see cref="Output"/>; the engine falls back to
/// its own renderer and the caller sees only one page.
/// </remarks>
public sealed record HelpRenderContext
{
    /// <summary>Gets the resolved help request, including effective syntax and shadowed commands.</summary>
    public required HelpRequest Request { get; init; }

    /// <summary>Gets the help model built from <see cref="Request"/>.</summary>
    public required HelpModel Model { get; init; }

    /// <summary>Gets the output destination for this run.</summary>
    /// <remarks>
    /// In prose help this is the application's standard-output channel. Use <see cref="IOutput.Width"/>
    /// and <see cref="IOutput.SupportsColor"/> rather than probing the terminal again, so custom
    /// rendering agrees with <c>--no-color</c> and redirection.
    /// </remarks>
    public required IOutput Output { get; init; }

    /// <summary>Gets the immutable options the application was built with.</summary>
    public required ApplicationOptions Options { get; init; }

    /// <summary>Gets the immutable catalog the request was resolved against.</summary>
    /// <remarks>
    /// Hosts that render a richer home or directory page read roots, children, visibility, and
    /// catalog diagnostics from here instead of requesting another snapshot.
    /// </remarks>
    public required CommandCatalog Catalog { get; init; }

    /// <summary>
    /// Gets a value indicating whether the request documents the application root rather than
    /// one of its commands.
    /// </summary>
    public bool IsRoot { get; init; }

    /// <summary>
    /// Gets a value indicating whether the user explicitly asked for help.
    /// </summary>
    /// <remarks>
    /// <see langword="false"/> for the default root page shown by a bare invocation (including
    /// one carrying only global switches); <see langword="true"/> for <c>--help</c>,
    /// <c>-h</c>, or a command-local help option. A host can use this to show a landing page on
    /// bare invocation and a full directory for an explicit help request.
    /// </remarks>
    public bool IsExplicitHelp { get; init; }
}
