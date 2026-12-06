using System.Buffers.Binary;

namespace Kolvir.Feature.Audio.Flac.Tests;

/// <summary>
/// Builds FLAC streams byte by byte, so a test can say exactly what it means.
/// </summary>
/// <remarks>
/// <para>
/// <b>These frames carry real audio, not silence</b>, because FLAC has a subframe type that makes
/// that cheap: a <i>verbatim</i> subframe is the samples themselves, uncompressed and unfiltered. No
/// Huffman table, no rice partitions, no predictor - just 16-bit big-endian values behind a frame
/// header. So a fixture here can hold a 440 Hz sine, and a test can assert that the decoder puts the
/// energy in the 440 Hz bin, which is the part of a real decoder a silent fixture cannot reach.
/// </para>
/// <para>
/// What it does not cover is FLAC's compression: a verbatim subframe exercises the container, the
/// frame and subframe headers, the CRCs and the sample conversion, and never the residual coding. A
/// file that NLayer-style entropy decoding got wrong would still decode here. The report says so.
/// </para>
/// </remarks>
internal static class Flac
{
    /// <summary>The samples one frame of these fixtures holds.</summary>
    public const int BlockSize = 512;

    /// <summary>Sample rate every fixture declares.</summary>
    public const int SampleRate = 44_100;

    /// <summary>A sine at this frequency, used by the spectrum test.</summary>
    public const double ToneHz = 440;

    /// <summary>
    /// A mono 16-bit stream of a 440 Hz sine at half scale, <paramref name="frames"/> blocks long.
    /// </summary>
    /// <param name="frames">How many 512-sample frames to write.</param>
    public static byte[] Tone(int frames = 9)
    {
        int count = frames * BlockSize;
        var samples = new short[count];

        for (int at = 0; at < count; at++)
        {
            samples[at] = (short)Math.Round(Math.Sin(2 * Math.PI * ToneHz * at / SampleRate) * 0.5 * short.MaxValue);
        }

        return Build(samples);
    }

    /// <summary>
    /// A mono 16-bit ramp whose every sample is a known value, so a decode can be asserted exactly.
    /// </summary>
    /// <param name="frames">How many 512-sample frames to write.</param>
    public static byte[] Ramp(int frames = 9)
    {
        int count = frames * BlockSize;
        var samples = new short[count];

        // A ramp that ascends then descends, so a decoder cannot pass by returning a constant.
        for (int at = 0; at < count; at++)
        {
            samples[at] = (short)(at < count / 2 ? at : count - at);
        }

        return Build(samples);
    }

    /// <summary>The samples <see cref="Ramp"/> encodes, in order.</summary>
    /// <param name="frames">How many 512-sample frames the fixture holds.</param>
    public static short[] RampSamples(int frames = 9)
    {
        int count = frames * BlockSize;
        var samples = new short[count];

        for (int at = 0; at < count; at++)
        {
            samples[at] = (short)(at < count / 2 ? at : count - at);
        }

        return samples;
    }

    /// <summary>
    /// A fixture whose sample bytes look like compressed audio rather than like an arithmetic ramp.
    /// </summary>
    /// <param name="frames">How many 512-sample frames to write.</param>
    /// <remarks>
    /// <b>Why the fixture is noisy.</b> A ramp never contains the bit patterns of a frame sync, so a
    /// search that only validates frame boundaries correctly on tidy data passes every test built on
    /// one. Compressed frames contain sync-like patterns by accident, which is the condition a real
    /// file puts a seek in, so this generates them deterministically: a linear congruential sequence,
    /// the same every run, with no clock and no randomness.
    /// </remarks>
    public static short[] Noise(int frames = 44)
    {
        var samples = new short[frames * BlockSize];
        uint state = 12_345;

        for (int at = 0; at < samples.Length; at++)
        {
            state = (state * 1_103_515_245u) + 12_345u;
            samples[at] = (short)(state >> 16);
        }

        return samples;
    }

    /// <summary>
    /// A ramp long enough to have a half second in it, with every sample a value of its own so a seek
    /// can be asserted exactly.
    /// </summary>
    /// <param name="frames">How many 512-sample frames to write.</param>
    public static short[] Counting(int frames = 44)
    {
        var samples = new short[frames * BlockSize];

        for (int at = 0; at < samples.Length; at++)
        {
            // A sawtooth well inside the 16-bit range: no sample can contain the 0xFF that would look
            // like a frame sync, and neighbours differ by one so an off-by-one seek is visible.
            samples[at] = (short)(at % 30_000);
        }

        return samples;
    }

    /// <summary>
    /// A stream of verbatim frames: one monophonic 16-bit subframe each, preceded by a single
    /// STREAMINFO block that declares the rate, the channel count and the exact sample count.
    /// </summary>
    /// <param name="samples">The samples, whose length must be a multiple of <see cref="BlockSize"/>.</param>
    /// <param name="seekEvery">
    /// When positive, a SEEKTABLE is written with a point every this many frames - which is what makes a
    /// seek a lookup rather than a walk. Zero writes no seek table at all.
    /// </param>
    public static byte[] Build(short[] samples, int seekEvery = 0)
    {
        if (samples.Length == 0 || samples.Length % BlockSize != 0)
        {
            throw new ArgumentException($"Samples must be a nonzero multiple of {BlockSize}.", nameof(samples));
        }

        int frames = samples.Length / BlockSize;
        var bytes = new List<byte>(samples.Length * 2 + 128);
        var frameBodies = new List<byte[]>(frames);

        for (int frame = 0; frame < frames; frame++)
        {
            frameBodies.Add(Frame(samples, frame * BlockSize, frame));
        }

        bytes.AddRange("fLaC"u8.ToArray());

        // STREAMINFO is the last block only when there is no seek table behind it.
        bytes.AddRange(StreamInfo(samples.Length, last: seekEvery <= 0));

        if (seekEvery > 0)
        {
            bytes.AddRange(SeekTable(frames, seekEvery, frameBodies));
        }

        foreach (var body in frameBodies)
        {
            bytes.AddRange(body);
        }

        return [.. bytes];
    }

    /// <summary>
    /// A SEEKTABLE block: one point every <paramref name="every"/> frames, in the file's own format.
    /// </summary>
    /// <remarks>
    /// A point is the sample its frame begins at, the offset of that frame from the first frame's byte,
    /// and how many samples the frame holds - which is exactly the question a seek asks. The offsets
    /// are computed as the frames are laid out, so they are the real ones rather than a guess.
    /// </remarks>
    private static byte[] SeekTable(int frames, int every, List<byte[]> bodies)
    {
        var points = new List<(long Sample, long Offset)>();

        long offset = 0;

        for (int frame = 0; frame < frames; frame++)
        {
            if (frame % every == 0)
            {
                points.Add(((long)frame * BlockSize, offset));
            }

            offset += bodies[frame].Length;
        }

        var block = new byte[4 + (points.Count * 18)];

        block[0] = 0x80 | 0x03;      // last-metadata-block flag, block type 3 (SEEKTABLE)
        block[1] = (byte)((points.Count * 18) >> 16);
        block[2] = (byte)((points.Count * 18) >> 8);
        block[3] = (byte)(points.Count * 18);

        for (int at = 0; at < points.Count; at++)
        {
            BinaryPrimitives.WriteUInt64BigEndian(block.AsSpan(4 + (at * 18)), (ulong)points[at].Sample);
            BinaryPrimitives.WriteUInt64BigEndian(block.AsSpan(12 + (at * 18)), (ulong)points[at].Offset);
            BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(20 + (at * 18)), BlockSize);
        }

        return block;
    }

    /// <summary>The STREAMINFO block: its header and its 34 bytes.</summary>
    /// <param name="totalSamples">The sample count the file declares.</param>
    /// <param name="last">Whether this is the file's only metadata block.</param>
    private static byte[] StreamInfo(int totalSamples, bool last = true)
    {
        var block = new byte[38];

        // The last-metadata-block flag, block type 0 (STREAMINFO), then the 24-bit length 34.
        block[0] = (byte)(last ? 0x80 : 0x00);
        block[1] = 0x00;
        block[2] = 0x00;
        block[3] = 0x22;

        BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(4), BlockSize);
        BinaryPrimitives.WriteUInt16BigEndian(block.AsSpan(6), BlockSize);

        // Minimum and maximum frame size stay zero, which means "unknown" and is what a stream may say.
        ulong packed =
            ((ulong)(SampleRate & 0xF_FFFF) << 44) |
            ((ulong)(1 - 1) << 41) |
            ((ulong)(16 - 1) << 36) |
            ((ulong)totalSamples & 0xF_FFFF_FFFF);

        BinaryPrimitives.WriteUInt64BigEndian(block.AsSpan(14), packed);

        return block;
    }

    /// <summary>One fixed-blocksize frame holding a single verbatim subframe.</summary>
    private static byte[] Frame(short[] samples, int offset, int number)
    {
        var frame = new byte[BlockSize * 2 + 15];
        int at = 0;

        // Sync 14 bits, reserved 0, blocking strategy 0 (fixed); block size 512; rate from STREAMINFO;
        // channel assignment 0 (mono); sample size 16 bits.
        frame[at++] = 0xFF;
        frame[at++] = 0xF8;
        frame[at++] = 0x90;
        frame[at++] = 0x08;
        at = WriteNumber(frame, at, number);

        // Taken to a local first: in the one-line form the index would be evaluated before the
        // argument, so the CRC would cover a byte the array has not yet been given.
        byte crc8 = Crc8(frame.AsSpan(0, at));

        frame[at++] = crc8;

        // Subframe header: zero bit, type 1 (verbatim), no wasted bits.
        frame[at++] = 0x02;

        for (int sample = 0; sample < BlockSize; sample++)
        {
            BinaryPrimitives.WriteInt16BigEndian(frame.AsSpan(at), samples[offset + sample]);
            at += 2;
        }

        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(at), Crc16(frame.AsSpan(0, at)));

        return frame.AsSpan(0, at + 2).ToArray();
    }

    /// <summary>
    /// Writes a frame number the way a header carries it, which is the UTF-8 coding and not a byte: a
    /// file of more than 127 frames would otherwise declare numbers no decoder may accept.
    /// </summary>
    private static int WriteNumber(byte[] frame, int at, int number)
    {
        if (number < 0x80)
        {
            frame[at++] = (byte)number;

            return at;
        }

        if (number < 0x800)
        {
            frame[at++] = (byte)(0xC0 | (number >> 6));
            frame[at++] = (byte)(0x80 | (number & 0x3F));

            return at;
        }

        frame[at++] = (byte)(0xE0 | (number >> 12));
        frame[at++] = (byte)(0x80 | ((number >> 6) & 0x3F));
        frame[at++] = (byte)(0x80 | (number & 0x3F));

        return at;
    }

    /// <summary>The CRC-8 a FLAC frame header carries, polynomial 0x07.</summary>
    private static byte Crc8(ReadOnlySpan<byte> bytes)
    {
        byte crc = 0;

        foreach (byte value in bytes)
        {
            crc ^= value;

            for (int bit = 0; bit < 8; bit++)
            {
                crc = (byte)((crc & 0x80) != 0 ? (crc << 1) ^ 0x07 : crc << 1);
            }
        }

        return crc;
    }

    /// <summary>The CRC-16 a whole frame carries, polynomial 0x8005.</summary>
    private static ushort Crc16(ReadOnlySpan<byte> bytes)
    {
        ushort crc = 0;

        foreach (byte value in bytes)
        {
            crc ^= (ushort)(value << 8);

            for (int bit = 0; bit < 8; bit++)
            {
                crc = (ushort)((crc & 0x8000) != 0 ? (crc << 1) ^ 0x8005 : crc << 1);
            }
        }

        return crc;
    }
}
