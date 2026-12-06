using System.Buffers.Binary;

namespace Kolvir.Feature.Audio.Flac;

/// <summary>
/// The Free Lossless Audio Codec, as a provider in the audio feature's list: a FLAC is loaded by the
/// same call that loads a WAV, and a caller can tell them apart only by <see cref="AudioClip.Codec"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>It accepts no options</b>: FLAC states its own rate, channel count and sample width in its
/// stream information, so there is nothing for a caller to declare and declaring another format's
/// options never selects this provider. Its claim is the four-byte marker.
/// </para>
/// <para>
/// <b>It streams as well as loads.</b> The frames are independent, so <c>OpenAsync</c> plays a file of
/// any length without holding it, and its duration is the sample count the stream information
/// declares - the length is in the header, so no scan is ever needed.
/// </para>
/// <para>
/// <b>The dependency stays here.</b> PureFlac is managed, is a port of dr_flac, and is this
/// assembly's one package reference, so an application that plays only a WAV restores neither it nor
/// anything it brings.
/// </para>
/// </remarks>
public sealed class FlacAudioFormatProvider : AudioFormatProvider, IAudioStreamProvider
{
    /// <summary>The provider an application registers, and the one <c>AddFlacAudio()</c> registers.</summary>
    public static FlacAudioFormatProvider Shared { get; } = new();

    private const string CodecName = "FLAC";

    /// <summary>The four bytes that start every FLAC file.</summary>
    private static ReadOnlySpan<byte> Marker => "fLaC"u8;

    /// <inheritdoc />
    public override string Name => CodecName;

    /// <inheritdoc />
    /// <remarks>
    /// The marker, and nothing else: a FLAC file begins with it by definition, and no frame sync is
    /// involved - which is why this claim can never take a file from a format that starts with one.
    /// </remarks>
    protected override bool CanDecodeHeader(ReadOnlySpan<byte> header) => header.StartsWith(Marker);

    /// <inheritdoc />
    /// <remarks>Always false: a FLAC states its layout itself, so there is nothing to declare.</remarks>
    protected override bool AcceptsOptions(IAudioFormatOptions options) => false;

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The caller declared a format, which this provider cannot be selected by.</exception>
    /// <exception cref="AudioFormatException">The bytes are not a readable FLAC stream, or the decoded audio is too large.</exception>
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
            // The decoder reports a damaged frame with its own exception, which is not this seam's
            // type and would escape a caller's `catch (AudioFormatException)` unchanged.
            throw new AudioFormatException(CodecName, ex);
        }
    }

    /// <summary>The decode, with the decoder's own failures translated by the caller.</summary>
    private static AudioClipData CreateCore(Stream stream)
    {
        using var decoder = new PureFlac.FlacStreamDecoder(stream, leaveOpen: true);

        int channels = decoder.Channels;
        int sampleRate = decoder.SampleRate;
        long declared = decoder.StreamInfo.TotalSamples;

        if (channels < 1 || sampleRate < 1000)
        {
            throw new AudioFormatException(CodecName);
        }

        return declared > 0
            ? Fill(decoder, (int)declared, channels, sampleRate)
            : Accumulate(decoder, channels, sampleRate);
    }

    /// <summary>Decodes exactly the samples the stream information declared, and refuses a short file.</summary>
    private static AudioClipData Fill(PureFlac.FlacStreamDecoder decoder, int frames, int channels, int sampleRate)
    {
        if (frames == 0)
        {
            throw new AudioFormatException(CodecName);
        }

        if ((long)frames * channels * sizeof(float) > AudioClipFactory.DefaultBufferLimit)
        {
            throw AudioFormatException.TooLargeToBuffer(AudioClipFactory.DefaultBufferLimit);
        }

        var buffer = new AudioBuffer(channels, frames, sampleRate);

        try
        {
            var samples = new float[8192 * channels];
            var bytes = new byte[samples.Length * decoder.BytesPerSample];
            int written = 0;

            while (written < frames)
            {
                int read = decoder.Read(bytes);

                if (read <= 0)
                {
                    break;
                }

                int decoded = Math.Min(read / (decoder.BytesPerSample * channels), frames - written);

                if (decoded <= 0)
                {
                    break;
                }

                ToFloats(bytes.AsSpan(0, read), samples, decoded * channels, decoder.BytesPerSample);

                for (int channel = 0; channel < channels; channel++)
                {
                    var plane = buffer.GetChannelData(channel);

                    for (int frame = 0; frame < decoded; frame++)
                    {
                        plane[written + frame] = samples[(frame * channels) + channel];
                    }
                }

                written += decoded;
            }

            if (written < frames)
            {
                throw new AudioFormatException(CodecName);
            }

            return new AudioClipData(buffer, codec: CodecName);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Decodes to the end of a stream whose header declared no count, bounded by the same limit.
    /// </summary>
    private static AudioClipData Accumulate(PureFlac.FlacStreamDecoder decoder, int channels, int sampleRate)
    {
        var planes = new List<float>[channels];

        for (int channel = 0; channel < channels; channel++)
        {
            planes[channel] = [];
        }

        var samples = new float[8192 * channels];
        var bytes = new byte[samples.Length * decoder.BytesPerSample];
        long frames = 0;

        while (true)
        {
            int read = decoder.Read(bytes);

            if (read <= 0)
            {
                break;
            }

            int decoded = read / (decoder.BytesPerSample * channels);

            if (decoded <= 0)
            {
                break;
            }

            ToFloats(bytes.AsSpan(0, read), samples, decoded * channels, decoder.BytesPerSample);

            for (int channel = 0; channel < channels; channel++)
            {
                var plane = planes[channel];

                for (int frame = 0; frame < decoded; frame++)
                {
                    plane.Add(samples[(frame * channels) + channel]);
                }
            }

            frames += decoded;

            if (frames * channels * sizeof(float) > AudioClipFactory.DefaultBufferLimit)
            {
                throw AudioFormatException.TooLargeToBuffer(AudioClipFactory.DefaultBufferLimit);
            }
        }

        if (frames == 0)
        {
            throw new AudioFormatException(CodecName);
        }

        var buffer = new AudioBuffer(channels, (int)frames, sampleRate);

        for (int channel = 0; channel < channels; channel++)
        {
            System.Runtime.InteropServices.CollectionsMarshal
                .AsSpan(planes[channel])
                .CopyTo(buffer.GetChannelData(channel));
        }

        return new AudioClipData(buffer, codec: CodecName);
    }

    /// <summary>Turns the decoder's little-endian integer samples into interleaved floats.</summary>
    private static void ToFloats(ReadOnlySpan<byte> bytes, Span<float> samples, int count, int bytesPerSample)
    {
        for (int at = 0; at < count; at++)
        {
            var value = bytes.Slice(at * bytesPerSample, bytesPerSample);

            samples[at] = bytesPerSample switch
            {
                2 => BinaryPrimitives.ReadInt16LittleEndian(value) / 32768f,
                3 => ((value[0] << 8) | (value[1] << 16) | (value[2] << 24)) / 2147483648f,
                _ => BinaryPrimitives.ReadInt32LittleEndian(value) / 2147483648f,
            };
        }
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentException">The caller declared a format, which this provider cannot be selected by.</exception>
    /// <exception cref="OperationCanceledException">The open was cancelled before it finished.</exception>
    /// <exception cref="AudioFormatException">The claimed bytes are not a readable FLAC stream.</exception>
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
            return ValueTask.FromResult<IAudioStreamDecoder>(new FlacStreamingDecoder(stream));
        }
        catch (Exception ex) when (ex is not AudioFormatException and not OperationCanceledException and not OutOfMemoryException)
        {
            throw new AudioFormatException(CodecName, ex);
        }
    }
}
