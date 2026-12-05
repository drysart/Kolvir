namespace Kolvir.Feature.Audio;

/// <summary>
/// The two things every uncompressed decoder in this package does with a stream: turn a known number
/// of frames into a buffer, and read an unknown number of them into one it allocates at the end.
/// </summary>
/// <remarks>
/// <para>
/// A provider that knows its length from the header allocates one <see cref="AudioBuffer"/> and writes
/// into it; a provider that does not - a stream being written as it is read - accumulates decoded
/// chunks and copies them once into the buffer it finally allocates. The copy is paid only by the
/// unknown-length case and is bounded by
/// <see cref="AudioClipFactory.DefaultBufferLimit"/>, the same limit the factory refuses above.
/// </para>
/// <para>
/// It is shared rather than written twice because a sign extension or a bound check that exists in two
/// places is a pair that can disagree, and the WAV reader and the raw capture reader ask exactly the
/// same questions of exactly the same sample widths.
/// </para>
/// </remarks>
internal static class PcmDecoder
{
    /// <summary>
    /// Allocates a buffer for <paramref name="frames"/> frames, fills it, and wraps it as clip data -
    /// disposing the buffer if the stream turns out to be short, so a refused file does not leave
    /// native memory behind.
    /// </summary>
    /// <param name="stream">The stream, positioned at the first sample.</param>
    /// <param name="encoding">How each stored sample is laid out.</param>
    /// <param name="frameBytes">One frame's size, which is every channel's sample together.</param>
    /// <param name="channels">How many channels the frames are interleaved across.</param>
    /// <param name="sampleRate">The rate the samples are at, in Hz.</param>
    /// <param name="frames">How many frames the stream is expected to hold.</param>
    /// <param name="codec">The name the resulting data reports.</param>
    /// <param name="truncated">The failure for a stream that ends before the frames do.</param>
    /// <returns>The data, with a buffer it owns.</returns>
    /// <exception cref="AudioFormatException">The frames would exceed <see cref="AudioClipFactory.DefaultBufferLimit"/>.</exception>
    /// <exception cref="InvalidDataException">The stream ended before the frames did.</exception>
    public static AudioClipData FillNew(
        Stream stream,
        RawPcmEncoding encoding,
        int frameBytes,
        int channels,
        int sampleRate,
        int frames,
        string codec,
        string truncated)
    {
        CheckDecodedSize(frames, channels);

        var buffer = new AudioBuffer(channels, frames, sampleRate);

        try
        {
            Fill(stream, buffer, encoding, frameBytes, frames, truncated);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }

        return new AudioClipData(buffer, codec: codec);
    }

    /// <summary>
    /// Reads exactly <paramref name="frames"/> interleaved frames into <paramref name="buffer"/>'s
    /// planes.
    /// </summary>
    /// <param name="stream">The stream, positioned at the first sample.</param>
    /// <param name="buffer">The buffer, sized for the frames.</param>
    /// <param name="encoding">How each stored sample is laid out.</param>
    /// <param name="frameBytes">One frame's size, which is every channel's sample together.</param>
    /// <param name="frames">How many frames the stream is expected to hold.</param>
    /// <param name="truncated">The failure for a stream that ends before the frames do.</param>
    /// <exception cref="InvalidDataException">The stream ended before the frames did.</exception>
    public static void Fill(
        Stream stream,
        AudioBuffer buffer,
        RawPcmEncoding encoding,
        int frameBytes,
        int frames,
        string truncated)
    {
        int bytesPerSample = PcmSamples.BytesPerSample(encoding);
        var block = new byte[frameBytes * 1024];
        var plane = new float[block.Length / frameBytes];
        int done = 0;

        while (done < frames)
        {
            int wantFrames = Math.Min(frames - done, plane.Length);
            int want = wantFrames * frameBytes;

            if (ReadUpTo(stream, block, want) < want)
            {
                throw new InvalidDataException(truncated);
            }

            for (int channel = 0; channel < buffer.NumberOfChannels; channel++)
            {
                for (int frame = 0; frame < wantFrames; frame++)
                {
                    int at = (frame * frameBytes) + (channel * bytesPerSample);
                    plane[frame] = PcmSamples.Read(block.AsSpan(at, bytesPerSample), encoding);
                }

                plane.AsSpan(0, wantFrames).CopyTo(buffer.GetChannelData(channel)[done..]);
            }

            done += wantFrames;
        }
    }

    /// <summary>
    /// Reads frames until the stream ends, then allocates the buffer they need and copies them in.
    /// </summary>
    /// <param name="stream">The stream, positioned at the first sample.</param>
    /// <param name="encoding">How each stored sample is laid out.</param>
    /// <param name="frameBytes">One frame's size, which is every channel's sample together.</param>
    /// <param name="channels">How many channels the frames are interleaved across.</param>
    /// <param name="sampleRate">The rate the samples are at, in Hz.</param>
    /// <param name="codec">The name the resulting data reports.</param>
    /// <returns>The data, with a buffer it owns.</returns>
    /// <exception cref="AudioFormatException">The decoded audio exceeded <see cref="AudioClipFactory.DefaultBufferLimit"/>.</exception>
    /// <exception cref="InvalidDataException">The stream held no complete frame.</exception>
    /// <remarks>
    /// This is the path an endless stream takes, so the bound is checked as the frames arrive: a live
    /// source reaches it and fails with a message that names the limit, rather than growing the process
    /// until it dies.
    /// </remarks>
    public static AudioClipData Accumulate(
        Stream stream,
        RawPcmEncoding encoding,
        int frameBytes,
        int channels,
        int sampleRate,
        string codec)
    {
        long limit = AudioClipFactory.DefaultBufferLimit;
        int bytesPerSample = PcmSamples.BytesPerSample(encoding);

        var samples = new List<float>[channels];

        for (int channel = 0; channel < channels; channel++)
        {
            samples[channel] = [];
        }

        var block = new byte[frameBytes * 1024];
        long frames = 0;

        while (true)
        {
            int read = ReadUpTo(stream, block, block.Length);

            // A trailing partial frame is not a sample and must not become a click.
            int whole = read - (read % frameBytes);

            if (whole > 0)
            {
                int count = whole / frameBytes;

                for (int channel = 0; channel < channels; channel++)
                {
                    for (int frame = 0; frame < count; frame++)
                    {
                        int at = (frame * frameBytes) + (channel * bytesPerSample);
                        samples[channel].Add(PcmSamples.Read(block.AsSpan(at, bytesPerSample), encoding));
                    }
                }

                frames += count;

                if (frames * channels * sizeof(float) > limit)
                {
                    throw AudioFormatException.TooLargeToBuffer(limit);
                }
            }

            if (read < block.Length)
            {
                break;
            }
        }

        if (frames == 0)
        {
            throw new InvalidDataException("The stream has no audio frames.");
        }

        int frameCount = (int)frames;
        CheckDecodedSize(frameCount, channels);

        var buffer = new AudioBuffer(channels, frameCount, sampleRate);

        for (int channel = 0; channel < channels; channel++)
        {
            System.Runtime.InteropServices.CollectionsMarshal
                .AsSpan(samples[channel])
                .CopyTo(buffer.GetChannelData(channel));
        }

        return new AudioClipData(buffer, codec: codec);
    }

    /// <summary>Refuses an amount of decoded audio the factory would refuse anyway.</summary>
    /// <param name="frames">How many frames the buffer would hold.</param>
    /// <param name="channels">How many channels the buffer would hold.</param>
    /// <exception cref="AudioFormatException">The frames would exceed <see cref="AudioClipFactory.DefaultBufferLimit"/>.</exception>
    public static void CheckDecodedSize(int frames, int channels)
    {
        long limit = AudioClipFactory.DefaultBufferLimit;

        if ((long)frames * channels * sizeof(float) > limit)
        {
            throw AudioFormatException.TooLargeToBuffer(limit);
        }
    }

    /// <summary>Reads up to <paramref name="count"/> bytes, stopping at the end of the stream.</summary>
    /// <param name="stream">The stream to read.</param>
    /// <param name="buffer">Where the bytes go.</param>
    /// <param name="count">How many bytes are wanted.</param>
    /// <returns>How many were read, which is fewer only at the end of the stream.</returns>
    public static int ReadUpTo(Stream stream, byte[] buffer, int count)
    {
        int total = 0;

        while (total < count)
        {
            int read = stream.Read(buffer, total, count - total);

            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    /// <summary>Steps over bytes this decoder has no use for, failing if the stream ends first.</summary>
    /// <param name="stream">The stream to step over.</param>
    /// <param name="count">How many bytes to step over.</param>
    /// <param name="failure">The message for a stream that ends first.</param>
    /// <exception cref="InvalidDataException">The stream ended before the bytes did.</exception>
    public static void Skip(Stream stream, long count, string failure)
    {
        if (count <= 0)
        {
            return;
        }

        var scratch = new byte[(int)Math.Min(count, 8192)];

        while (count > 0)
        {
            int want = (int)Math.Min(count, scratch.Length);
            int read = stream.Read(scratch, 0, want);

            if (read == 0)
            {
                throw new InvalidDataException(failure);
            }

            count -= read;
        }
    }
}
