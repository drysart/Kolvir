namespace Kolvir.Feature.AssetLoading.Http.Tests;

/// <summary>
/// A response body that delivers one initial chunk and then waits until a test releases the rest.
/// </summary>
/// <remarks>
/// It makes "mid-body" a real state rather than a race: the first read completes and the pump has a
/// prefix buffered, while the body stays open so another handle can join the same in-flight fetch.
/// </remarks>
internal sealed class GatedStream : Stream
{
    private readonly byte[] _bytes;
    private readonly int _firstChunk;
    private readonly TaskCompletionSource _firstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _position;
    private int _firstReadDone;
    private int _disposeCount;

    /// <summary>Wraps bytes as a gated body.</summary>
    /// <param name="bytes">The full body.</param>
    /// <param name="firstChunk">How many bytes the first read delivers before waiting.</param>
    public GatedStream(byte[] bytes, int firstChunk)
    {
        _bytes = bytes;
        _firstChunk = firstChunk;
    }

    /// <summary>Completes when the first chunk has been handed out.</summary>
    public Task FirstReadCompleted => _firstRead.Task;

    /// <summary>The cancellation token the pump last read with, for observing an abort.</summary>
    public CancellationToken LastReadToken { get; private set; }

    /// <summary>True once the body was disposed.</summary>
    public bool IsClosed => Volatile.Read(ref _disposeCount) != 0;

    /// <summary>The first chunk's bytes.</summary>
    public byte[] FirstBytes => _bytes.AsSpan(0, Math.Min(_firstChunk, _bytes.Length)).ToArray();

    /// <summary>Lets the rest of the body arrive.</summary>
    public void Release() => _released.TrySetResult();

    /// <inheritdoc/>
    public override bool CanRead => !IsClosed;

    /// <inheritdoc/>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException("A gated body has no length to ask for here.");

    /// <inheritdoc/>
    public override long Position
    {
        get => throw new NotSupportedException("A gated body is not seekable.");
        set => throw new NotSupportedException("A gated body is not seekable.");
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    /// <inheritdoc/>
    public override int Read(Span<byte> buffer)
    {
        byte[] temporary = new byte[buffer.Length];
        int read = ReadAsync(temporary.AsMemory()).AsTask().GetAwaiter().GetResult();
        temporary.AsSpan(0, read).CopyTo(buffer);

        return read;
    }

    /// <inheritdoc/>
    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc/>
    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        LastReadToken = cancellationToken;
        ObjectDisposedException.ThrowIf(IsClosed, this);

        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (Interlocked.Exchange(ref _firstReadDone, 1) == 0)
        {
            int take = Math.Min(Math.Min(_firstChunk, _bytes.Length), buffer.Length);

            if (take > 0)
            {
                _bytes.AsSpan(0, take).CopyTo(buffer.Span);
                _position = take;
                _firstRead.TrySetResult();

                return take;
            }

            _firstRead.TrySetResult();
        }

        await _released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        ObjectDisposedException.ThrowIf(IsClosed, this);

        if (_position >= _bytes.Length)
        {
            return 0;
        }

        int remaining = _bytes.Length - _position;
        int read = Math.Min(Math.Min(remaining, 4096), buffer.Length);

        _bytes.AsSpan(_position, read).CopyTo(buffer.Span);
        _position += read;

        return read;
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException("A gated body is not seekable.");

    /// <inheritdoc/>
    public override void SetLength(long value) =>
        throw new NotSupportedException("A gated body is read only.");

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("A gated body is read only.");

    /// <inheritdoc/>
    public override void Flush()
    {
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposeCount, 1) == 0)
        {
            _released.TrySetResult();
            _firstRead.TrySetResult();
        }

        base.Dispose(disposing);
    }
}
