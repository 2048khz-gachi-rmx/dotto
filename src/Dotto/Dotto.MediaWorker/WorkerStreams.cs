using Dotto.Common.Exceptions;

namespace Dotto.MediaWorker;

/// <summary>
/// Base for the bot's read-only, forward-only streams. Implements everything
/// <see cref="Stream"/> requires that they all answer the same way: no
/// seeking, no writing, no position.
/// </summary>
internal abstract class ReadOnlyForwardStream : Stream
{
    public override bool CanSeek => false;
    public override bool CanWrite => false;

    public sealed override long Position
    {
        get => throw new NotSupportedException("the stream is forward-only");
        set => throw new NotSupportedException();
    }

    public sealed override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public sealed override void SetLength(long value) => throw new NotSupportedException();
    public sealed override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }
}

/// <summary>Disposes the response/request/owned content when the body stream is closed.</summary>
internal sealed class ResponseOwningStream(
    Stream inner,
    HttpResponseMessage response,
    HttpRequestMessage request,
    IDisposable? ownedContent,
    TimeSpan idleTimeout,
    long length = -1,
    Action? onDispose = null) : ReadOnlyForwardStream
{
    private bool _disposed;

    public override bool CanRead => inner.CanRead;

    /// <summary>
    /// The encoded size the worker reported. The HTTP response stream has no
    /// length of its own.
    /// </summary>
    public override long Length
        => length >= 0 ? length : throw new NotSupportedException("the length is unknown");

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => StreamTimeouts.ReadAsync(inner, buffer, idleTimeout, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing)
        {
            _disposed = true;
            inner.Dispose();
            response.Dispose();
            request.Dispose();
            ownedContent?.Dispose();
            onDispose?.Invoke();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Delegates reads but never disposes the wrapped caller-owned stream.</summary>
internal sealed class NonDisposingStream(Stream inner) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => inner.Position = value;
    }

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => inner.ReadAsync(buffer, cancellationToken);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => inner.ReadAsync(buffer, offset, count, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => inner.Flush();

    protected override void Dispose(bool disposing) { }
    public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Wraps a read with an idle deadline so a stalling worker fails instead of hanging the caller.</summary>
internal static class StreamTimeouts
{
    public static async ValueTask<int> ReadAsync(
        Stream inner,
        Memory<byte> buffer,
        TimeSpan idleTimeout,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(idleTimeout);

        try
        {
            return await inner.ReadAsync(buffer, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ServiceUnavailableException("media worker");
        }
    }
}
