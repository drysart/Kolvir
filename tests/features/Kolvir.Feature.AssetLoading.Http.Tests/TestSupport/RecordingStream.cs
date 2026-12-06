namespace Kolvir.Feature.AssetLoading.Http.Tests;

/// <summary>
/// A response body a test can watch: it counts how many times it was closed and says whether it is
/// still readable.
/// </summary>
/// <remarks>
/// The ownership rules are the part of the split that fails as a stuck connection rather than as a
/// wrong value, so the proof is a stream that notices when it is closed and when it is not
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md risk 2).
/// </remarks>
internal sealed class RecordingStream : Stream
{
    private readonly MemoryStream _inner;

    /// <summary>Wraps bytes as a body that records its own disposal.</summary>
    /// <param name="bytes">What the body contains.</param>
    public RecordingStream(byte[] bytes) => _inner = new MemoryStream(bytes);

    /// <summary>How many times this stream was disposed.</summary>
    public int DisposeCount { get; private set; }

    /// <summary>True while nothing has closed it.</summary>
    public bool IsOpen => DisposeCount == 0;

    /// <inheritdoc/>
    public override bool CanRead => IsOpen;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException("A recording body is not seekable.");

    /// <inheritdoc/>
    public override long Position
    {
        get => throw new NotSupportedException("A recording body is not seekable.");
        set => throw new NotSupportedException("A recording body is not seekable.");
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(!IsOpen, this);

        return _inner.Read(buffer, offset, count);
    }

    /// <inheritdoc/>
    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(!IsOpen, this);

        return _inner.Read(buffer);
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException("A recording body is not seekable.");

    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException("A recording body is read only.");

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("A recording body is read only.");

    /// <inheritdoc/>
    public override void Flush()
    {
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing && IsOpen)
        {
            DisposeCount++;
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
