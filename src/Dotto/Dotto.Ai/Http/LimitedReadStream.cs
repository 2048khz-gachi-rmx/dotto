namespace Dotto.Ai.Http;

/// <summary>
/// A read-only stream that fails the moment more than <c>maxBytes</c> has been read, so a hostile
/// or merely huge response costs a bounded amount of memory instead of being buffered whole and
/// checked afterwards.
/// </summary>
public sealed class LimitedReadStream(Stream inner, long maxBytes, string what, Action<long>? onRead = null)
    : Stream
{
    private long _read;

    /// <summary>Total bytes read so far, for callers that meter several streams together.</summary>
    public long BytesRead => _read;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        Track(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        Track(read);
        return read;
    }

    public override Task<int> ReadAsync(
        byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            inner.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync();
        await base.DisposeAsync();
    }

    private void Track(int read)
    {
        if (read <= 0)
            return;

        _read += read;
        onRead?.Invoke(read);
        if (_read > maxBytes)
        {
            throw new IOException(
                $"The {what} exceeded the {maxBytes:N0}-byte ceiling.");
        }
    }
}
