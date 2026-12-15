using System.Globalization;
using System.Text.Json.Nodes;

namespace Respect.CommandLine;

/// <summary>
/// Handles a worker-to-host call while an invocation is running.
/// </summary>
/// <param name="method">The method name the worker asked for.</param>
/// <param name="payload">The opaque JSON payload, or <see langword="null"/> when none was sent.</param>
/// <param name="cancellationToken">Cancelled when the invocation is cancelled.</param>
/// <returns>The JSON result sent back to the worker, or <see langword="null"/>.</returns>
/// <remarks>
/// The handler runs in the host process while the worker waits. It may use the host's own
/// services and interaction surfaces, such as a terminal or graphical prompt; throwing reports a
/// failure to the worker without ending the process session.
/// </remarks>
public delegate ValueTask<JsonNode?> ProcessHostCallHandler(
    string method,
    JsonNode? payload,
    CancellationToken cancellationToken);

/// <summary>
/// The worker's channel back to its host while a handler is running.
/// </summary>
/// <remarks>
/// <para>
/// A handler invoked by <see cref="CommandWorker"/> can call back into the host through
/// <see cref="CallAsync"/>. This is how a worker delegates work that only the host can do, such as
/// asking the user a question, without sharing the host's command line or standard streams.
/// </para>
/// <para>
/// The channel is scoped to one handler invocation. <see cref="IsAvailable"/> is
/// <see langword="false"/> outside a handler, calls after the handler completes fail, and
/// concurrent calls are serialized. Do not retain a call past the handler's lifetime.
/// </para>
/// </remarks>
public static class ProcessHost
{
    private static readonly AsyncLocal<ProcessHostChannel?> Active = new();

    /// <summary>Gets whether the current handler can call back into its host.</summary>
    public static bool IsAvailable => Active.Value is { IsOpen: true };

    /// <summary>
    /// Calls a method on the host and waits for its answer.
    /// </summary>
    /// <param name="method">The method name to send; the host decides what methods it accepts.</param>
    /// <param name="payload">An opaque JSON payload, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">
    /// Cancels the call. Once a request has been sent, its reply is drained from the shared stream
    /// before cancellation is reported so a late answer cannot desynchronize the next call.
    /// </param>
    /// <returns>The result supplied by the host, or <see langword="null"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="method"/> is empty or whitespace.</exception>
    /// <exception cref="InvalidOperationException">
    /// No handler is active, the channel was closed when the handler finished, the host reported
    /// an error, or the host broke the protocol.
    /// </exception>
    public static ValueTask<JsonNode?> CallAsync(
        string method,
        JsonNode? payload = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(method);

        var channel = Active.Value
            ?? throw new InvalidOperationException(
                "Host calls are only available while a CommandWorker handler is running.");

        return channel.CallAsync(method, payload, cancellationToken);
    }

    internal static IDisposable Enter(
        ProcessLineReader reader,
        ProcessFrameWriter writer,
        CancellationToken invocationToken)
        => new Scope(new ProcessHostChannel(reader, writer, invocationToken), Active.Value);

    private sealed class Scope : IDisposable
    {
        private readonly ProcessHostChannel _channel;
        private readonly ProcessHostChannel? _previous;

        internal Scope(ProcessHostChannel channel, ProcessHostChannel? previous)
        {
            _channel = channel;
            _previous = previous;
            Active.Value = channel;
        }

        public void Dispose()
        {
            Active.Value = _previous;
            _channel.Dispose();
        }
    }
}

/// <summary>The per-invocation worker-to-host call channel.</summary>
internal sealed class ProcessHostChannel : IDisposable
{
    private readonly ProcessLineReader _reader;
    private readonly ProcessFrameWriter _writer;
    private readonly CancellationToken _invocationToken;
    private readonly CancellationTokenSource _closedSource = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _nextId;
    private int _closed;

    internal ProcessHostChannel(
        ProcessLineReader reader,
        ProcessFrameWriter writer,
        CancellationToken invocationToken)
    {
        _reader = reader;
        _writer = writer;
        _invocationToken = invocationToken;
    }

    internal async ValueTask<JsonNode?> CallAsync(
        string method,
        JsonNode? payload,
        CancellationToken cancellationToken)
    {
        EnsureOpen();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _invocationToken, _closedSource.Token);
        var token = linked.Token;

        try
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsClosedCancellation(cancellationToken))
        {
            throw Closed();
        }

        try
        {
            EnsureOpen();

            cancellationToken.ThrowIfCancellationRequested();
            _invocationToken.ThrowIfCancellationRequested();

            var id = "host-" + (++_nextId).ToString(CultureInfo.InvariantCulture);

            try
            {
                var frame = ProcessProtocol.Encode(new ProcessMessage
                {
                    Protocol = ProcessProtocol.Version,
                    Type = "hostCall",
                    Id = id,
                    Method = method,
                    Payload = payload,
                });
                using var send = CancellationTokenSource.CreateLinkedTokenSource(
                    _invocationToken, _closedSource.Token);
                await _writer.WriteFrameAsync(frame, send.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (IsClosedCancellation(cancellationToken))
            {
                throw Closed();
            }
            catch (ProcessProtocolException exception)
            {
                throw new InvalidOperationException(exception.Message, exception);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                throw new InvalidOperationException(
                    $"The host call channel closed while sending {method}: {exception.Message}", exception);
            }

            // Once the request is on the wire the host will answer exactly once. A per-call
            // cancellation token must not abandon that reply on the shared stream: the answer
            // would become the next request's response. Keep draining with only the channel's
            // own lifetime tokens, then surface the caller's cancellation after the reply has
            // been consumed. The host invocation timeout kills the worker if no reply comes.
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(_closedSource.Token);
            var drainToken = drain.Token;

            while (true)
            {
                string? line;

                try
                {
                    line = await _reader.ReadLineAsync(drainToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (IsClosedCancellation(cancellationToken))
                {
                    throw Closed();
                }
                catch (ProcessProtocolException exception)
                {
                    throw new InvalidOperationException(exception.Message, exception);
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException)
                {
                    throw new InvalidOperationException(
                        $"The host call channel closed while awaiting {method}: {exception.Message}", exception);
                }

                EnsureOpen();

                if (line is null)
                {
                    throw new InvalidOperationException(
                        $"The host closed its output while answering {method}.");
                }

                ProcessMessage message;

                try
                {
                    message = ProcessProtocol.Deserialize(line);
                }
                catch (ProcessProtocolException exception)
                {
                    throw new InvalidOperationException(exception.Message, exception);
                }

                if (message.Protocol != ProcessProtocol.Version)
                {
                    throw new InvalidOperationException(
                        $"The host sent protocol version {message.Protocol}; this worker speaks {ProcessProtocol.Version}.");
                }

                if (!string.Equals(message.Id, id, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"The host answered '{message.Id ?? "<no id>"}' while this worker waited for '{id}'.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                _invocationToken.ThrowIfCancellationRequested();

                if (message.Type == "error")
                {
                    throw new InvalidOperationException(
                        message.Message ?? $"The host failed {method}.");
                }

                if (message.Type != "hostCallResult")
                {
                    throw new InvalidOperationException(
                        $"The host sent a '{message.Type}' frame while this worker waited for a host call result.");
                }

                EnsureOpen();
                return message.Payload;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal bool IsOpen => Volatile.Read(ref _closed) == 0;

    public void Dispose()
    {
        // Do not dispose the semaphore or the token source: a background task that retained the
        // AsyncLocal channel may still be waiting on them. Closing cancels any in-flight read and
        // turns later calls into a clear InvalidOperationException instead of ObjectDisposedException.
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _closedSource.Cancel();
        }
    }

    private bool IsClosedCancellation(CancellationToken cancellationToken)
        => Volatile.Read(ref _closed) != 0
            && !cancellationToken.IsCancellationRequested
            && !_invocationToken.IsCancellationRequested;

    private static InvalidOperationException Closed()
        => new("The host call channel is closed after its command handler completed.");

    private void EnsureOpen()
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            throw Closed();
        }
    }
}
