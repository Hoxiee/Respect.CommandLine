using System.Buffers;

namespace Respect.CommandLine;

/// <summary>
/// A compact UTF-8 JSON buffer that can be reused for transient serialization and can hand a
/// finished buffer to an immutable cache without copying it.
/// </summary>
internal sealed class McpBufferWriter : IBufferWriter<byte>
{
    private byte[] _buffer;
    private int _written;

    internal McpBufferWriter(int initialCapacity = 256)
    {
        _buffer = new byte[Math.Max(initialCapacity, 16)];
    }

    internal ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);

    internal ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    internal int WrittenCount => _written;

    internal void Clear() => _written = 0;

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsSpan(_written);
    }

    internal byte[] ToArray()
        => _buffer.AsSpan(0, _written).ToArray();

    internal McpSerializedJson ToSerializedJson()
        => new(_buffer, _written);

    private void Ensure(int sizeHint)
    {
        var hint = Math.Max(sizeHint, 1);
        var required = (long)_written + hint;

        if (required <= _buffer.Length)
        {
            return;
        }

        var newSize = (long)_buffer.Length;

        while (newSize < required)
        {
            newSize *= 2;
        }

        if (newSize > int.MaxValue)
        {
            newSize = required;
        }

        var next = new byte[(int)newSize];
        Buffer.BlockCopy(_buffer, 0, next, 0, _written);
        _buffer = next;
    }
}

/// <summary>
/// An immutable slice of a UTF-8 JSON buffer, shared by projection caches and transports.
/// </summary>
internal sealed class McpSerializedJson
{
    private readonly byte[] _buffer;
    private readonly int _length;

    internal McpSerializedJson(byte[] buffer, int length)
    {
        _buffer = buffer;
        _length = length;
    }

    internal ReadOnlyMemory<byte> Memory => _buffer.AsMemory(0, _length);

    internal ReadOnlySpan<byte> Span => _buffer.AsSpan(0, _length);
}

/// <summary>
/// A pooled transient UTF-8 JSON buffer for response serialization.
/// </summary>
internal sealed class McpPooledBufferWriter : IBufferWriter<byte>, IDisposable
{
    private byte[] _buffer;
    private int _written;

    internal McpPooledBufferWriter(int initialCapacity = 512)
    {
        _buffer = ArrayPool<byte>.Shared.Rent(Math.Max(initialCapacity, 16));
    }

    internal ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _written);

    internal ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    public void Advance(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        _written += count;
    }

    public Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsSpan(_written);
    }

    internal byte[] ToArray() => _buffer.AsSpan(0, _written).ToArray();

    public void Dispose()
    {
        var buffer = _buffer;
        _buffer = [];

        if (buffer.Length > 0)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void Ensure(int sizeHint)
    {
        var hint = Math.Max(sizeHint, 1);
        var required = (long)_written + hint;

        if (required <= _buffer.Length)
        {
            return;
        }

        var newSize = (long)_buffer.Length;

        while (newSize < required)
        {
            newSize *= 2;
        }

        if (newSize > int.MaxValue)
        {
            newSize = required;
        }

        var next = ArrayPool<byte>.Shared.Rent((int)newSize);
        Buffer.BlockCopy(_buffer, 0, next, 0, _written);
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = next;
    }
}
