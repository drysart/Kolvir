namespace Kolvir.Feature.Audio.Mp3;

/// <summary>
/// An MPEG audio file decoded as it plays: the same frames a whole load decodes, read one block at a
/// time from a stream the clip keeps open.
/// </summary>
/// <remarks>
/// <para>
/// <b>It is what <c>OpenAsync</c> gets from this format, and the difference is memory.</b> A load
/// decodes the whole file into float samples - 64 MiB is under three minutes of 48 kHz stereo - while
/// this holds one block and one ring, so a track of any length plays from a stream. The samples are
/// the same samples: NLayer reads the same frames either way.
/// </para>
/// <para>
/// <b>Its duration is what the file states, and null when it states nothing measurable.</b> A frame
/// count comes from the Xing, Info or VBRI tag written into the first frame, minus the encoder delay
/// and padding that are not audio. A file with no such tag is measured only when it can prove it is
/// constant-bitrate, where its length over one frame's length is arithmetic rather than a guess - see
/// <see cref="Mp3ConstantBitRate"/>. Anything else is null rather than a scan, because decoding the
/// file to count its frames is the work streaming exists to avoid, and a guessed length is worse than
/// an honest absence. That is why <see cref="AudioClip.Duration"/> is nullable.
/// </para>
/// <para>
/// <b>One thread touches this.</b> The feeder calls <see cref="Read"/> and <see cref="Seek"/>; the
/// render thread never does, which is why the seek can be as slow as it is. It does not own the
/// stream: the clip does, and closing that stream is how a read parked on a stalled network transfer
/// is aborted.
/// </para>
/// <para>
/// <b>A seek lands on a frame boundary.</b> MPEG frames carry their own decoding history, so a seek
/// decodes the frame containing the requested position and starts there: the position is quantised to
/// about 26 ms at 44.1 kHz, which is what the plan's "compressed-seek granularity" risk names.
/// </para>
/// </remarks>
internal sealed class Mp3StreamDecoder : IAudioStreamDecoder
{
    private readonly NLayer.MpegFile _file;
    private readonly Stream _stream;
    private readonly TimeSpan? _duration;
    private readonly int _channels;
    private readonly int _sampleRate;

    private bool _disposed;

    /// <summary>Opens a decoder over a stream that has already been recognised.</summary>
    /// <param name="source">The prefixed stream NLayer reads, which this does not own.</param>
    /// <param name="stream">
    /// The stream underneath it, whose seekability is this decoder's: a prefix in front of a live
    /// stream does not make it seekable.
    /// </param>
    /// <param name="format">The frame header parsed from the peeked bytes.</param>
    /// <param name="tag">The variable-bitrate tag, when the first frame carried one.</param>
    /// <param name="tags">The fields the file states about itself, read from the tag in front of the audio.</param>
    /// <param name="firstFrameOffset">Where the audio starts, past any tag in front of it.</param>
    public Mp3StreamDecoder(
        Stream source,
        Stream stream,
        Mp3FrameHeader.Frame format,
        Mp3FrameHeader.VbrTag? tag,
        AudioTags tags,
        int firstFrameOffset)
    {
        _stream = stream;
        Tags = tags;
        _channels = format.Channels;
        _sampleRate = format.SampleRate;

        // Measured before the decoder is built, because measuring seeks the stream and the decoder is
        // about to read from it. A tag's count, when there is one, is still what wins below: this is
        // for the files that declare nothing.
        TimeSpan? measured = Mp3ConstantBitRate.TryMeasure(stream, format, firstFrameOffset, out var constant)
            ? constant
            : null;

        // NLayer's stream constructor leaves the stream open, which is the ownership rule here: the
        // clip closes it, and the decoder never does.
        _file = new NLayer.MpegFile(source);

        if (_file.Channels != _channels || _file.SampleRate != _sampleRate)
        {
            // The header parsed from the peek disagreed with the frames the decoder found, which means
            // the peek did not hold the first frame. The decoder's reading of the stream is the
            // authority; a duration from a different frame would be a different file's.
            tag = null;
            measured = null;
        }

        _channels = _file.Channels;
        _sampleRate = _file.SampleRate;

        _duration = tag is { } value && _sampleRate > 0
            ? TimeSpan.FromSeconds((double)value.Samples(format.SamplesPerFrame) / _sampleRate)
            : measured;

        Format = new AudioFormat(_sampleRate, _channels);
    }

    /// <inheritdoc />
    public AudioFormat Format { get; }

    /// <inheritdoc />
    public TimeSpan? Duration => _duration;

    /// <summary>
    /// The fields the file stated about itself, read from the tag in front of the audio - which the
    /// decoder has already seen, and which is why tags are available before a sample is played.
    /// </summary>
    public AudioTags Tags { get; }

    /// <inheritdoc />
    public string Codec => "MP3";

    /// <inheritdoc />
    /// <remarks>
    /// A fact about the stream rather than about the decoder: seeking decodes to a frame, which needs
    /// a stream that can be read from a position, and a live stream cannot.
    /// </remarks>
    public bool CanSeek => _stream.CanSeek;

    /// <inheritdoc />
    public int Read(Span<float> destination) => _disposed ? 0 : _file.ReadSamples(destination);

    /// <inheritdoc />
    /// <exception cref="NotSupportedException"><see cref="CanSeek"/> is false.</exception>
    public void Seek(TimeSpan position)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!CanSeek)
        {
            throw new NotSupportedException("This stream cannot seek.");
        }

        _file.Time = position < TimeSpan.Zero ? TimeSpan.Zero : position;
    }

    /// <inheritdoc />
    /// <remarks>
    /// It releases the decoder and not the stream, which is what makes a dispose that closes the
    /// stream the caller's decision - and the only way a blocked read is aborted.
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _file.Dispose();
    }
}
