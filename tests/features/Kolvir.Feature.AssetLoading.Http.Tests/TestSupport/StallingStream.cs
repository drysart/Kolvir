namespace Kolvir.Feature.AssetLoading.Http.Tests;

/// <summary>
/// A response body that never delivers: its first read blocks until something closes it.
/// </summary>
/// <remarks>
/// It is the dribbled body the deadline exists for. A real network stream blocks inside a synchronous
/// read and .NET cannot interrupt that, so the only thing that ends the wait is closing the stream -
/// which is what the transport's deadline does, and what this type lets a test observe.
/// </remarks>
internal sealed class StallingStream : Stream
{
    private readonly ManualResetEventSlim _closed = new(initialState: false);
    private int _disposeCount;

    /// <summary>True once something closed it.</summary>
    public bool IsClosed => _closed.IsSet;

    /// <inheritdoc/>
    public override bool CanRead => true;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException("A stalled body has no length.");

    /// <inheritdoc/>
    public override long Position
    {
        get => throw new NotSupportedException("A stalled body is not seekable.");
        set => throw new NotSupportedException("A stalled body is not seekable.");
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        _closed.Wait();

        throw new ObjectDisposedException(nameof(StallingStream), "The body was closed while a read was in it.");
    }

    /// <inheritdoc/>
    public override int Read(Span<byte> buffer)
    {
        _closed.Wait();

        throw new ObjectDisposedException(nameof(StallingStream), "The body was closed while a read was in it.");
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException("A stalled body is not seekable.");

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException("A stalled body is read only.");

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("A stalled body is read only.");

    /// <inheritdoc/>
    public override void Flush()
    {
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposeCount, 1) == 0)
        {
            _closed.Set();
        }

        base.Dispose(disposing);
    }
}
