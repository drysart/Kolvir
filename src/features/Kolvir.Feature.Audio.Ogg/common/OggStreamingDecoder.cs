namespace Kolvir.Feature.Audio.Ogg;

/// <summary>
/// A Vorbis stream decoded as it plays, over the pages of a stream the clip keeps open.
/// </summary>
/// <remarks>
/// <para>
/// <b>It can seek</b>, which is unusual for a streaming decoder and is what Vorbis is for: every page
/// carries a granule position, so the decoder can jump somewhere in the middle without decoding what
/// came before it. <see cref="CanSeek"/> reports what the source allows - a forward-only stream cannot
/// be jumped in whatever the container says.
/// </para>
/// <para>
/// <b>One thread touches this.</b> The feeder calls <see cref="Read"/> and <see cref="Seek"/>; the
/// render thread never does. It does not own the stream: the clip does, and closing that stream is how
/// a read parked on a stalled transfer is aborted.
/// </para>
/// </remarks>
internal sealed class OggStreamingDecoder : IAudioStreamDecoder
{
    private readonly NVorbis.VorbisReader _reader;
    private readonly bool _canSeek;
    private readonly TimeSpan? _duration;
    private readonly AudioTags _tags;

    private bool _disposed;

    /// <summary>Opens a decoder over a stream this provider claimed.</summary>
    /// <param name="stream">The stream, which this does not own.</param>
    public OggStreamingDecoder(Stream stream)
    {
        _reader = new NVorbis.VorbisReader(stream, closeOnDispose: false);

        if (_reader.Channels < 1 || _reader.SampleRate < 1000)
        {
            _reader.Dispose();

            throw new AudioFormatException("Ogg Vorbis");
        }

        // A jump needs somewhere to jump from, and a forward-only source has no such place.
        _canSeek = stream.CanSeek;

        // A forward-only source cannot be walked to its last page, so NVorbis refuses the question
        // rather than answering it with a guess. The seam's rule is that a length is a claim: with no
        // claim, the duration is null.
        long total;

        try
        {
            total = _reader.TotalSamples;
        }
        catch (NotSupportedException)
        {
            total = 0;
        }

        _duration = total > 0
            ? TimeSpan.FromSeconds((double)total / _reader.SampleRate)
            : null;

        _tags = OggTags.From(_reader.Tags);

        Format = new AudioFormat(_reader.SampleRate, _reader.Channels);
    }

    /// <inheritdoc />
    public AudioFormat Format { get; }

    /// <inheritdoc />
    public TimeSpan? Duration => _duration;

    /// <inheritdoc />
    public AudioTags Tags => _tags;

    /// <inheritdoc />
    public string Codec => "Ogg Vorbis";

    /// <inheritdoc />
    public bool CanSeek => _canSeek;

    /// <inheritdoc />
    public int Read(Span<float> destination)
    {
        if (_disposed || destination.Length == 0)
        {
            return 0;
        }

        return _reader.ReadSamples(destination);
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">The source cannot seek.</exception>
    public void Seek(TimeSpan position)
    {
        if (!_canSeek)
        {
            throw new NotSupportedException("The Vorbis stream cannot seek, because its source cannot.");
        }

        _reader.SeekTo(position, SeekOrigin.Begin);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _reader.Dispose();
    }
}
