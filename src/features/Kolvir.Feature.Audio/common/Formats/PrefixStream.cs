namespace Kolvir.Feature.Audio;

/// <summary>
/// Some bytes to read first, followed by the rest of a stream - without copying that stream.
/// </summary>
/// <remarks>
/// <para>
/// <b>A decoder is promised a stream positioned where it wants to start.</b> Two things need that
/// shape: a claim that read the first bytes and must hand them back to the provider that won, and a
/// seek that has to put a synthesized header in front of a file position. Both are a prefix and a
/// position, so both are this one type.
/// </para>
/// <para>
/// <b>It holds the prefix and a position, and never the stream.</b> That is the rule for anything on
/// the streamed path, and it is not a preference: the tail of a track is not something a seek may put
/// in memory, because a seek back to the start of a large file would then cost the whole file, and a
/// scrubber tick would pay it. The prefix is written by the caller and is a few dozen bytes; the rest
/// is read from the source as the decoder asks for it.
/// </para>
/// <para>
/// <b>Seeking is forwarded, not simulated.</b> When the source can seek, this maps a position in the
/// prefixed stream onto the source's own position, so a decoder that seeks is really seeking the file.
/// When the source cannot, <see cref="CanSeek"/> is false and <see cref="Seek"/> throws, because a
/// prefix cannot rewind a stream that cannot rewind itself.
/// </para>
/// <para>
/// <b>It owns nothing.</b> Disposing it never closes the source, which is the rule every provider
/// follows: the clip decides when a stream closes, and for a failed open the caller still does.
/// </para>
/// <para>
/// <b><see cref="Position"/> is readable even when the stream cannot seek</b>, and that is not a
/// contradiction: it reports how many bytes have been delivered, which is what a decoder that tracks
/// its own read offset wants - NLayer and the MPEG decoder read it on every fill - and it costs
/// nothing to answer. With a seekable source it is also the position within the prefixed stream,
/// counting from the prefix's first byte.
/// </para>
/// </remarks>
internal sealed class PrefixStream : Stream
{
    private readonly ReadOnlyMemory<byte> _prefix;
    private readonly Stream _inner;
    private readonly long _innerStart;
    private long _delivered;
    private int _prefixPosition;

    /// <summary>Wraps <paramref name="inner"/>, replaying <paramref name="prefix"/> before it.</summary>
    /// <param name="prefix">The bytes to read before the stream's own.</param>
    /// <param name="inner">
    /// The rest of the stream, which this does not own and does not buffer. It must already be
    /// positioned where the first byte after the prefix belongs.
    /// </param>
    public PrefixStream(ReadOnlyMemory<byte> prefix, Stream inner)
    {
        _prefix = prefix;
        _inner = inner;
        _innerStart = inner.CanSeek ? inner.Position : 0;
    }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    /// <remarks>The source's own answer: a prefix cannot rewind what cannot rewind.</remarks>
    public override bool CanSeek => _inner.CanSeek;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The source cannot seek, so it has no length.</exception>
    public override long Length => _prefix.Length + (_inner.Length - _innerStart);

    /// <inheritdoc />
    /// <remarks>
    /// The bytes delivered so far, counting from the prefix's first byte. Reading it is allowed even
    /// on a forward-only stream, because a decoder uses it to keep its own accounting; assigning it is
    /// seeking, and is allowed exactly when the source is.
    /// </remarks>
    public override long Position
    {
        get => _delivered;
        set => Seek(value, SeekOrigin.Begin);
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) =>
        Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (_prefixPosition < _prefix.Length)
        {
            var replay = _prefix.Span[_prefixPosition..];
            int copied = Math.Min(replay.Length, buffer.Length);
            replay[..copied].CopyTo(buffer);
            _prefixPosition += copied;
            _delivered += copied;

            return copied;
        }

        int read = _inner.Read(buffer);
        _delivered += read;

        return read;
    }

    /// <inheritdoc />
    public override int ReadByte()
    {
        if (_prefixPosition < _prefix.Length)
        {
            _delivered++;

            return _prefix.Span[_prefixPosition++];
        }

        int value = _inner.ReadByte();

        if (value >= 0)
        {
            _delivered++;
        }

        return value;
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The source cannot seek.</exception>
    public override long Seek(long offset, SeekOrigin origin)
    {
        if (!CanSeek)
        {
            throw new NotSupportedException("The stream cannot seek.");
        }

        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _delivered + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, "Unknown seek origin."),
        };

        if (target < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(offset), offset, "A position cannot be before the start.");
        }

        if (target <= _prefix.Length)
        {
            // Inside the prefix: the source goes back to where its own bytes begin, so that a read past
            // the prefix continues from the right place, as it always did for a non-seekable source.
            _prefixPosition = (int)target;
            _delivered = target;
            _inner.Position = _innerStart;

            return _delivered;
        }

        _prefixPosition = _prefix.Length;
        _inner.Position = _innerStart + (target - _prefix.Length);
        _delivered = target;

        return _delivered;
    }

    /// <inheritdoc />
    public override void SetLength(long value) =>
        throw new NotSupportedException("The stream is read-only.");

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("The stream is read-only.");
}