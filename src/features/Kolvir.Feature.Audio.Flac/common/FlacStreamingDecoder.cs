using System.Buffers.Binary;

namespace Kolvir.Feature.Audio.Flac;

/// <summary>
/// A FLAC file decoded as it plays: the same frames a whole load decodes, read one block at a time
/// from a stream the clip keeps open.
/// </summary>
/// <remarks>
/// <para>
/// <b>Its duration is the stream information's sample count</b>, which every FLAC declares in its
/// header - so a streamed FLAC has an exact length without any of the work streaming exists to avoid.
/// </para>
/// <para>
/// <b>It cannot seek</b>, and that is a fact about the decoder rather than about the stream: PureFlac
/// decodes forwards and owns no position to move, so a streamed FLAC plays once and
/// <see cref="AudioClip.CanSeek"/> is false. A decoded clip of the same file seeks, because a buffer
/// is random access and a decoder is not.
/// </para>
/// <para>
/// <b>One thread touches this.</b> The feeder calls <see cref="Read"/>; the render thread never does.
/// It does not own the stream: the clip does, and closing that stream is how a read parked on a
/// stalled transfer is aborted.
/// </para>
/// </remarks>
internal sealed class FlacStreamingDecoder : IAudioStreamDecoder
{
    private readonly PureFlac.FlacStreamDecoder _decoder;
    private readonly int _channels;
    private readonly int _bytesPerSample;
    private readonly TimeSpan? _duration;
    private readonly byte[] _bytes;

    private bool _disposed;

    /// <summary>Opens a decoder over a stream this provider claimed.</summary>
    /// <param name="stream">The stream, which this does not own.</param>
    public FlacStreamingDecoder(Stream stream)
    {
        // The decoder does not own the stream, which is the ownership rule here: the clip closes it.
        _decoder = new PureFlac.FlacStreamDecoder(stream, leaveOpen: true);

        _channels = _decoder.Channels;
        _bytesPerSample = _decoder.BytesPerSample;

        if (_channels < 1 || _decoder.SampleRate < 1000)
        {
            _decoder.Dispose();

            throw new AudioFormatException("FLAC");
        }

        long declared = _decoder.StreamInfo.TotalSamples;

        _duration = declared > 0
            ? TimeSpan.FromSeconds((double)declared / _decoder.SampleRate)
            : null;

        Format = new AudioFormat(_decoder.SampleRate, _channels);

        // 1024 frames of scratch, reused: the decoder is asked for as much as a block holds and the
        // node's ring decides where it goes.
        _bytes = new byte[1024 * _channels * _bytesPerSample];
    }

    /// <inheritdoc />
    public AudioFormat Format { get; }

    /// <inheritdoc />
    public TimeSpan? Duration => _duration;

    /// <summary>
    /// Empty: FLAC carries Vorbis comments, and this package reads the stream information rather than
    /// the comments. That is the honest answer rather than a field saying "unknown", and the tag work
    /// a later version adds belongs in the same place the MP3 provider keeps its own.
    /// </summary>
    public AudioTags Tags => AudioTags.Empty;

    /// <inheritdoc />
    public string Codec => "FLAC";

    /// <inheritdoc />
    /// <remarks>Always false: the decoder is forward-only and has no position to move.</remarks>
    public bool CanSeek => false;

    /// <inheritdoc />
    public int Read(Span<float> destination)
    {
        if (_disposed || destination.Length == 0)
        {
            return 0;
        }

        int wanted = Math.Min(destination.Length, _bytes.Length / _bytesPerSample) * _bytesPerSample;
        int read = _decoder.Read(_bytes.AsSpan(0, wanted));

        if (read <= 0)
        {
            return 0;
        }

        int count = Math.Min(read / _bytesPerSample, destination.Length);
        var bytes = _bytes.AsSpan(0, read);

        for (int at = 0; at < count; at++)
        {
            var value = bytes.Slice(at * _bytesPerSample, _bytesPerSample);

            destination[at] = _bytesPerSample switch
            {
                2 => BinaryPrimitives.ReadInt16LittleEndian(value) / 32768f,
                3 => ((value[0] << 8) | (value[1] << 16) | (value[2] << 24)) / 2147483648f,
                _ => BinaryPrimitives.ReadInt32LittleEndian(value) / 2147483648f,
            };
        }

        return count;
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">Always, because a FLAC decoder is forward-only.</exception>
    public void Seek(TimeSpan position) =>
        throw new NotSupportedException("A FLAC stream is decoded forwards and cannot seek.");

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _decoder.Dispose();
    }
}
