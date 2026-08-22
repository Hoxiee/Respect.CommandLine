using Xunit;

namespace Respect.CommandLine.Tests;

/// <summary>
/// An <see cref="ICommandProvider"/> whose answers and call count the test controls.
/// </summary>
/// <remarks>
/// Providers are the seam a plugin host contributes through, and the two things worth asserting
/// about them are <em>when</em> they are consulted and <em>how often</em> — laziness and caching
/// are promises the registry makes, not implementation details. Hence the counter.
/// </remarks>
internal sealed class StubProvider(string sourceId, params CommandContribution[] contributions)
    : ICommandProvider
{
    private int _calls;

    /// <summary>Gets how many times this provider has been asked for its commands.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>
    /// Gets what to do when asked, overriding the fixed set of contributions.
    /// </summary>
    public Func<CancellationToken, ValueTask<IReadOnlyList<CommandContribution>>>? Behaviour { get; init; }

    /// <inheritdoc/>
    public string SourceId => sourceId;

    /// <inheritdoc/>
    public ValueTask<IReadOnlyList<CommandContribution>> GetCommandsAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);

        return Behaviour is null
            ? new ValueTask<IReadOnlyList<CommandContribution>>(contributions)
            : Behaviour(cancellationToken);
    }
}

/// <summary>
/// Shared assertions about catalogs.
/// </summary>
internal static class CatalogAssert
{
    /// <summary>
    /// Asserts that exactly one diagnostic carries the given code, and returns it.
    /// </summary>
    /// <param name="catalog">The catalog.</param>
    /// <param name="code">The expected code.</param>
    /// <returns>The diagnostic.</returns>
    internal static Diagnostic Only(CommandCatalog catalog, string code)
        => Assert.Single(catalog.Diagnostics.Where(diagnostic =>
            string.Equals(diagnostic.Code, code, StringComparison.Ordinal)));
}
