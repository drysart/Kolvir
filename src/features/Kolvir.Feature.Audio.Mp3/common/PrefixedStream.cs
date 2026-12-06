namespace Kolvir.Feature.Audio.Mp3;

/// <summary>
/// A stream that replays bytes already read and then continues from where they came from.
/// </summary>
/// <remarks>
/// <para>
/// <b>The open has to look at the first frame before the decoder gets the stream</b> - that is where
/// the length is, if the file declares one - and a stream that cannot seek cannot be rewound to look
/// again. So the bytes that were read are kept and replayed in front of the rest, which costs one
/// copy of the peek and nothing else.
/// </para>
/// <para>
/// It reads forwards only and reports <see cref="CanSeek"/> as false, because it wraps exactly the
/// streams that cannot seek: a stream that can is read directly by the caller and never comes here.
/// NLayer treats a non-seekable stream exactly this way, so nothing is lost by not forwarding a
/// capability the source does not have.
/// </para>
/// <para>
/// It owns nothing. Disposing it does not close the source, which is the rule every provider follows:
/// the clip decides when a stream closes, and for a failed open the caller still does.
/// </para>
/// </remarks>
internal sealed class PrefixedStream(ReadOnlyMemory<byte> prefix, Stream source) : Stream
{
    private readonly ReadOnlyMemory<byte> _prefix = prefix;
    private readonly Stream _source = source;
    private int _delivered;

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException("A prefixed stream has no length.");

    /// <inheritdoc />
    /// <remarks>
    /// A getter that answers and a setter that refuses, which is the shape NLayer needs: it reads
    /// <see cref="Position"/> to keep its own accounting and never moves a stream it knows cannot
    /// seek. It is not a position in the source - it is how many bytes this stream has delivered -
    /// and setting it throws rather than pretending.
    /// </remarks>
    public override long Position
    {
        get => _delivered;
        set => throw new NotSupportedException("A prefixed stream cannot seek.");
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        if (_delivered < _prefix.Length)
        {
            int take = Math.Min(buffer.Length, _prefix.Length - _delivered);

            _prefix.Span.Slice(_delivered, take).CopyTo(buffer);
            _delivered += take;

            return take;
        }

        int readCount = _source.Read(buffer);

        // Every byte this stream hands out counts, wherever it came from: NLayer reads Position to
        // keep its own accounting, and a position that stopped moving would make it believe the file
        // ended where the prefix did.
        _delivered += readCount;

        return readCount;
    }

    /// <inheritdoc />
    public override int ReadByte()
    {
        if (_delivered < _prefix.Length)
        {
            return _prefix.Span[_delivered++];
        }

        return _source.ReadByte();
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException("A prefixed stream cannot seek.");

    /// <inheritdoc />
    public override void SetLength(long value) =>
        throw new NotSupportedException("A prefixed stream is read-only.");

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("A prefixed stream is read-only.");
}
