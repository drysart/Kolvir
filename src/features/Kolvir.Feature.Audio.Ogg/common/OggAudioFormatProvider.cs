namespace Kolvir.Feature.Audio.Ogg;

/// <summary>
/// Ogg Vorbis, as a provider in the audio feature's list: an Ogg file is loaded by the same call that
/// loads a WAV, and a caller can tell them apart only by <see cref="AudioClip.Codec"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>It accepts no options</b>: a Vorbis stream states its own rate and channel count in its
/// identification header, so there is nothing for a caller to declare, and declaring another format's
/// options never selects this provider.
/// </para>
/// <para>
/// <b>Its claim is the container, not the codec.</b> <c>OggS</c> starts every Ogg stream, and an Ogg
/// file may hold Opus, FLAC-in-Ogg or anything else an application cared to mux. This provider claims
/// the container and then lets the decoder say what is inside: a non-Vorbis Ogg fails as an
/// <see cref="AudioFormatException"/> naming this provider, which is the truthful outcome - the bytes
/// were recognised as Ogg and rejected as Vorbis, rather than being reported as belonging to nobody.
/// The alternative, sniffing the identification header inside the first page, would need the page
/// lacing to be parsed before the claim, and the seam's claim window is a 512-byte prefix that a
/// page header alone can fill.
/// </para>
/// <para>
/// <b>It streams, and it seeks.</b> Vorbis is built for it: every page carries its own granule
/// position, so the decoder can jump to a time without a pass over what came before. A streamed Ogg
/// therefore reports <see cref="AudioClip.CanSeek"/> true whenever the source can seek, which is the
/// opposite of the FLAC package and is a fact about the formats rather than about the seam.
/// </para>
/// </remarks>
public sealed class OggAudioFormatProvider : AudioFormatProvider, IAudioStreamProvider
{
    /// <summary>The provider an application registers, and the one <c>AddOggAudio()</c> registers.</summary>
    public static OggAudioFormatProvider Shared { get; } = new();

    private const string CodecName = "Ogg Vorbis";

    /// <summary>The four bytes that start every Ogg page.</summary>
    private static ReadOnlySpan<byte> Marker => "OggS"u8;

    /// <inheritdoc />
    public override string Name => CodecName;

    /// <inheritdoc />
    /// <remarks>The capture pattern, which is the container's and not a codec's.</remarks>
    protected override bool CanDecodeHeader(ReadOnlySpan<byte> header) => header.StartsWith(Marker);

    /// <inheritdoc />
    /// <remarks>Always false: a Vorbis stream states its layout itself, so there is nothing to declare.</remarks>
    protected override bool AcceptsOptions(IAudioFormatOptions options) => false;

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The caller declared a format, which this provider cannot be selected by.</exception>
    /// <exception cref="AudioFormatException">The bytes are not a readable Vorbis stream, or the decoded audio is too large.</exception>
    public override AudioClipData Create(Stream stream, string? extensionHint, IAudioFormatOptions? options)
    {
        if (options is not null && options.GetType() != typeof(AudioLoadOptions))
        {
            throw new ArgumentException(
                $"{Name} has no options of its own, so {options.GetType().Name} cannot be applied.",
                nameof(options));
        }

        try
        {
            return CreateCore(stream);
        }
        catch (Exception ex) when (ex is not AudioFormatException and not OutOfMemoryException)
        {
            // NVorbis reports a damaged page with its own exceptions, which are not this seam's type
            // and would escape a caller's `catch (AudioFormatException)` unchanged.
            throw new AudioFormatException(CodecName, ex);
        }
    }

    /// <summary>The decode, with the decoder's own failures translated by the caller.</summary>
    private static AudioClipData CreateCore(Stream stream)
    {
        // The decoder does not own the stream: the load's contract is that the caller's stream is
        // left open, and the factory closes it once the audio is in hand.
        using var reader = new NVorbis.VorbisReader(stream, closeOnDispose: false);

        int channels = reader.Channels;
        int sampleRate = reader.SampleRate;

        if (channels < 1 || sampleRate < 1000)
        {
            throw new AudioFormatException(CodecName);
        }

        var tags = OggTags.From(reader.Tags);

        // The length is in the container, so no pass over the stream is needed to find it - but only
        // when the container can be walked to its last page. A forward-only source cannot be, and
        // NVorbis says so by refusing the question, so the answer there is "no declared length" and
        // the audio is accumulated to its end instead. That is the same rule the seam states for
        // every format: a length is a claim, and a guess is worse than none.
        long declared;

        try
        {
            declared = reader.TotalSamples;
        }
        catch (NotSupportedException)
        {
            declared = 0;
        }

        return declared > 0
            ? Fill(reader, declared, channels, sampleRate, tags)
            : Accumulate(reader, channels, sampleRate, tags);
    }

    /// <summary>Decodes exactly the samples the container declared.</summary>
    private static AudioClipData Fill(
        NVorbis.VorbisReader reader,
        long declared,
        int channels,
        int sampleRate,
        AudioTags tags)
    {
        if (declared * channels * sizeof(float) > AudioClipFactory.DefaultBufferLimit)
        {
            throw AudioFormatException.TooLargeToBuffer(AudioClipFactory.DefaultBufferLimit);
        }

        var buffer = new AudioBuffer(channels, (int)declared, sampleRate);

        try
        {
            int written = ReadInto(reader, buffer, (int)declared, channels);

            if (written == 0)
            {
                throw new AudioFormatException(CodecName);
            }

            // A stream whose last page over-declares decodes short: the samples that arrived are the
            // clip, and the buffer is trimmed to them rather than being padded with silence nobody
            // wrote.
            if (written < declared)
            {
                var trimmed = new AudioBuffer(channels, written, sampleRate);

                for (int channel = 0; channel < channels; channel++)
                {
                    buffer.GetChannelData(channel).Slice(0, written)
                        .CopyTo(trimmed.GetChannelData(channel));
                }

                buffer.Dispose();
                buffer = trimmed;
            }

            return new AudioClipData(buffer, tags, CodecName);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Decodes to the end of a stream whose container could not be walked to its last page, bounded by
    /// the same limit.
    /// </summary>
    private static AudioClipData Accumulate(
        NVorbis.VorbisReader reader,
        int channels,
        int sampleRate,
        AudioTags tags)
    {
        var planes = new List<float>[channels];

        for (int channel = 0; channel < channels; channel++)
        {
            planes[channel] = [];
        }

        var interleaved = new float[8192 * channels];
        long written = 0;

        while (true)
        {
            int read = reader.ReadSamples(interleaved);

            if (read <= 0)
            {
                break;
            }

            int frames = read / channels;

            for (int channel = 0; channel < channels; channel++)
            {
                var plane = planes[channel];

                for (int frame = 0; frame < frames; frame++)
                {
                    plane.Add(interleaved[(frame * channels) + channel]);
                }
            }

            written += frames;

            if (written * channels * sizeof(float) > AudioClipFactory.DefaultBufferLimit)
            {
                throw AudioFormatException.TooLargeToBuffer(AudioClipFactory.DefaultBufferLimit);
            }
        }

        if (written == 0)
        {
            throw new AudioFormatException(CodecName);
        }

        var buffer = new AudioBuffer(channels, (int)written, sampleRate);

        for (int channel = 0; channel < channels; channel++)
        {
            System.Runtime.InteropServices.CollectionsMarshal
                .AsSpan(planes[channel])
                .CopyTo(buffer.GetChannelData(channel));
        }

        return new AudioClipData(buffer, tags, CodecName);
    }

    /// <summary>Reads the decoder into an interleaved-to-planar buffer, and reports how much arrived.</summary>
    private static int ReadInto(NVorbis.VorbisReader reader, AudioBuffer buffer, int frames, int channels)
    {
        var interleaved = new float[Math.Min(frames, 8192) * channels];
        int written = 0;

        while (written < frames)
        {
            int read = reader.ReadSamples(interleaved);

            if (read <= 0)
            {
                break;
            }

            int count = Math.Min(read / channels, frames - written);

            for (int channel = 0; channel < channels; channel++)
            {
                var plane = buffer.GetChannelData(channel);

                for (int frame = 0; frame < count; frame++)
                {
                    plane[written + frame] = interleaved[(frame * channels) + channel];
                }
            }

            written += count;
        }

        return written;
    }
    /// <inheritdoc />
    /// <exception cref="ArgumentException">The caller declared a format, which this provider cannot be selected by.</exception>
    /// <exception cref="OperationCanceledException">The open was cancelled before it finished.</exception>
    /// <exception cref="AudioFormatException">The claimed bytes are not a readable Vorbis stream.</exception>
    public ValueTask<IAudioStreamDecoder> OpenAsync(
        Stream stream,
        string? extensionHint,
        IAudioFormatOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (options is not null && options.GetType() != typeof(AudioLoadOptions))
        {
            throw new ArgumentException(
                $"{Name} has no options of its own, so {options.GetType().Name} cannot be applied.",
                nameof(options));
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            return ValueTask.FromResult<IAudioStreamDecoder>(new OggStreamingDecoder(stream));
        }
        catch (Exception ex) when (ex is not AudioFormatException and not OperationCanceledException and not OutOfMemoryException)
        {
            throw new AudioFormatException(CodecName, ex);
        }
    }
}
