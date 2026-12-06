namespace Kolvir.Feature.AssetLoading;

/// <summary>
/// The bytes one fetch produced, and the one place ownership of the stream is decided.
/// </summary>
/// <remarks>
/// <para>
/// <b>It owns the stream until either it is disposed or the stream is detached from it.</b> Those are
/// the only two ways the stream leaves, and disposal closes it exactly once and only while it is
/// still owned. The composed loader wraps its decode in a <c>using</c> over this object, so the whole
/// ownership story is five lines: the loader owns the content for the length of the decode, and a
/// decoder that needs the stream after that must detach it
/// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D3 and D4).
/// </para>
/// <para>
/// Three rules make that unambiguous, and each one exists because the alternative fails quietly:
/// </para>
/// <list type="bullet">
/// <item>
/// <b><see cref="Stream"/> throws after a detach.</b> A decoder that detached and then kept the
/// property is a programming error that reports itself at the first use, rather than an
/// <see cref="ObjectDisposedException"/> from a network stream a layer down.
/// </item>
/// <item>
/// <b><see cref="TryDetach"/> is one-way and returns false the second time.</b> There is no
/// detach-back: a decoder that decides it does not want the stream after detaching owns closing it.
/// </item>
/// <item>
/// <b>Disposing a detached content does nothing to the stream.</b> That is what makes the loader's
/// <c>using</c> safe on every path: after a detach it is a no-op, before it is the close.
/// </item>
/// </list>
/// <para>
/// It is <see cref="IDisposable"/> and not <see cref="IAsyncDisposable"/>: the HTTP response disposes
/// synchronously and so does a file handle. A transport that needed an async close would be an
/// additive change (D3).
/// </para>
/// </remarks>
public sealed class AssetContent : IDisposable
{
    private readonly object _sync = new();
    private readonly Action? _released;
    private readonly Action? _detached;

    private Stream? _stream;
    private bool _isDetached;
    private bool _isDisposed;
    private bool _releasedOnce;

    /// <summary>Takes ownership of a stream for the length of one decode.</summary>
    /// <param name="stream">The bytes. This object closes it on disposal unless it is detached.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    public AssetContent(Stream stream)
        : this(stream, released: null, detached: null)
    {
    }

    /// <summary>Takes ownership, and reports the hand-back to the transport that vended it.</summary>
    /// <param name="stream">The bytes.</param>
    /// <param name="released">Run once, when the content stops being the transport's: on disposal or
    /// on a detach. This is where a transport gives back the capacity slot the request took
    /// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D8), and it is what a transport of one's own needs;
    /// the methods are null-safe because most content is handed over by a transport that counts
    /// nothing.</param>
    /// <param name="detached">Run once, on a detach only, before the stream is handed to the decoder.
    /// This is where a transport stops a deadline that covered the bytes it read itself (D3).</param>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <remarks>
    /// Both delegates are called with no lock held and never re-entrantly: a transport that wakes
    /// other requests from one of them is doing what <see cref="IAssetFetch"/> describes, not
    /// something this class has to account for.
    /// </remarks>
    public AssetContent(Stream stream, Action? released, Action? detached)
    {
        ArgumentNullException.ThrowIfNull(stream);

        _stream = stream;
        _released = released;
        _detached = detached;
    }

    /// <summary>True once the stream has been handed to a decoder, whether or not that decoder kept
    /// it.</summary>
    public bool IsDetached
    {
        get
        {
            lock (_sync)
            {
                return _isDetached;
            }
        }
    }

    /// <summary>The bytes, while this object still owns them.</summary>
    /// <remarks>
    /// A decoder reads this inside <c>DecodeAsync</c> and needs no detach: the loader's
    /// <c>using</c> closes the stream as soon as the decode returns, which is the rule for a decoder
    /// that consumes the stream before returning. A decoder that keeps the stream past its return
    /// must have detached it (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D4).
    /// </remarks>
    /// <exception cref="InvalidOperationException">The stream was detached from this content, so
    /// reading the property after the hand-over is a decoder bug rather than a state.</exception>
    /// <exception cref="ObjectDisposedException">The content was disposed.</exception>
    public Stream Stream
    {
        get
        {
            lock (_sync)
            {
                if (_isDetached)
                {
                    throw new InvalidOperationException(
                        "The stream was detached from this AssetContent, so the content no longer has " +
                        "one. A decoder that detaches holds the stream it was handed.");
                }

                return _stream
                    ?? throw new ObjectDisposedException(nameof(AssetContent), "The content was disposed.");
            }
        }
    }

    /// <summary>Takes the stream out of this object, which stops being responsible for closing it.
    /// </summary>
    /// <param name="stream">The stream, on success. On failure it is <see cref="Stream.Null"/>, so a
    /// caller that ignores the return value cannot read through a null.</param>
    /// <returns><see langword="true"/> the first time; <see langword="false"/> on a second call, or
    /// after the content was disposed.</returns>
    /// <remarks>
    /// <para>
    /// Detaching is a transfer, not a view: the decoder that detaches owns closing the stream - in a
    /// <c>catch</c> as well as on the happy path, because the content will not clean up after it. A
    /// decoder that detaches and then fails must close what it took
    /// (dev-docs/ASSET-TRANSPORT-SPLIT-PLAN.md D4).
    /// </para>
    /// <para>
    /// The transport is told, so a request that is now a stream somebody else reads no longer counts
    /// against its limits - the alternative would hold a per-host slot for the length of a song and
    /// stall every image behind it (D8).
    /// </para>
    /// </remarks>
    public bool TryDetach(out Stream stream)
    {
        lock (_sync)
        {
            if (_isDetached || _isDisposed)
            {
                stream = Stream.Null;

                return false;
            }

            _isDetached = true;
            stream = _stream!;
            _stream = null;
        }

        _detached?.Invoke();
        Release();

        return true;
    }

    /// <summary>Closes the stream while this object still owns it; does nothing after a detach.</summary>
    public void Dispose()
    {
        Stream? owned;

        lock (_sync)
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            owned = _stream;
            _stream = null;
        }

        owned?.Dispose();
        Release();
    }

    /// <summary>Tells the transport once that this content is no longer its business.</summary>
    private void Release()
    {
        lock (_sync)
        {
            if (_releasedOnce)
            {
                return;
            }

            _releasedOnce = true;
        }

        _released?.Invoke();
    }
}
