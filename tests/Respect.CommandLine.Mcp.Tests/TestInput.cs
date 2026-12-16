using System.Text;
using System.Text.Json.Nodes;

namespace Respect.CommandLine.Mcp.Tests;

/// <summary>
/// A stream a test can append lines to while the server reads, for interactive cancellation tests.
/// </summary>
internal sealed class AppendableInputStream : Stream
{
    private readonly object _gate = new();
    private readonly Queue<byte> _bytes = new();
    private TaskCompletionSource _available = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _completed;
    private bool _disposed;

    internal void AppendLine(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");

        lock (_gate)
        {
            foreach (var value in bytes)
            {
                _bytes.Enqueue(value);
            }

            _available.TrySetResult();
        }
    }

    internal void CompleteInput()
    {
        lock (_gate)
        {
            _completed = true;
            _available.TrySetResult();
        }
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task wait;

            lock (_gate)
            {
                if (_bytes.Count > 0)
                {
                    var read = Math.Min(buffer.Length, _bytes.Count);

                    for (var index = 0; index < read; index++)
                    {
                        buffer.Span[index] = _bytes.Dequeue();
                    }

                    return read;
                }

                if (_completed)
                {
                    return 0;
                }

                if (_available.Task.IsCompleted)
                {
                    _available = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                wait = _available.Task;
            }

            await wait.WaitAsync(cancellationToken);
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _completed = true;
            _available.TrySetResult();
        }

        base.Dispose(disposing);
    }
}

/// <summary>
/// An output stream a test can inspect between frames, used for server-initiated requests.
/// </summary>
internal sealed class ObservableOutputStream : Stream
{
    private readonly object _gate = new();
    private readonly MemoryStream _buffer = new();
    private readonly SemaphoreSlim _changed = new(0);
    private bool _disposed;

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _buffer.Write(buffer, offset, count);
        }

        _changed.Release();
    }

    public override ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Write(buffer.ToArray(), 0, buffer.Length);
        return ValueTask.CompletedTask;
    }

    internal IReadOnlyList<JsonObject> Messages()
    {
        string[] lines;

        lock (_gate)
        {
            var length = (int)_buffer.Length;
            var bytes = _buffer.GetBuffer();
            var lastNewline = -1;

            for (var index = length - 1; index >= 0; index--)
            {
                if (bytes[index] == (byte)'\n')
                {
                    lastNewline = index;
                    break;
                }
            }

            if (lastNewline < 0)
            {
                return Array.Empty<JsonObject>();
            }

            lines = Encoding.UTF8.GetString(bytes, 0, lastNewline + 1)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        var messages = new List<JsonObject>(lines.Length);

        foreach (var line in lines)
        {
            messages.Add(JsonNode.Parse(line)!.AsObject());
        }

        return messages;
    }

    internal async Task<JsonObject> WaitForMessageAsync(
        Func<JsonObject, bool> predicate,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));

        while (true)
        {
            foreach (var message in Messages())
            {
                if (predicate(message))
                {
                    return message;
                }
            }

            try
            {
                await _changed.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out waiting for an MCP message.");
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        if (disposing)
        {
            _buffer.Dispose();
            _changed.Dispose();
        }

        base.Dispose(disposing);
    }
}
