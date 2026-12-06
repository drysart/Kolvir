namespace Kolvir.Feature.Audio;

/// <summary>
/// Raw PCM decoded as it plays: samples with no container at all, streamed because the caller
/// declared what they are.
/// </summary>
/// <remarks>
/// <para>
/// <b>There is no header to find, so the layout is the caller's.</b> The rate, channel count and
/// sample encoding come from <see cref="RawPcmOptions"/>, and <see cref="RawPcmOptions.SkipBytes"/>
/// steps over a recording application's own preamble before the samples begin.
/// </para>
/// <para>
/// <b>A stream that can seek has a length and therefore a duration.</b> A live capture does not: its
/// duration is null, which is the honest answer for a source that has not ended yet, and it still
/// plays. Seeking is byte arithmetic from the first sample, so it is possible exactly when the source
/// can seek.
/// </para>
/// </remarks>
internal sealed class RawPcmStreamDecoder : IAudioStreamDecoder
{
    /// <summary>The largest block of stored bytes converted at a time.</summary>
    private const int BlockFrames = 1024;

    private readonly Stream _stream;
    private readonly RawPcmEncoding _encoding;
    private readonly int _frameBytes;
    private readonly int _channels;
    private readonly int _sampleRate;
    private readonly long _dataStart;
    private readonly long? _dataBytes;
    private readonly byte[] _scratch;

    private long? _remainingBytes;
    private bool _disposed;

    private RawPcmStreamDecoder(
        Stream stream,
        RawPcmOptions options,
        int frameBytes,
        long dataStart,
        long? dataBytes)
    {
        _stream = stream;
        _encoding = options.Encoding;
        _frameBytes = frameBytes;
        _channels = options.Channels;
        _sampleRate = options.SampleRate;
        _dataStart = dataStart;
        _dataBytes = dataBytes;
        _remainingBytes = dataBytes;
        _scratch = new byte[frameBytes * BlockFrames];
        Format = new AudioFormat(options.SampleRate, options.Channels);

        Duration = dataBytes is { } bytes
            ? TimeSpan.FromSeconds((double)(bytes / frameBytes) / options.SampleRate)
            : null;
    }

    /// <inheritdoc />
    public AudioFormat Format { get; }

    /// <inheritdoc />
    public TimeSpan? Duration { get; }

    /// <inheritdoc />
    public AudioTags Tags => AudioTags.Empty;

    /// <inheritdoc />
    public string Codec => "Raw PCM";

    /// <inheritdoc />
    public bool CanSeek => _stream.CanSeek && _dataStart >= 0;

    /// <summary>Validates the declaration, skips the preamble and returns a decoder at the first sample.</summary>
    /// <param name="stream">The stream, positioned at the beginning, which this does not own.</param>
    /// <param name="options">The caller's declaration, which must be a <see cref="RawPcmOptions"/>.</param>
    /// <param name="cancellationToken">Cancels the skip over the preamble.</param>
    /// <returns>The decoder.</returns>
    /// <exception cref="ArgumentException">The caller declared nothing, or declared a layout this format cannot be.</exception>
    /// <exception cref="InvalidDataException">The stream held no complete frame after the skipped bytes.</exception>
    public static async ValueTask<IAudioStreamDecoder> OpenAsync(
        Stream stream,
        IAudioFormatOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (options is not RawPcmOptions pcm)
        {
            throw new ArgumentException(
                "Raw PCM has no header to recognise it by: it opens only when the caller declares "
                + $"its layout with {nameof(RawPcmOptions)}.",
                nameof(options));
        }

        if (pcm.SampleRate < 1)
        {
            throw new ArgumentException(
                $"A sample rate of {pcm.SampleRate} Hz is not supported.",
                nameof(options));
        }

        if (pcm.Channels is < 1 or > 16)
        {
            throw new ArgumentException(
                $"A raw capture with {pcm.Channels} channel(s) is not supported.",
                nameof(options));
        }

        if (pcm.SkipBytes < 0)
        {
            throw new ArgumentException(
                "The number of bytes to skip before the samples cannot be negative.",
                nameof(options));
        }

        int frameBytes = PcmSamples.BytesPerSample(pcm.Encoding) * pcm.Channels;

        await PcmReader
            .SkipAsync(
                stream,
                pcm.SkipBytes,
                "The stream ends before the samples the options point at.",
                cancellationToken)
            .ConfigureAwait(false);

        long position = stream.CanSeek ? stream.Position : -1;
        long? dataBytes = null;

        if (stream.CanSeek && position >= 0)
        {
            long available = stream.Length - position;
            long whole = available - (available % frameBytes);

            if (whole <= 0)
            {
                throw new InvalidDataException("The stream has no audio frames.");
            }

            dataBytes = whole;
        }

        return new RawPcmStreamDecoder(stream, pcm, frameBytes, position, dataBytes);
    }

    /// <inheritdoc />
    public int Read(Span<float> destination)
    {
        if (_disposed || destination.IsEmpty)
        {
            return 0;
        }

        int maxFrames = destination.Length / _channels;

        if (maxFrames <= 0)
        {
            return 0;
        }

        int want = Math.Min(maxFrames * _frameBytes, _scratch.Length);

        if (_remainingBytes is { } remaining)
        {
            want = (int)Math.Min(want, remaining);
            want -= want % _frameBytes;
        }

        if (want <= 0)
        {
            return 0;
        }

        int read = PcmReader.ReadUpTo(_stream, _scratch, want);

        if (read <= 0)
        {
            return 0;
        }

        int whole = read - (read % _frameBytes);
        int written = PcmReader.ToInterleaved(
            _scratch.AsSpan(0, whole),
            _frameBytes,
            _channels,
            _encoding,
            destination);

        if (_remainingBytes is { } left)
        {
            _remainingBytes = Math.Max(0, left - whole);
        }

        return written;
    }

    /// <inheritdoc />
    public void Seek(TimeSpan position)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!CanSeek)
        {
            throw new NotSupportedException("This stream cannot seek.");
        }

        long totalFrames = _dataBytes is { } bytes ? bytes / _frameBytes : 0;
        long frame = (long)Math.Round(Math.Max(0, position.TotalSeconds) * _sampleRate);
        frame = Math.Clamp(frame, 0, totalFrames);

        _stream.Position = _dataStart + (frame * _frameBytes);
        _remainingBytes = _dataBytes - (frame * _frameBytes);
    }

    /// <inheritdoc />
    public void Dispose() => _disposed = true;
}
