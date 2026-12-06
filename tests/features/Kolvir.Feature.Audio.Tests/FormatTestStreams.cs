namespace Kolvir.Feature.Audio.Tests;

/// <summary>
/// A stream with no position: the shape a pipe, a socket or a live source has.
/// </summary>
/// <remarks>
/// It hands out fewer bytes than it is asked for on purpose, so a reader that assumes one
/// <see cref="Stream.Read"/> fills the buffer fails here rather than in the field. It counts the bytes
/// it has given out, which is how a test says the source was read exactly once, and it throws on every
/// attempt to go backwards: a load that tried to rewind a live stream would be caught by that rather
/// than by a wrong sample.
/// </remarks>
internal sealed class ForwardOnlyStream : Stream
{
    private readonly byte[] _data;
    private readonly int _maxChunk;
    private int _position;

    public ForwardOnlyStream(byte[] data, int maxChunk = 7)
    {
        _data = data;
        _maxChunk = maxChunk;
    }

    /// <summary>How many bytes this stream has handed out so far.</summary>
    public int BytesRead => _position;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException("The stream cannot seek.");

    public override long Position
    {
        get => throw new NotSupportedException("The stream cannot seek.");
        set => throw new NotSupportedException("The stream cannot seek.");
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int take = Math.Min(Math.Min(count, _maxChunk), _data.Length - _position);

        if (take <= 0)
        {
            return 0;
        }

        Array.Copy(_data, _position, buffer, offset, take);
        _position += take;

        return take;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) =>
        throw new NotSupportedException("The stream cannot seek.");

    public override void SetLength(long value) =>
        throw new NotSupportedException("The stream is read-only.");

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("The stream is read-only.");
}
