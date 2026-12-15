using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Respect.CommandLine;

/// <summary>
/// Completes a command line, asking host-registered providers when a descriptor calls for one.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="CompletionEngine"/> is a pure function and cannot run anybody's code; when a value
/// says it is completed by a provider, the engine returns the question instead of an answer. This
/// class is where that question gets asked, and it is therefore the only impure part of completion.
/// </para>
/// <para>
/// A provider is host code running inside a keypress, so it is given a deadline and its failures
/// are contained. A completion that hangs the terminal is worse than a completion that offers
/// nothing.
/// </para>
/// </remarks>
public sealed class CompletionService
{
    /// <summary>The number of candidates a result carries when the host does not choose one.</summary>
    public const int DefaultMaxItems = 1000;

    /// <summary>The deadline a provider gets when the host does not choose one.</summary>
    public static readonly TimeSpan DefaultProviderTimeout = TimeSpan.FromSeconds(2);

    private readonly FrozenDictionary<string, ICompletionProvider> _providers;

    /// <summary>
    /// Initialises a new instance of the <see cref="CompletionService"/> class.
    /// </summary>
    /// <param name="providers">
    /// The providers <see cref="CompletionHint.Provider"/> may name, or <see langword="null"/> for
    /// none.
    /// </param>
    /// <exception cref="ArgumentException">
    /// Two providers share a name, or a provider has no name. Both are host mistakes that would
    /// otherwise show up as a value that silently completes to the wrong thing.
    /// </exception>
    public CompletionService(IEnumerable<ICompletionProvider>? providers = null)
    {
        var map = new Dictionary<string, ICompletionProvider>(StringComparer.Ordinal);

        foreach (var provider in providers ?? [])
        {
            ArgumentNullException.ThrowIfNull(provider);

            if (string.IsNullOrWhiteSpace(provider.Name))
            {
                throw new ArgumentException(
                    $"The completion provider of type '{provider.GetType()}' has no name.", nameof(providers));
            }

            if (!map.TryAdd(provider.Name, provider))
            {
                throw new ArgumentException(
                    $"More than one completion provider is named '{provider.Name}'.", nameof(providers));
            }
        }

        _providers = map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    /// <summary>
    /// Gets how long a provider is given before its answer is abandoned.
    /// </summary>
    /// <remarks>
    /// The default is deliberately short. This runs while the user is holding Tab, and a shell that
    /// stops responding teaches people not to press it.
    /// </remarks>
    public TimeSpan ProviderTimeout { get; init; } = DefaultProviderTimeout;

    /// <summary>
    /// Gets the most candidates a result may carry, or <c>0</c> (or a negative value) for no limit.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The engine itself never produces an unbounded list — its candidates come from a descriptor —
    /// but a provider is host code and can answer with a catalogue of anything. A menu that a
    /// person has to scroll through is not a completion, and the shell has no way to say that half
    /// of what arrived was dropped, so the limit is applied here, once, at the only layer that sees
    /// both sources.
    /// </para>
    /// <para>
    /// The default is <see cref="DefaultMaxItems"/>. A host that really does want every item sets
    /// this to <c>0</c>.
    /// </para>
    /// </remarks>
    public int MaxItems { get; init; } = DefaultMaxItems;

    /// <summary>Gets the names of the registered providers.</summary>
    public ImmutableArray<string> ProviderNames => [.. _providers.Keys];

    /// <summary>
    /// Completes a command line.
    /// </summary>
    /// <param name="request">The words typed and the catalog to complete against.</param>
    /// <param name="cancellationToken">The token to observe.</param>
    /// <returns>The candidates and the directives, with any provider already consulted.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    public async ValueTask<CompletionResult> CompleteAsync(
        CompletionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var result = CompletionEngine.Complete(request);

        if (result.PendingProvider is not { } context)
        {
            return Limit(result);
        }

        if (!_providers.TryGetValue(context.Provider, out var provider))
        {
            // The descriptor names a provider this host does not have. There is no channel to
            // report that during a keypress, and falling back to filenames would be a guess
            // dressed as an answer, so the honest result is nothing.
            return Limit(result with
            {
                PendingProvider = null,
                PendingPrefix = string.Empty,
                InsertionPrefix = string.Empty,
            });
        }

        var items = await AskAsync(provider, context, cancellationToken).ConfigureAwait(false);

        return items is null
            ? CompletionResult.Failed

            // Respelled the way the engine spells its own: a provider answers about the value, and
            // `--branch=ma' is a token whose head the shell will replace along with the value.
            : Limit(result with
            {
                Items = CompletionEngine.Requalify(items.Value, result.PendingPrefix),
                PendingProvider = null,
                PendingPrefix = string.Empty,
                InsertionPrefix = string.Empty,
            });
    }

    /// <summary>Truncates a finished answer to <see cref="MaxItems"/> candidates.</summary>
    private CompletionResult Limit(CompletionResult result)
        => MaxItems <= 0 || result.Items.Length <= MaxItems
            ? result
            : result with { Items = result.Items.Slice(0, MaxItems) };

    /// <summary>
    /// Asks a provider, returning <see langword="null"/> when it failed or ran out of time.
    /// </summary>
    private async ValueTask<ImmutableArray<CompletionItem>?> AskAsync(
        ICompletionProvider provider, CompletionContext context, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var timeout = ProviderTimeout > TimeSpan.Zero ? ProviderTimeout : TimeSpan.Zero;

        deadline.CancelAfter(timeout);

        try
        {
            var task = provider.GetItemsAsync(context, deadline.Token).AsTask();

            // A provider that ignores the token would otherwise hang the keypress forever. Keep
            // the abandoned task's eventual fault observed; the shell has already stopped caring.
            _ = task.ContinueWith(
                static completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            // The token asks a cooperative provider to stop; it does not make a provider that
            // ignores the token return. WaitAsync is the independent bound a shell keypress needs.
            var items = await task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);

            return RemoveNulls(items);
        }
        catch (TimeoutException)
        {
            // The provider is still running, but its answer is now too late to be useful. Observe
            // a later fault so an abandoned task cannot become an unobserved exception.
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The provider's own deadline, not the caller's. Its answer is late, which here means
            // it does not exist.
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A provider is somebody else's code, and a bug in it must not take down the shell
            // integration of every other value on the line.
            return null;
        }
    }

    private static ImmutableArray<CompletionItem> RemoveNulls(ImmutableArray<CompletionItem> items)
    {
        if (items.IsDefaultOrEmpty)
        {
            return [];
        }

        var sawNull = false;

        foreach (var item in items)
        {
            if (item is null)
            {
                sawNull = true;
                break;
            }
        }

        if (!sawNull)
        {
            return items;
        }

        var cleaned = ImmutableArray.CreateBuilder<CompletionItem>(items.Length);

        foreach (var item in items)
        {
            if (item is not null)
            {
                cleaned.Add(item);
            }
        }

        return cleaned.ToImmutable();
    }
}
