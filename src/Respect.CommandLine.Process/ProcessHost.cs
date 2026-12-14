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
    public static bool IsAvailable => Active.Value is not null;

    /// <summary>
    /// Calls a method on the host and waits for its answer.
    /// </summary>
    /// <param name="method">The method name to send; the host decides what methods it accepts.</param>
    /// <param name="payload">An opaque JSON payload, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the wait for the host's answer.</param>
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
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _invocationToken);
        var token = linked.Token;
        await _gate.WaitAsync(token).ConfigureAwait(false);

        try
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                throw new InvalidOperationException(
                    "The host call channel is closed after its command handler completed.");
            }

            var id = "host-" + (++_nextId).ToString(CultureInfo.InvariantCulture);
            _writer.Write(new ProcessMessage
            {
                Protocol = ProcessProtocol.Version,
                Type = "hostCall",
                Id = id,
                Method = method,
                Payload = payload,
            });

            while (true)
            {
                var line = await _reader.ReadLineAsync(token).ConfigureAwait(false);
                if (line is null)
                {
                    throw new InvalidOperationException(
                        $"The host closed its output while answering {method}.");
                }

                var message = ProcessProtocol.Deserialize(line);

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

                return message.Payload;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _closed, 1);
        _gate.Dispose();
    }
}
