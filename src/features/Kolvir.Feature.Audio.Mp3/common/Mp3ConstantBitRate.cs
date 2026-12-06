namespace Kolvir.Feature.Audio.Mp3;

/// <summary>
/// How long a constant-bitrate file is, from its length rather than from a tag that declares it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this is arithmetic and not a guess.</b> A Layer III file at one bitrate is a sequence of
/// frames that are all the same number of bytes - <see cref="Mp3FrameHeader.Frame.FrameLength"/> - so
/// the file's length divided by a frame's length <em>is</em> its frame count, and the bitrate divided
/// into the file's bits <em>is</em> its duration. That is what a browser shows for a tagless CBR file
/// and what this computes. The estimate a duration-by-bitrate usually means - file size over an
/// assumed average rate - is a different and dishonest thing for a variable-bitrate file, which is
/// why the file has to prove it is constant first.
/// </para>
/// <para>
/// <b>Three checks make it prove it.</b> The audio region must divide evenly by one frame's length: a
/// variable-bitrate file has frames of several lengths and only an accident makes their total a
/// multiple of the first one's. The last frame, at the file's end minus one frame, must parse as a
/// frame of the same version, layer, rate and bitrate - so the file really does consist of frames of
/// that size right up to its end, rather than merely starting with one. And a few frames spread
/// through the middle must say the same, so a file that is constant at both ends and not in between
/// is still refused. A tagless VBR file would have to satisfy all three by accident.
/// </para>
/// <para>
/// <b>What it cannot do.</b> A frame is a whole number of bytes and a bitrate need not divide evenly
/// by it, so an encoder pads some frames by one byte and drops others: at 44.1 kHz a 128 kbit/s frame
/// is 417.96 bytes, and the stream alternates 417s and 418s. Such a file is not a multiple of one frame
/// length and is refused, which is the honest answer - its exact duration is a scan. At 48 kHz every
/// bitrate in the table divides exactly, so a 48 kHz CBR file has no padding and the arithmetic is
/// exact. Where it does apply, the result is the sample count to within a fraction of a percent, and
/// a tag or a scan remains the trustworthy answer.
/// </para>
/// </remarks>
internal static class Mp3ConstantBitRate
{
    /// <summary>How many frames to check between the first one and the last.</summary>
    private const int Probes = 3;

    /// <summary>
    /// Measures a file whose frames are all one length, and reports nothing when it cannot prove they
    /// are.
    /// </summary>
    /// <param name="stream">The stream, which this seeks in and restores.</param>
    /// <param name="first">The first frame's header.</param>
    /// <param name="firstFrameOffset">Where the audio starts, past any tag in front of it.</param>
    /// <param name="duration">The length the arithmetic gives, when it does.</param>
    /// <returns>True when the file was proved constant and measured.</returns>
    /// <remarks>
    /// Layer III only, and only when the first frame states a bitrate: the package decodes nothing
    /// else, and "free format" has no rate to divide by. The stream is left where it was found, because
    /// the decoder that owns it is about to read from that position.
    /// </remarks>
    internal static bool TryMeasure(
        Stream stream,
        in Mp3FrameHeader.Frame first,
        int firstFrameOffset,
        out TimeSpan duration)
    {
        duration = default;

        if (first.Layer != 3 || first.BitRate <= 0 || first.SampleRate <= 0 || firstFrameOffset < 0)
        {
            return false;
        }

        // A stream that cannot seek has no length to divide and no way back to its position.
        if (!stream.CanSeek)
        {
            return false;
        }

        long length;

        try
        {
            length = stream.Length;
        }
        catch (NotSupportedException)
        {
            return false;
        }

        long audio = length - firstFrameOffset;
        int frameLength = first.FrameLength;

        if (frameLength <= 0 || audio <= 0 || audio % frameLength != 0)
        {
            return false;
        }

        long frames = audio / frameLength;
        long position = stream.Position;

        try
        {
            if (!HoldsFramesOf(stream, length - frameLength, first))
            {
                return false;
            }

            for (int probe = 1; probe <= Probes; probe++)
            {
                long offset = firstFrameOffset + ((frames * probe / (Probes + 1)) * frameLength);

                if (!HoldsFramesOf(stream, offset, first))
                {
                    return false;
                }
            }
        }
        finally
        {
            stream.Position = position;
        }

        // Bits in the audio region over bits per second: the length of the audio, exactly, for a file
        // whose frames are all the length the first one is.
        duration = TimeSpan.FromSeconds((double)audio * 8 / first.BitRate);

        return true;
    }

    /// <summary>Whether a frame at <paramref name="offset"/> is the same kind of frame as the first.</summary>
    private static bool HoldsFramesOf(Stream stream, long offset, in Mp3FrameHeader.Frame first)
    {
        if (offset < 0)
        {
            return false;
        }

        Span<byte> header = stackalloc byte[4];

        stream.Position = offset;

        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
        {
            return false;
        }

        return Mp3FrameHeader.TryParse(header, 0, out var candidate)
            && candidate.Version == first.Version
            && candidate.Layer == first.Layer
            && candidate.SampleRate == first.SampleRate
            && candidate.BitRate == first.BitRate
            && candidate.Channels == first.Channels;
    }
}
