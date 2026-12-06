namespace Kolvir.Feature.Audio.Mp3;

/// <summary>
/// The two headers an MPEG audio file states about itself before any audio: the frame header that
/// says how long its frames are and how many samples each holds, and the variable-bitrate tag that
/// says how many frames there are.
/// </summary>
/// <remarks>
/// <para>
/// <b>It exists for the one fact NLayer cannot give without reading the whole file.</b> The decoder
/// can tell a stream's rate and channel count from its first frame, but its frame count only from a
/// Xing or VBRI tag - and when there is none, NLayer answers by decoding to the end, which is exactly
/// the work <c>OpenAsync</c> exists to avoid. So the tag is parsed here, from bytes that have already
/// been read, and a file without one reports no duration rather than paying for a scan.
/// </para>
/// <para>
/// It is also the definition of an MPEG frame that <see cref="Mp3AudioFormatProvider"/> claims with,
/// so there is one place that decides what those fourteen bits mean.
/// </para>
/// </remarks>
internal static class Mp3FrameHeader
{
    /// <summary>The sample rates of the three MPEG versions, indexed by the header's two bits.</summary>
    private static readonly int[] Mpeg1Rates = [44100, 48000, 32000];

    private static readonly int[] Mpeg2Rates = [22050, 24000, 16000];

    private static readonly int[] Mpeg25Rates = [11025, 12000, 8000];

    /// <summary>What one frame header says, in the terms the rest of the package uses.</summary>
    internal readonly record struct Frame(
        int Version,
        int Layer,
        int SampleRate,
        int Channels,
        int SamplesPerFrame,
        int SideInfoBytes);

    /// <summary>Reads the frame header at <paramref name="offset"/>, or reports that there is not one.</summary>
    /// <param name="data">The bytes to read from, which may be a truncated prefix.</param>
    /// <param name="offset">Where the four-byte header starts.</param>
    /// <param name="frame">The header, when there is one.</param>
    internal static bool TryParse(ReadOnlySpan<byte> data, int offset, out Frame frame)
    {
        frame = default;

        if (offset < 0 || offset + 4 > data.Length)
        {
            return false;
        }

        if (data[offset] != 0xFF || (data[offset + 1] & 0xE0) != 0xE0)
        {
            return false;
        }

        int versionBits = (data[offset + 1] >> 3) & 0x03;
        int layerBits = (data[offset + 1] >> 1) & 0x03;
        int bitRateIndex = (data[offset + 2] >> 4) & 0x0F;
        int rateIndex = (data[offset + 2] >> 2) & 0x03;
        int channelMode = (data[offset + 3] >> 6) & 0x03;
        bool hasCrc = (data[offset + 1] & 0x01) == 0;

        // 01 in the version field is reserved, 00 in the layer field is reserved, 0000 and 1111 are
        // not bitrates, and 11 is not a sample rate.
        if (versionBits == 1 || layerBits == 0 || bitRateIndex is 0 or 15 || rateIndex == 3)
        {
            return false;
        }

        int version = versionBits switch
        {
            0 => 25,
            2 => 2,
            _ => 1,
        };

        int layer = 4 - layerBits;
        int sampleRate = version switch
        {
            1 => Mpeg1Rates[rateIndex],
            2 => Mpeg2Rates[rateIndex],
            _ => Mpeg25Rates[rateIndex],
        };

        int channels = channelMode == 3 ? 1 : 2;

        // Layer III splits Layer III frame length into "samples" differently by version, and its side
        // information - which is what the Xing tag sits behind - depends on both version and channels.
        int samplesPerFrame = layer switch
        {
            1 => 384,
            2 => 1152,
            _ => version == 1 ? 1152 : 576,
        };

        int sideInfo = layer switch
        {
            1 => 0,
            2 => 0,
            _ => version == 1
                ? (channels == 1 ? 17 : 32)
                : (channels == 1 ? 9 : 17),
        };

        frame = new Frame(version, layer, sampleRate, channels, samplesPerFrame, 4 + (hasCrc ? 2 : 0) + sideInfo);

        return true;
    }

    /// <summary>
    /// Finds the first frame after any tag at the front of <paramref name="data"/>.
    /// </summary>
    /// <param name="data">The bytes, which may hold an <c>ID3</c> tag and then frames.</param>
    /// <param name="frame">The frame header, when one was found.</param>
    /// <returns>The offset of the frame, or -1 when the data holds none.</returns>
    internal static int FindFirstFrame(ReadOnlySpan<byte> data, out Frame frame)
    {
        frame = default;

        int start = SkipId3v2(data);

        // A tag is followed by the audio, so the first legal header at or after it is the first frame
        // of the stream. Anything that needs a second confirming header would refuse a truncated
        // prefix, and a prefix is all this is guaranteed to have.
        for (int offset = start; offset + 4 <= data.Length; offset++)
        {
            if (TryParse(data, offset, out frame))
            {
                return offset;
            }
        }

        return -1;
    }

    /// <summary>How many bytes the <c>ID3v2</c> tag at the front of <paramref name="data"/> occupies.</summary>
    /// <param name="data">The bytes to read, which may be shorter than the tag.</param>
    /// <returns>The tag's length including its header, or zero when there is no tag.</returns>
    internal static int SkipId3v2(ReadOnlySpan<byte> data)
    {
        if (data.Length < 10
            || data[0] != (byte)'I'
            || data[1] != (byte)'D'
            || data[2] != (byte)'3')
        {
            return 0;
        }

        // The size is four syncsafe bytes: seven bits each, high bit clear.
        if ((data[6] & 0x80) != 0 || (data[7] & 0x80) != 0 || (data[8] & 0x80) != 0 || (data[9] & 0x80) != 0)
        {
            return 0;
        }

        int size = (data[6] << 21) | (data[7] << 14) | (data[8] << 7) | data[9];
        int footer = (data[5] & 0x10) != 0 ? 10 : 0;

        return 10 + size + footer;
    }

    /// <summary>
    /// Reads the Xing, Info or VBRI tag in the first frame, which is where a stream says how long it
    /// is without being decoded.
    /// </summary>
    /// <param name="data">The bytes, holding at least the first frame.</param>
    /// <param name="frameOffset">Where the first frame starts, as <see cref="FindFirstFrame"/> found it.</param>
    /// <param name="frame">The first frame's header.</param>
    /// <param name="info">The tag, when there is one.</param>
    internal static bool TryReadVbrTag(
        ReadOnlySpan<byte> data,
        int frameOffset,
        in Frame frame,
        out VbrTag info)
    {
        info = default;

        if (frameOffset < 0)
        {
            return false;
        }

        // VBRI sits at a fixed offset from the frame header, and Xing/Info behind the side information
        // - which is why the header has to be parsed before this can look for either.
        int vbri = frameOffset + 36;

        if (vbri + 26 <= data.Length
            && data[vbri] == (byte)'V'
            && data[vbri + 1] == (byte)'B'
            && data[vbri + 2] == (byte)'R'
            && data[vbri + 3] == (byte)'I')
        {
            long frames = ReadBigEndian32(data, vbri + 14);

            info = new VbrTag(frames, Delay: 0, Padding: 0);
            return frames > 0;
        }

        int xing = frameOffset + frame.SideInfoBytes;

        if (xing + 8 > data.Length
            || data[xing] != (byte)'X'
            || data[xing + 1] != (byte)'i'
            || data[xing + 2] != (byte)'n'
            || data[xing + 3] != (byte)'g')
        {
            // "Info" is the same tag written by a constant-bitrate encoder, and it carries the same
            // count.
            if (xing + 8 > data.Length
                || data[xing] != (byte)'I'
                || data[xing + 1] != (byte)'n'
                || data[xing + 2] != (byte)'f'
                || data[xing + 3] != (byte)'o')
            {
                return false;
            }
        }

        int flags = (int)ReadBigEndian32(data, xing + 4);

        if ((flags & 0x01) == 0)
        {
            // A tag without a frame count says nothing about length, which is the one thing it was
            // read for.
            return false;
        }

        long frameCount = ReadBigEndian32(data, xing + 8);

        if (frameCount <= 0)
        {
            return false;
        }

        // LAME writes the encoder's delay and padding into the tag that follows the Xing fields, and
        // they are not audio: a 1152-sample frame of encoder priming at each end is 26 ms of silence
        // that the duration must not claim.
        (int delay, int padding) = ReadLameGap(data, xing);

        info = new VbrTag(frameCount, delay, padding);

        return true;
    }

    /// <summary>Reads the encoder delay and padding from the LAME extension of a Xing tag.</summary>
    private static (int Delay, int Padding) ReadLameGap(ReadOnlySpan<byte> data, int xing)
    {
        // The Xing fields are 120 bytes - the four-byte id, flags, frames, bytes, a 100-byte seek
        // table and quality - and LAME's tag starts where they end.
        int lame = xing + 120;

        if (lame + 24 > data.Length)
        {
            return (0, 0);
        }

        for (int index = 0; index < 4; index++)
        {
            byte value = data[lame + index];

            if (value < 0x20 || value > 0x7E)
            {
                return (0, 0);
            }
        }

        int low = data[lame + 21];
        int middle = data[lame + 22];
        int high = data[lame + 23];

        return ((low << 4) | (middle >> 4), ((middle & 0x0F) << 8) | high);
    }

    private static long ReadBigEndian32(ReadOnlySpan<byte> data, int offset) =>
        ((long)data[offset] << 24) | ((long)data[offset + 1] << 16) | ((long)data[offset + 2] << 8) | data[offset + 3];

    /// <summary>What a stream's variable-bitrate tag declares.</summary>
    internal readonly record struct VbrTag(long Frames, int Delay, int Padding)
    {
        /// <summary>The audio samples the tag claims, with the encoder's padding and priming removed.</summary>
        public long Samples(int samplesPerFrame) =>
            Math.Max(0, (Frames * samplesPerFrame) - Delay - Padding);
    }
}
