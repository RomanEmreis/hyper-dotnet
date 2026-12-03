using System.Buffers;
using System.IO.Pipelines;

namespace HelloHyper.Hyper;

/// <summary>
/// Growable response buffer (pooled array) exposed as both <see cref="PipeWriter"/> and
/// <see cref="Stream"/>. Reused across requests; nothing is allocated per write/flush.
/// </summary>
internal sealed class ResponseBodyWriter : PipeWriter
{
    private const int MinSize = 512;
    private const int MaxRetainedSize = 64 * 1024;
    private static readonly ValueTask<FlushResult> s_flushed = new(new FlushResult(isCanceled: false, isCompleted: false));

    private byte[] _buffer = [];
    private int _written;
    private int _flushed;

    public ResponseBodyWriter() => Stream = new BodyStream(this);

    public Stream Stream { get; }
    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _written);

    /// <summary>Drops written data, keeps the buffer (used for error responses).</summary>
    public void Clear() => _written = _flushed = 0;

    /// <summary>Prepares for the next request; very large buffers go back to the pool.</summary>
    public void Reset()
    {
        _written = _flushed = 0;
        if (_buffer.Length > MaxRetainedSize)
        {
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = [];
        }
    }

    public override void Advance(int bytes)
    {
        if ((uint)bytes > (uint)(_buffer.Length - _written)) throw new ArgumentOutOfRangeException(nameof(bytes));
        _written += bytes;
    }

    public override Memory<byte> GetMemory(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsMemory(_written);
    }

    public override Span<byte> GetSpan(int sizeHint = 0)
    {
        Ensure(sizeHint);
        return _buffer.AsSpan(_written);
    }

    // System.Text.Json uses UnflushedBytes to decide when to flush while serializing.
    public override bool CanGetUnflushedBytes => true;
    public override long UnflushedBytes => _written - _flushed;

    public override ValueTask<FlushResult> FlushAsync(CancellationToken cancellationToken = default)
    {
        _flushed = _written;
        return s_flushed;
    }
    public override void CancelPendingFlush() { }
    public override void Complete(Exception? exception = null) { }

    public void Write(ReadOnlySpan<byte> data)
    {
        Ensure(data.Length);
        data.CopyTo(_buffer.AsSpan(_written));
        _written += data.Length;
    }

    private void Ensure(int sizeHint)
    {
        sizeHint = Math.Max(sizeHint, 1);
        if (_buffer.Length - _written >= sizeHint) return;

        var newSize = Math.Max(Math.Max(_buffer.Length * 2, _written + sizeHint), MinSize);
        var next = ArrayPool<byte>.Shared.Rent(newSize);
        _buffer.AsSpan(0, _written).CopyTo(next);
        if (_buffer.Length > 0) ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = next;
    }

    private sealed class BodyStream(ResponseBodyWriter writer) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count) => writer.Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer) => writer.Write(buffer);
        public override void WriteByte(byte value) => writer.Write([value]);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            writer.Write(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            writer.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override void Flush() { }
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>Read-only stream over a pooled request body buffer; reused across requests.</summary>
internal sealed class RequestBodyStream : Stream
{
    private byte[] _buffer = [];
    private int _length, _position;

    public void Set(ReadOnlySpan<byte> body)
    {
        if (_buffer.Length < body.Length)
        {
            Release();
            _buffer = ArrayPool<byte>.Shared.Rent(body.Length);
        }
        body.CopyTo(_buffer);
        (_length, _position) = (body.Length, 0);
    }

    public void Reset()
    {
        (_length, _position) = (0, 0);
        if (_buffer.Length > 64 * 1024) Release();
    }

    private void Release()
    {
        if (_buffer.Length > 0) ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = [];
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => _position; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> destination)
    {
        var n = Math.Min(destination.Length, _length - _position);
        _buffer.AsSpan(_position, n).CopyTo(destination);
        _position += n;
        return n;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken ct = default) => new(Read(destination.Span));
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => Task.FromResult(Read(buffer, offset, count));

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
