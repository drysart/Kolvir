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
    /// A stream of verbatim frames: one monophonic 16-bit subframe each, preceded by a single
    /// STREAMINFO block that declares the rate, the channel count and the exact sample count.
    /// </summary>
    /// <param name="samples">The samples, whose length must be a multiple of <see cref="BlockSize"/>.</param>
    public static byte[] Build(short[] samples)
    {
        if (samples.Length == 0 || samples.Length % BlockSize != 0)
        {
            throw new ArgumentException($"Samples must be a nonzero multiple of {BlockSize}.", nameof(samples));
        }

        var bytes = new List<byte>(samples.Length * 2 + 128);

        bytes.AddRange("fLaC"u8.ToArray());
        bytes.AddRange(StreamInfo(samples.Length));

        for (int frame = 0; frame < samples.Length / BlockSize; frame++)
        {
            bytes.AddRange(Frame(samples, frame * BlockSize, frame));
        }

        return [.. bytes];
    }

    /// <summary>The STREAMINFO block: its header and its 34 bytes, with only one block in the file.</summary>
    private static byte[] StreamInfo(int totalSamples)
    {
        var block = new byte[38];

        // Last-metadata-block flag, block type 0 (STREAMINFO), then the 24-bit length 34.
        block[0] = 0x80;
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
        var frame = new byte[BlockSize * 2 + 9];
        int at = 0;

        // Sync 14 bits, reserved 0, blocking strategy 0 (fixed); block size 512; rate from STREAMINFO;
        // channel assignment 0 (mono); sample size 16 bits.
        frame[at++] = 0xFF;
        frame[at++] = 0xF8;
        frame[at++] = 0x90;
        frame[at++] = 0x08;
        frame[at++] = (byte)number;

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
