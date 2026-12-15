using System.Text;

namespace Respect.CommandLine.Mcp.Tests;

/// <summary>
/// A stream a test can append lines to while the server reads, for interactive cancellation tests.
/// </summary>
internal sealed class AppendableInputStream : Stream
{
    private readonly object _gate = new();
    private readonly Queue<byte> _bytes = new();
    private readonly TaskCompletionSource _available = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
