using System.Buffers.Binary;
using System.Text;

namespace Kolvir.Feature.AssetLoading.Audio.Tests;

/// <summary>
/// The two byte sequences the suite needs: a WAV a provider decodes whole, and an MP3 a provider
/// streams.
/// </summary>
/// <remarks>
/// Both are built byte by byte so a test says exactly what it means rather than shipping a binary it
/// cannot read. The MP3 frames are silence - a Layer III frame whose side information and main data
/// are zero is a valid frame - because the container is what decides streaming, and the samples are
/// the library's own business.
/// </remarks>
internal static class AudioFixtures
{
    /// <summary>A canonical 16-bit PCM WAV, which no provider in this feature streams.</summary>
    /// <param name="samples">How many samples to write.</param>
    /// <param name="sampleRate">The rate the header declares.</param>
    public static byte[] Wav(int samples, int sampleRate = 8000)
    {
        int dataBytes = samples * 2;

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));

        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((ushort)1);
        writer.Write((ushort)1);
        writer.Write(sampleRate);
        writer.Write(sampleRate * 2);
        writer.Write((ushort)2);
        writer.Write((ushort)16);

        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);
        writer.Write(new byte[dataBytes]);

        return stream.ToArray();
    }

    /// <summary>
    /// A file that claims to be a WAV and cannot be decoded: a RIFF/WAVE header whose format chunk
    /// declares a compression this reader must refuse.
    /// </summary>
    public static byte[] BrokenWav()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);

        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + 8);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));

        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);

        // Format tag 7 is mu-law, which this reader does not decode: the header is well formed and the
        // format is one it must refuse, which is the difference between "cannot open" and "not audio".
        writer.Write((ushort)7);
        writer.Write((ushort)1);
        writer.Write(8000);
        writer.Write(8000);
        writer.Write((ushort)1);
        writer.Write((ushort)8);

        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(8);
        writer.Write(new byte[8]);

        return stream.ToArray();
    }

    /// <summary>A constant-bitrate stream of silent MPEG-1 Layer III frames, which streams.</summary>
    /// <param name="frames">How many frames to write.</param>
    public static byte[] Mp3(int frames = 8)
    {
        var bytes = new List<byte>(frames * 420);

        for (int frame = 0; frame < frames; frame++)
        {
            bytes.AddRange(SilentFrame());
        }

        return [.. bytes];
    }

    /// <summary>One 128 kbit/s mono silent frame at 44.1 kHz, with no Xing header.</summary>
    /// <remarks>
    /// The four header bytes are FF FB 90 C4: sync, MPEG-1, Layer III, no CRC; bitrate index 9 -
    /// 128 kbit/s - sample rate index 0 - 44100 - and no padding; mono, with the original bit set
    /// because this is a stream we built. Everything after the header is zero, which decodes to
    /// silence and is a frame a Layer III decoder accepts.
    /// </remarks>
    private static byte[] SilentFrame()
    {
        const int sampleRate = 44_100;
        const int bitrateKiloBits = 128;
        const uint header = 0xFFFB90C4;

        var frame = new byte[144 * (bitrateKiloBits * 1000) / sampleRate];

        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(0, 4), header);

        return frame;
    }
}
