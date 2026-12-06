using System.Buffers.Binary;
using OggVorbisEncoder;
using Encoding = System.Text.Encoding;

namespace Kolvir.Feature.Audio.Ogg.Tests;

/// <summary>
/// Builds Ogg Vorbis streams with real audio in them, through the separate encoder package so that the
/// fixture is not the decoder marking its own work.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why an encoder and not a hand-built file.</b> A Vorbis stream carries no uncompressed path: the
/// samples live in entropy-coded residue bands behind a codebook set, so writing one by hand is
/// writing an encoder. The FLAC package's fixtures can be built byte by byte because FLAC has a
/// verbatim subframe; Vorbis has no such thing, so this file drives <c>OggVorbisEncoder</c> instead.
/// The two packages disagree about how a fixture is made, and that is a fact about the formats.
/// </para>
/// <para>
/// <b>The encoder is test-only.</b> It is referenced by this project and by nothing else: the package
/// itself depends on NVorbis alone, so an application never restores an encoder to play a file.
/// </para>
/// <para>
/// <b>Quality is not a detail.</b> At quality 0.2 this encoder's residue setup is degenerate and
/// NVorbis rejects the stream from <c>Residue0.Init</c> - the header says there are no residue
/// partitions to decode. Quality 0.6 produces a setup header NVorbis reads, so the fixtures use that,
/// and <see cref="MinimumWorkingQuality"/> records the finding.
/// </para>
/// </remarks>
internal static class Ogg
{
    /// <summary>The rate every fixture is encoded at.</summary>
    public const int SampleRate = 44_100;

    /// <summary>The lowest encoder quality whose output NVorbis accepts, learned by trying.</summary>
    public const float MinimumWorkingQuality = 0.6f;

    /// <summary>A sine at this frequency, used by the spectrum test.</summary>
    public const double ToneHz = 440;

    /// <summary>A tone, encoded, with the tags a caller can ask for.</summary>
    /// <param name="seconds">How long to encode.</param>
    /// <param name="channels">1 or 2.</param>
    /// <param name="tags">Comment keys and values to write, or none.</param>
    public static byte[] Tone(
        double seconds = 1.0,
        int channels = 1,
        IEnumerable<KeyValuePair<string, string>>? tags = null)
    {
        int rate = SampleRate;
        int frames = (int)(rate * seconds);

        var data = new float[channels][];

        for (int channel = 0; channel < channels; channel++)
        {
            data[channel] = new float[frames];

            for (int at = 0; at < frames; at++)
            {
                data[channel][at] = (float)(0.5 * Math.Sin(2 * Math.PI * ToneHz * at / rate));
            }
        }

        return Encode(data, rate, tags);
    }

    /// <summary>An Ogg page carrying a packet that is not Vorbis, for the wrong-codec test.</summary>
    /// <param name="codec">The packet's first bytes, such as "OpusHead".</param>
    public static byte[] ForeignOgg(byte[] codec)
    {
        var page = new List<byte>(codec.Length + 32);

        page.AddRange("OggS"u8.ToArray());
        page.Add(0);                       // stream structure version
        page.Add(2);                       // beginning of stream
        page.AddRange(new byte[8]);        // granule position
        page.AddRange(BitConverter.GetBytes(1));   // serial number, little endian
        page.AddRange(new byte[4]);        // page sequence number
        page.AddRange(new byte[4]);        // CRC, not checked by a reader that never gets this far
        page.Add(1);                       // one segment
        page.Add((byte)codec.Length);      // its lacing value
        page.AddRange(codec);

        return [.. page];
    }

    /// <summary>A PNG of one pixel, for the artwork test.</summary>
    public static byte[] TinyPng() =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82,
    ];

    /// <summary>
    /// A FLAC picture block holding <paramref name="image"/>, base64 encoded - which is what
    /// <c>METADATA_BLOCK_PICTURE</c> is defined as.
    /// </summary>
    public static string PictureTag(byte[] image, string mimeType = "image/png", string description = "cover")
    {
        var block = new List<byte>();

        void Int(int value)
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(bytes, value);
            block.AddRange(bytes);
        }

        Int(3);                    // picture type 3: the front cover
        Int(mimeType.Length);
        block.AddRange(Encoding.ASCII.GetBytes(mimeType));
        Int(description.Length);
        block.AddRange(Encoding.UTF8.GetBytes(description));
        Int(1);                    // width
        Int(1);                    // height
        Int(24);                   // colour depth
        Int(0);                    // colours used
        Int(image.Length);
        block.AddRange(image);

        return Convert.ToBase64String([.. block]);
    }

    /// <summary>Encodes interleaved float planes into an Ogg Vorbis stream.</summary>
    private static byte[] Encode(
        float[][] data,
        int rate,
        IEnumerable<KeyValuePair<string, string>>? tags)
    {
        int frames = data[0].Length;
        var info = VorbisInfo.InitVariableBitRate(data.Length, rate, MinimumWorkingQuality);

        var comments = new Comments();

        foreach (var tag in tags ?? [])
        {
            comments.AddTag(tag.Key, tag.Value);
        }

        var state = ProcessingState.Create(info);
        var ogg = new OggStream(1234);
        var output = new MemoryStream();
        var writer = new BinaryWriter(output);

        void Write(OggPage page)
        {
            writer.Write(page.Header);
            writer.Write(page.Body);
        }

        // The identification header owns the first page: a reader requires it alone, so the page is
        // forced before anything else is queued.
        ogg.PacketIn(HeaderPacketBuilder.BuildInfoPacket(info));

        while (ogg.PageOut(out var infoPage, force: true))
        {
            Write(infoPage);
        }

        ogg.PacketIn(HeaderPacketBuilder.BuildCommentsPacket(comments));
        ogg.PacketIn(HeaderPacketBuilder.BuildBooksPacket(info));

        while (ogg.PageOut(out var setupPage, force: true))
        {
            Write(setupPage);
        }

        int block = info.CodecSetup.BlockSizes[1];
        int offset = 0;

        while (offset < frames)
        {
            int count = Math.Min(block, frames - offset);

            // (data, length, read offset) - the order the encoder's own signature uses.
            state.WriteData(data, count, offset);
            offset += count;

            while (state.PacketOut(out var packet))
            {
                ogg.PacketIn(packet);
            }

            while (ogg.PageOut(out var page, force: false))
            {
                Write(page);
            }
        }

        state.WriteEndOfStream();

        while (state.PacketOut(out var last))
        {
            ogg.PacketIn(last);
        }

        while (ogg.PageOut(out var final, force: true))
        {
            Write(final);
        }

        writer.Flush();

        return output.ToArray();
    }
}
