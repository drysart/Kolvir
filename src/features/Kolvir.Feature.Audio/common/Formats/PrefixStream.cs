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
/// It is read-only and forward-only, and it does not own the source: nothing here disposes or closes
/// the stream the caller handed to the load.
/// </para>
/// </remarks>
internal sealed class PrefixStream : Stream
{
    private readonly ReadOnlyMemory<byte> _prefix;
    private readonly Stream _inner;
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
    public override long Length => throw new NotSupportedException("The stream cannot seek.");

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException("The stream cannot seek.");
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

            return copied;
        }

        return _inner.Read(buffer);
    }

    /// <inheritdoc />
    public override int ReadByte()
    {
        if (_prefixPosition < _prefix.Length)
        {
            return _prefix.Span[_prefixPosition++];
        }

        return _inner.ReadByte();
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
