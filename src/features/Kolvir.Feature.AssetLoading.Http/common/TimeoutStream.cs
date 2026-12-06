namespace Kolvir.Feature.AssetLoading.Http;

/// <summary>
/// The response body, with the fetch's deadline still attached to it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this exists at all.</b> A transport that hands back a stream has its body read after
/// <c>FetchAsync</c> returns, by a decoder, possibly on another thread. A deadline left on the token
/// the request was sent with would cover only the headers, and a body that stalled after them would
/// hang the decode forever (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D3 and risk 3).
/// </para>
/// <para>
/// <b>One deadline, one owner.</b> The deadline covers the bytes the framework reads: the headers plus
/// whatever the first decoder takes before handing over. Disposing this stream cancels the deadline and
/// closes the response; <see cref="Disarm"/> - which the content calls when a decoder detaches - stops
/// the deadline and leaves the stream readable, so a streamed clip plays at its own pace with nothing
/// left to cancel it half way through.
/// </para>
/// <para>
/// <b>A stalled read fails rather than hanging.</b> A synchronous read blocks inside the inner stream
/// and .NET cannot interrupt it, so the deadline does the only thing that works: it disposes the stream
/// the read is blocked on. The read then ends with an exception, which this class reports as a
/// <see cref="TimeoutException"/> rather than as the <see cref="IOException"/> that closing the socket
/// produced.
/// </para>
/// </remarks>
internal sealed class TimeoutStream : Stream
{
    private readonly Stream _inner;
    private readonly HttpResponseMessage _response;
    private readonly CancellationTokenSource _deadline;
    private readonly string _uri;
    private readonly TimeSpan _timeout;
    private readonly CancellationTokenRegistration _registration;

    private int _timedOut;
    private int _disarmed;
    private int _disposed;

    /// <summary>Takes the response body, and watches the deadline that already started ticking.</summary>
    /// <param name="inner">The response body stream.</param>
    /// <param name="response">The response that owns it, disposed with this stream.</param>
    /// <param name="deadline">The fetch's deadline, created and armed before the request was sent so
    /// that the headers are covered too. This stream owns it from here.</param>
    /// <param name="uri">The URI, for the message a caller sees when the deadline fires.</param>
    /// <param name="timeout">The interval the deadline was armed with, for the same message.</param>
    public TimeoutStream(
        Stream inner,
        HttpResponseMessage response,
        CancellationTokenSource deadline,
        string uri,
        TimeSpan timeout)
    {
        _inner = inner;
        _response = response;
        _deadline = deadline;
        _uri = uri;
        _timeout = timeout;

        // Registering on an interval that has already fired runs the callback inside this call, which
        // is the case where the deadline ran out between the headers arriving and this object being
        // built: the stream is then already failing, and every read of it says so.
        _registration = deadline.Token.Register(static state => ((TimeoutStream)state!).OnDeadline(), this);
    }

    /// <inheritdoc/>
    public override bool CanRead => true;

    /// <inheritdoc/>
    /// <remarks>
    /// False whatever the inner stream says. A response body is forward-only by contract - a real one
    /// cannot be rewound, and a test's memory-backed body is the exception rather than the rule - so this
    /// stream never promises a position. A decoder that needs to look at the start twice buffers, which is
    /// what <c>ImageDataFactory</c> and <c>AudioClipFactory</c> already do for exactly this case.
    /// </remarks>
    public override bool CanSeek => false;

    /// <inheritdoc/>
    public override bool CanWrite => false;

    /// <inheritdoc/>
    public override long Length => throw new NotSupportedException("A response body has no length to ask for here.");

    /// <inheritdoc/>
    public override long Position
    {
        get => throw new NotSupportedException("A response body is read forwards.");
        set => throw new NotSupportedException("A response body is read forwards.");
    }

    /// <summary>Stops the deadline without closing anything, for a decoder that takes the stream over.
    /// </summary>
    /// <remarks>
    /// It is the detach path. After it the stream is an ordinary stream: no timer, no cancellation, and
    /// a consumer that reads it as slowly as it likes (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D3).
    /// </remarks>
    public void Disarm()
    {
        if (Interlocked.Exchange(ref _disarmed, 1) == 0)
        {
            StopDeadline();
        }
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
    {
        int read;

        try
        {
            read = _inner.Read(buffer, offset, count);
        }
        catch (Exception ex) when (IsDeadlineFailure(ex))
        {
            throw DeadlineReached();
        }

        ThrowIfTimedOut();

        return read;
    }

    /// <inheritdoc/>
    public override int Read(Span<byte> buffer)
    {
        int read;

        try
        {
            read = _inner.Read(buffer);
        }
        catch (Exception ex) when (IsDeadlineFailure(ex))
        {
            throw DeadlineReached();
        }

        ThrowIfTimedOut();

        return read;
    }

    /// <inheritdoc/>
    public override async Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken)
    {
        int read;

        try
        {
            read = await _inner.ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
        }
        catch (Exception ex) when (IsDeadlineFailure(ex))
        {
            throw DeadlineReached();
        }

        ThrowIfTimedOut();

        return read;
    }

    /// <inheritdoc/>
    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        int read;

        try
        {
            read = await _inner.ReadAsync(buffer, cancellationToken);
        }
        catch (Exception ex) when (IsDeadlineFailure(ex))
        {
            throw DeadlineReached();
        }

        ThrowIfTimedOut();

        return read;
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException("A response body is read forwards.");

    /// <inheritdoc/>
    public override void SetLength(long value) =>
        throw new NotSupportedException("A response body is read only.");

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("A response body is read only.");

    /// <inheritdoc/>
    public override void Flush()
    {
    }

    /// <summary>Stops the deadline and releases the response, which closes the body.</summary>
    /// <param name="disposing">True when called from <see cref="Stream.Dispose()"/>.</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Disarm();
            _response.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>Stops the timer and the registration that watches it.</summary>
    private void StopDeadline()
    {
        _registration.Dispose();

        try
        {
            _deadline.CancelAfter(System.Threading.Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // The deadline had already been released; there is no timer left to stop.
        }

        _deadline.Dispose();
    }

    /// <summary>Runs when the deadline fires: closes the stream a read may be blocked inside.</summary>
    private void OnDeadline()
    {
        Volatile.Write(ref _timedOut, 1);

        try
        {
            _response.Dispose();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException)
        {
            // Disposing a response somebody else is already disposing is not a failure this class
            // reports: the caller's answer is the TimeoutException, and this is the mechanism.
        }
    }

    /// <summary>True when an exception came from the deadline closing the stream rather than from the
    /// caller or from a real transport failure.</summary>
    /// <param name="error">What the inner stream threw.</param>
    private bool IsDeadlineFailure(Exception error) =>
        Volatile.Read(ref _timedOut) != 0
        && error is IOException or ObjectDisposedException or OperationCanceledException;

    /// <summary>Throws the caller's answer once the deadline has passed, even after a read that
    /// completed.</summary>
    private void ThrowIfTimedOut()
    {
        if (Volatile.Read(ref _timedOut) != 0)
        {
            throw DeadlineReached();
        }
    }

    /// <summary>The failure a caller sees when the body did not arrive in time.</summary>
    private TimeoutException DeadlineReached() =>
        new($"The response body for '{_uri}' was still arriving after {_timeout}.");
}
