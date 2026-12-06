namespace Kolvir.Feature.Audio;

/// <summary>
/// The bytes a claim already read, handed back to the provider that won, followed by the rest of the
/// stream.
/// </summary>
/// <remarks>
/// <para>
/// A provider is promised a stream positioned at the beginning, and a source that cannot seek has no
/// beginning to go back to. This replays the prefix the factory read for the claim and then passes
/// reads straight through to the source, so the provider sees the whole stream from its first byte
/// while the source is read exactly once.
/// </para>
/// <para>
/// <b>It is not a buffer of the stream.</b> Only the claim's 512 bytes are held; the rest is read
/// lazily, which is the difference between a live stream that plays and a live stream that a load
/// waits out. The image factory does the opposite - it copies a non-seekable stream into a
/// <see cref="MemoryStream"/> - and is right to, because an image is finite and small. A stream that
/// may never end is not.
/// </para>
/// <para>
/// <b>It is read-only and forward-only, and it does not own the source</b>: nothing here disposes or
/// closes the stream the caller handed to the load.
/// </para>
/// <para>
/// <b><see cref="Position"/> is readable even though the stream cannot seek</b>, and that is not a
/// contradiction: it reports how many bytes have been delivered, which is what a decoder that tracks
/// its own read offset wants - the MP3 decoder reads it on every fill - and it costs nothing to
/// answer. <see cref="Seek"/> still throws, so the stream's <see cref="CanSeek"/> remains the truth
/// about seeking, which is what the factory contract promises.
/// </para>
/// </remarks>
internal sealed class PrefixStream : Stream
{
    private readonly ReadOnlyMemory<byte> _prefix;
    private readonly Stream _inner;
    private long _delivered;
    private int _prefixPosition;

    /// <summary>Wraps <paramref name="inner"/>, replaying <paramref name="prefix"/> before it.</summary>
    /// <param name="prefix">The bytes already read from <paramref name="inner"/>.</param>
    /// <param name="inner">The rest of the stream, which this does not own.</param>
    public PrefixStream(ReadOnlyMemory<byte> prefix, Stream inner)
    {
        _prefix = prefix;
        _inner = inner;
    }

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">Always: the stream cannot seek.</exception>
    public override long Length => throw new NotSupportedException("The stream cannot seek.");

    /// <inheritdoc />
    /// <remarks>
    /// The bytes delivered so far. Reading it is allowed; assigning it is not, because assigning a
    /// position is seeking.
    /// </remarks>
    public override long Position
    {
        get => _delivered;
        set => throw new NotSupportedException("The stream cannot seek.");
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
    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException("The stream cannot seek.");

    /// <inheritdoc />
    public override void SetLength(long value) =>
        throw new NotSupportedException("The stream is read-only.");

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("The stream is read-only.");
}
