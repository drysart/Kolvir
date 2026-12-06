namespace Kolvir.Feature.Audio;

/// <summary>
/// The byte handling every uncompressed stream decoder shares: fill a buffer, step over a chunk, and
/// turn interleaved little-endian samples into the planar float the graph renders.
/// </summary>
/// <remarks>
/// It is shared rather than written twice because a sign extension or a bound check that exists in two
/// places is a pair that can disagree, and the WAV decoder and the raw capture decoder ask exactly the
/// same questions of exactly the same sample widths.
/// </remarks>
internal static class PcmReader
{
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

    /// <summary>Reads up to the buffer's length, stopping at the end of the stream.</summary>
    /// <param name="stream">The stream to read.</param>
    /// <param name="buffer">Where the bytes go.</param>
    /// <returns>How many were read, which is fewer only at the end of the stream.</returns>
    public static int ReadUpTo(Stream stream, Span<byte> buffer)
    {
        int total = 0;

        while (total < buffer.Length)
        {
            int read = stream.Read(buffer[total..]);

            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    /// <summary>Reads up to the buffer's length, asynchronously and cancellably.</summary>
    /// <param name="stream">The stream to read.</param>
    /// <param name="buffer">Where the bytes go.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>How many were read, which is fewer only at the end of the stream.</returns>
    public static async ValueTask<int> ReadUpToAsync(
        Stream stream,
        Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        int total = 0;

        while (total < buffer.Length)
        {
            int read = await stream
                .ReadAsync(buffer[total..], cancellationToken)
                .ConfigureAwait(false);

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

    /// <summary>Steps over bytes asynchronously, failing if the stream ends first.</summary>
    /// <param name="stream">The stream to step over.</param>
    /// <param name="count">How many bytes to step over.</param>
    /// <param name="failure">The message for a stream that ends first.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <exception cref="InvalidDataException">The stream ended before the bytes did.</exception>
    public static async ValueTask SkipAsync(
        Stream stream,
        long count,
        string failure,
        CancellationToken cancellationToken)
    {
        if (count <= 0)
        {
            return;
        }

        var scratch = new byte[(int)Math.Min(count, 8192)];

        while (count > 0)
        {
            int want = (int)Math.Min(count, scratch.Length);
            int read = await stream
                .ReadAsync(scratch.AsMemory(0, want), cancellationToken)
                .ConfigureAwait(false);

            if (read == 0)
            {
                throw new InvalidDataException(failure);
            }

            count -= read;
        }
    }

    /// <summary>
    /// Turns whole interleaved frames into interleaved floats.
    /// </summary>
    /// <param name="source">The bytes read, which may end in a partial frame.</param>
    /// <param name="frameBytes">One frame's size, which is every channel's sample together.</param>
    /// <param name="channels">How many channels the frames are interleaved across.</param>
    /// <param name="encoding">How each stored sample is laid out.</param>
    /// <param name="destination">
    /// Where the samples go, interleaved: the first <c>frames * channels</c> entries are used, in the
    /// same frame-then-channel order the source holds them.
    /// </param>
    /// <returns>How many floats were written, which is <c>frames * channels</c>.</returns>
    /// <remarks>A trailing partial frame is not a sample and is dropped rather than becoming a click.</remarks>
    public static int ToInterleaved(
        ReadOnlySpan<byte> source,
        int frameBytes,
        int channels,
        RawPcmEncoding encoding,
        Span<float> destination)
    {
        int bytesPerSample = PcmSamples.BytesPerSample(encoding);
        int frames = Math.Min(source.Length / frameBytes, destination.Length / channels);

        for (int frame = 0; frame < frames; frame++)
        {
            for (int channel = 0; channel < channels; channel++)
            {
                int at = (frame * frameBytes) + (channel * bytesPerSample);

                destination[(frame * channels) + channel] =
                    PcmSamples.Read(source.Slice(at, bytesPerSample), encoding);
            }
        }

        return frames * channels;
    }
}
