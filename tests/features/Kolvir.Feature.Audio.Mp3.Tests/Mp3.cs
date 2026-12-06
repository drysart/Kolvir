using System.Buffers.Binary;
using System.Text;

namespace Kolvir.Feature.Audio.Mp3.Tests;

/// <summary>
/// Builds MPEG-1 Layer III streams byte by byte, so a test can say exactly what it means.
/// </summary>
/// <remarks>
/// <para>
/// The frames are silence: a Layer III frame whose side information and main data are all zero
/// decodes to zero samples, which is a valid frame and the only kind this file can produce without an
/// encoder. What that leaves worth asserting is the container - the frame count, the rate, the
/// channel count, the Xing header's arithmetic and the ID3 tag in front - and it is exactly the part
/// this package's provider is responsible for. NLayer's own numeric output is its business.
/// </para>
/// <para>
/// <b>A tone cannot be built by this file, and is not built by it.</b> Encoding a spectral line means
/// writing Huffman-coded granules and scalefactor bands, which is an encoder rather than a fixture.
/// The tone that the 440 Hz-bin test needs is a committed binary instead, made once by Media
/// Foundation and frozen: see <see cref="Mp3ToneFixture"/>. Silence stays here because the container
/// cases - a false Xing count, a bitrate that changes per frame - are cheaper to build than to encode,
/// and each of them says exactly what it means.
/// </para>
/// </remarks>
internal static class Mp3
{
    /// <summary>How many samples one MPEG-1 Layer III frame holds.</summary>
    public const int SamplesPerFrame = 1152;

    /// <summary>MPEG-1 Layer III bitrates, indexed by the header's four-bit field.</summary>
    private static readonly int[] Bitrates =
        [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];

    /// <summary>A constant-bitrate stream of silent frames, with no Xing header.</summary>
    /// <param name="frames">How many frames to write.</param>
    /// <param name="sampleRate">44100 or 48000.</param>
    /// <param name="stereo">True for two channels.</param>
    /// <param name="bitrateIndex">
    /// The header's four-bit bitrate field, which is index 9 - 128 kbit/s - by default. 14 is 320
    /// kbit/s, the top of MPEG-1's ladder.
    /// </param>
    public static byte[] Cbr(int frames, int sampleRate = 44_100, bool stereo = false, int bitrateIndex = 9)
    {
        var bytes = new List<byte>(frames * 420);

        for (int frame = 0; frame < frames; frame++)
        {
            bytes.AddRange(Frame(sampleRate, stereo, bitrateIndex));
        }

        return [.. bytes];
    }

    /// <summary>A stream whose bitrate changes frame by frame, with no Xing header.</summary>
    /// <param name="frames">How many frames to write.</param>
    /// <param name="sampleRate">44100 or 48000.</param>
    /// <param name="stereo">True for two channels.</param>
    public static byte[] VbrWithoutXing(int frames, int sampleRate = 44_100, bool stereo = false)
    {
        var bytes = new List<byte>(frames * 420);

        for (int frame = 0; frame < frames; frame++)
        {
            bytes.AddRange(Frame(sampleRate, stereo, bitrateIndex: 9 + (frame % 2)));
        }

        return [.. bytes];
    }

    /// <summary>
    /// A stream whose first frame carries a Xing header declaring how many frames follow it.
    /// </summary>
    /// <param name="audioFrames">
    /// How many frames of audio follow the header frame, which is how many the stream holds.
    /// </param>
    /// <param name="sampleRate">44100 or 48000.</param>
    /// <param name="stereo">True for two channels.</param>
    /// <param name="declaredFrames">
    /// What the header claims, when a test wants it to disagree with the frames that follow: a
    /// decoder that believes the header and one that walks the stream then give different answers.
    /// </param>
    public static byte[] VbrWithXing(
        int audioFrames,
        int sampleRate = 44_100,
        bool stereo = false,
        int? declaredFrames = null)
    {
        var bytes = new List<byte>((audioFrames + 1) * 420);

        bytes.AddRange(Frame(sampleRate, stereo, bitrateIndex: 9, xingFrames: declaredFrames ?? audioFrames));

        for (int frame = 0; frame < audioFrames; frame++)
        {
            bytes.AddRange(Frame(sampleRate, stereo, bitrateIndex: 9 + (frame % 2)));
        }

        return [.. bytes];
    }

    /// <summary>Puts an ID3v2.3 tag of <paramref name="tagBytes"/> bytes in front of a stream.</summary>
    /// <param name="audio">The frames the tag precedes.</param>
    /// <param name="tagBytes">How large the tag is, which is how far the frames are pushed along.</param>
    public static byte[] WithId3v2(byte[] audio, int tagBytes = 96 * 1024)
    {
        var bytes = new byte[10 + tagBytes + audio.Length];

        bytes[0] = (byte)'I';
        bytes[1] = (byte)'D';
        bytes[2] = (byte)'3';
        bytes[3] = 3;
        bytes[4] = 0;
        bytes[5] = 0;

        // The size is syncsafe: seven bits per byte, which is what keeps an 0xFF out of it.
        bytes[6] = (byte)((tagBytes >> 21) & 0x7F);
        bytes[7] = (byte)((tagBytes >> 14) & 0x7F);
        bytes[8] = (byte)((tagBytes >> 7) & 0x7F);
        bytes[9] = (byte)(tagBytes & 0x7F);

        audio.CopyTo(bytes, 10 + tagBytes);

        return bytes;
    }

    /// <summary>Bytes that are not MPEG audio, for the claim that refuses them.</summary>
    public static byte[] NotMp3() => Encoding.ASCII.GetBytes("RIFF....WAVEfmt not a frame at all, really.");

    /// <summary>One silent frame, optionally with the Xing header a first frame carries.</summary>
    private static byte[] Frame(int sampleRate, bool stereo, int bitrateIndex, int? xingFrames = null)
    {
        int sideInfo = stereo ? 32 : 17;
        int bitrate = Bitrates[bitrateIndex] * 1000;
        var frame = new byte[(144 * bitrate / sampleRate) + 0];

        // Sync, MPEG-1, Layer III, no CRC.
        frame[0] = 0xFF;
        frame[1] = 0xFB;

        // Bitrate index, sample rate index, no padding.
        frame[2] = (byte)((bitrateIndex << 4) | (SampleRateIndex(sampleRate) << 2));

        // Stereo is 00 and mono is 11; the original bit is set because this is a stream we built.
        frame[3] = (byte)((stereo ? 0x00 : 0xC0) | 0x04);

        if (xingFrames is int count)
        {
            // The tag sits where a decoder looks for it: after the header and the side information.
            int at = 4 + sideInfo;

            frame[at] = (byte)'X';
            frame[at + 1] = (byte)'i';
            frame[at + 2] = (byte)'n';
            frame[at + 3] = (byte)'g';

            // Flag 1: a frame count follows, big-endian.
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(at + 4, 4), 1);
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(at + 8, 4), count);
        }

        return frame;
    }

    private static int SampleRateIndex(int sampleRate) => sampleRate switch
    {
        44_100 => 0,
        48_000 => 1,
        32_000 => 2,
        _ => throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "Not an MPEG-1 rate."),
    };
}
