using System.Buffers.Binary;
using Kolvir.Feature.AnimatedGif;
using System.Text;

namespace Kolvir.Feature.Audio.Mp3.Tests;

/// <summary>
/// The tags an MPEG file carries: the fields of an <c>ID3v2</c> tag in each of its versions and
/// encodings, the picture inside it, the <c>ID3v1</c> fallback, and the promise that a damaged tag is a
/// tag with fewer fields rather than an exception.
/// </summary>
[TestClass]
public sealed class Id3TagsTests
{
    [TestMethod]
    public void ACorpusOfFramesIsReadFieldByField()
    {
        var tag = Tag(3,
            Text("TIT2", "A Title"),
            Text("TPE1", "An Artist"),
            Text("TALB", "An Album"),
            Text("TPE2", "An Album Artist"),
            Text("TRCK", "3/12"),
            Text("TPOS", "2"),
            Text("TYER", "1999"),
            Text("TCON", "(17)"),
            Text("TCOM", "A Composer"),
            Comment("A note"));

        var tags = Id3Tags.Read(tag);

        Assert.AreEqual("A Title", tags.Title);
        Assert.AreEqual("An Artist", tags.Artist);
        Assert.AreEqual("An Album", tags.Album);
        Assert.AreEqual("An Album Artist", tags.AlbumArtist);
        Assert.AreEqual(3, tags.TrackNumber, "the number before the slash");
        Assert.AreEqual(2, tags.DiscNumber);
        Assert.AreEqual(1999, tags.Year);
        Assert.AreEqual("Rock", tags.Genre, "a genre number is the v1 table's name");
        Assert.AreEqual("A Composer", tags.Composer);
        Assert.AreEqual("A note", tags.Comment);
        Assert.IsNull(tags.Artwork);
    }

    [TestMethod]
    public void AllFourTextEncodingsAreDecoded()
    {
        var tag = Tag(3,
            Encoding0("TIT2", "Café"),
            Encoding1("TPE1", "Über"),
            Encoding2("TALB", "Ñame"),
            Encoding3("TCOM", "日本語"));

        var tags = Id3Tags.Read(tag);

        Assert.AreEqual("Café", tags.Title, "ISO-8859-1");
        Assert.AreEqual("Über", tags.Artist, "UTF-16 with a little-endian byte-order mark");
        Assert.AreEqual("Ñame", tags.Album, "UTF-16BE without a mark");
        Assert.AreEqual("日本語", tags.Composer, "UTF-8");
    }

    [TestMethod]
    public void AV22TagUsesThreeCharacterIdsAndAThreeByteSize()
    {
        var tag = Tag(2,
            Frame("TT2", [0, .. Encoding.Latin1.GetBytes("Old Title")], sizeLength: 3),
            Frame("TP1", [0, .. Encoding.Latin1.GetBytes("Old Artist")], sizeLength: 3),
            Frame("TAL", [0, .. Encoding.Latin1.GetBytes("Old Album")], sizeLength: 3),
            Frame("PIC", [0, .. Encoding.ASCII.GetBytes("GIF"), 3, 0, 0, .. OnePixelGif()], sizeLength: 3));

        var tags = Id3Tags.Read(tag);

        Assert.AreEqual("Old Title", tags.Title);
        Assert.AreEqual("Old Artist", tags.Artist);
        Assert.AreEqual("Old Album", tags.Album);
        Assert.IsNotNull(tags.Artwork);
        Assert.AreEqual("image/gif", tags.Artwork.MimeType, "a three-character format is mapped to the type an image decoder wants");
    }

    [TestMethod]
    public void AV24TagUsesSyncsafeFrameSizes()
    {
        // A frame longer than 127 bytes is where the two size encodings disagree: 200 is 0x00 0x00
        // 0x01 0x48 read as a plain integer and 0x00 0x00 0x01 0x48 read as a syncsafe one, and only
        // the second is what a v2.4 writer meant.
        var payload = new string('x', 180);
        var tag = Tag(4, Frame("TIT2", [0, .. Encoding.Latin1.GetBytes(payload)], syncSafe: true));

        var tags = Id3Tags.Read(tag);

        Assert.AreEqual(payload, tags.Title);
    }

    [TestMethod]
    public void TheExtendedHeaderIsSteppedOver()
    {
        // v2.3 declares the length of what follows its four size bytes; v2.4 declares a length that
        // includes itself. Both sit between the tag header and the first frame.
        var v23 = Build(3, [Text("TIT2", "V23")], [0, 0, 0, 6, 0, 0, 0, 0, 0, 0], unsynchronised: false);
        var v24 = Build(4, [Text("TIT2", "V24")], [0, 0, 0, 6, 1, 0], unsynchronised: false);

        Assert.AreEqual("V23", Id3Tags.Read(v23).Title);
        Assert.AreEqual("V24", Id3Tags.Read(v24).Title);
    }

    [TestMethod]
    public void AnUnsynchronisedTagIsRestoredBeforeItIsRead()
    {
        // The tag says every 0xFF in it is followed by a stuffed 0x00, which is how a payload can never
        // hold a frame sync. The frame's declared size counts the escaped bytes, so a parser that
        // de-escaped the whole tag first would start the frame one byte early - which is the trap this
        // test is here for.
        var body = new List<byte> { 0, (byte)'a', 0xFF, 0x00 };

        var tag = Build(3, [Frame("TIT2", [.. body])], extendedHeader: null, unsynchronised: true);
        var tags = Id3Tags.Read(tag);

        Assert.AreEqual("aÿ", tags.Title);
    }

    [TestMethod]
    public void APictureIsReadWithAndWithoutADescription()
    {
        var described = Tag(3, Picture("A cover", OnePixelGif()));
        var undescribed = Tag(3, Picture(string.Empty, OnePixelGif()));

        var with = Id3Tags.Read(described).Artwork;
        var without = Id3Tags.Read(undescribed).Artwork;

        Assert.IsNotNull(with);
        Assert.IsNotNull(without);
        Assert.AreEqual("image/gif", with.MimeType);
        Assert.AreEqual(3, with.PictureType, "the front cover");
        Assert.IsTrue(with.Data.Span.SequenceEqual(OnePixelGif()), "the bytes are kept exactly as the file stores them");
        Assert.IsTrue(without.Data.Span.SequenceEqual(OnePixelGif()));
    }

    [TestMethod]
    public void ArtworkDecodesThroughTheImageFactory()
    {
        // The rule the plan states: the audio package keeps the bytes and gains no image dependency,
        // and the one sniffer the library already has turns them into something a control draws.
        var artwork = Id3Tags.Read(Tag(3, Picture("cover", OnePixelGif()))).Artwork;

        Assert.IsNotNull(artwork);

        var factory = new ImageDataFactory([GifImageFormatProvider.Shared]);
        using var image = factory.LoadFromBytes(artwork.Data.Span);

        Assert.AreEqual(1, image.NaturalSize.Width, "the artwork is a real image, decoded by the image package");
        Assert.AreEqual(1, image.NaturalSize.Height);
    }

    [TestMethod]
    public void AnId3v1TagIsTheFallbackForAFileWithNoV2Tag()
    {
        var tail = new byte[128];

        Encoding.ASCII.GetBytes("TAG").CopyTo(tail, 0);
        Write(tail, 3, "One Title", 30);
        Write(tail, 33, "One Artist", 30);
        Write(tail, 63, "One Album", 30);
        Write(tail, 93, "2001", 4);
        Write(tail, 97, "A comment that is longer than 28 characters, honestly", 28);
        tail[125] = 0;
        tail[126] = 7;
        tail[127] = 17;

        var tags = Id3Tags.ReadV1(tail);

        Assert.AreEqual("One Title", tags.Title);
        Assert.AreEqual("One Artist", tags.Artist);
        Assert.AreEqual("One Album", tags.Album);
        Assert.AreEqual(2001, tags.Year);
        Assert.AreEqual(7, tags.TrackNumber, "v1.1 keeps the track number in the comment's last byte");
        Assert.AreEqual("Rock", tags.Genre);
        Assert.IsTrue(tags.Comment!.Length <= 28);
    }

    [TestMethod]
    public void EveryTruncationOfEveryTagIsAParseAndNeverACrash()
    {
        // A tag is the easiest part of a file to cut short, and the parser's promise is that the only
        // outcomes are a tag - possibly with fewer fields - or an empty one. Every length, not a
        // sample of them, because the failure this is guarding against is the one that needs a
        // particular offset to happen.
        var tags = new[]
        {
            Tag(2, Frame("TT2", [0, .. Encoding.Latin1.GetBytes("v22")], sizeLength: 3), Frame("PIC", [0, .. Encoding.ASCII.GetBytes("GIF"), 3, 0, 0, .. OnePixelGif()], sizeLength: 3)),
            Tag(3, Text("TIT2", "v23"), Comment("a note"), Picture("cover", OnePixelGif())),
            Build(4, [Text("TIT2", "v24"), Frame("TIT2", [0, .. Encoding.Latin1.GetBytes("long")], syncSafe: true)], [0, 0, 0, 6, 1, 0], unsynchronised: false),
            Build(3, [Text("TIT2", "unsync")], extendedHeader: null, unsynchronised: true),
            Tag(4, Picture("cover", OnePixelGif())),
            new byte[] { 0x49, 0x44, 0x33 },
        };

        int parses = 0;

        foreach (var tag in tags)
        {
            for (int length = 0; length <= tag.Length; length++)
            {
                var truncated = tag.AsSpan(0, length);

                try
                {
                    _ = Id3Tags.Read(truncated);
                }
                catch (Exception ex)
                {
                    Assert.Fail($"a tag truncated to {length} of {tag.Length} bytes threw {ex.GetType().Name}: {ex.Message}");
                }

                parses++;
            }
        }

        Assert.AreEqual(tags.Sum(tag => tag.Length + 1), parses, "every length of every tag was tried");
    }

    /// <summary>One pixel of transparent GIF, which is a real image an image decoder accepts.</summary>
    private static byte[] OnePixelGif() =>
    [
        0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x01, 0x00, 0x01, 0x00, 0x80, 0x00, 0x00,
        0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0x21, 0xF9, 0x04, 0x01, 0x00, 0x00, 0x00,
        0x00, 0x2C, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x02, 0x02,
        0x44, 0x01, 0x00, 0x3B,
    ];

    /// <summary>An <c>ID3v2</c> tag around a set of frames.</summary>
    private static byte[] Tag(int major, params byte[][] frames) =>
        Build(major, frames, extendedHeader: null, unsynchronised: false);

    /// <summary>An <c>ID3v2</c> tag whose body is the given pieces, header and sizes included.</summary>
    private static byte[] Build(int major, byte[][] parts, byte[]? extendedHeader, bool unsynchronised)
    {
        var body = new List<byte>();

        if (extendedHeader is not null)
        {
            body.AddRange(extendedHeader);
        }

        foreach (var part in parts)
        {
            body.AddRange(part);
        }

        var tag = new byte[10 + body.Count];

        tag[0] = (byte)'I';
        tag[1] = (byte)'D';
        tag[2] = (byte)'3';
        tag[3] = (byte)major;
        tag[4] = 0;
        tag[5] = (byte)((unsynchronised ? 0x80 : 0) | (extendedHeader is not null ? 0x40 : 0));

        int size = body.Count;

        tag[6] = (byte)((size >> 21) & 0x7F);
        tag[7] = (byte)((size >> 14) & 0x7F);
        tag[8] = (byte)((size >> 7) & 0x7F);
        tag[9] = (byte)(size & 0x7F);

        body.CopyTo(tag, 10);

        return tag;
    }

    private static byte[] Text(string id, string value, int encode = 0) => encode switch
    {
        1 => Encoding1(id, value),
        2 => Encoding2(id, value),
        3 => Encoding3(id, value),
        _ => Encoding0(id, value),
    };

    private static byte[] Encoding0(string id, string value) =>
        Frame(id, [0, .. Encoding.Latin1.GetBytes(value)]);

    private static byte[] Encoding1(string id, string value) =>
        Frame(id, [1, 0xFF, 0xFE, .. Encoding.Unicode.GetBytes(value)]);

    private static byte[] Encoding2(string id, string value) =>
        Frame(id, [2, .. Encoding.BigEndianUnicode.GetBytes(value)]);

    private static byte[] Encoding3(string id, string value) =>
        Frame(id, [3, .. Encoding.UTF8.GetBytes(value)]);

    private static byte[] Comment(string text) =>
        Frame("COMM", [0, .. Encoding.ASCII.GetBytes("eng"), .. Encoding.Latin1.GetBytes("desc"), 0, .. Encoding.Latin1.GetBytes(text)]);

    private static byte[] Picture(string description, byte[] image) =>
        Frame(
            "APIC",
            [
                0,
                .. Encoding.ASCII.GetBytes("image/gif"),
                0,
                3,
                .. Encoding.Latin1.GetBytes(description),
                0,
                .. image,
            ]);

    /// <summary>One frame, in whichever size encoding the tag version uses.</summary>
    private static byte[] Frame(string id, byte[] body, int sizeLength = 4, bool syncSafe = false)
    {
        // A v2.2 frame header is an id and a three-byte size; later versions add two flag bytes, which
        // this builder leaves zero because no test needs them.
        int headerLength = id.Length + sizeLength + (sizeLength == 3 ? 0 : 2);
        var frame = new byte[headerLength + body.Length];

        Encoding.ASCII.GetBytes(id).CopyTo(frame, 0);

        if (sizeLength == 3)
        {
            frame[3] = (byte)(body.Length >> 16);
            frame[4] = (byte)(body.Length >> 8);
            frame[5] = (byte)body.Length;
        }
        else if (syncSafe)
        {
            frame[4] = (byte)((body.Length >> 21) & 0x7F);
            frame[5] = (byte)((body.Length >> 14) & 0x7F);
            frame[6] = (byte)((body.Length >> 7) & 0x7F);
            frame[7] = (byte)(body.Length & 0x7F);
        }
        else
        {
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4, 4), body.Length);
        }

        body.CopyTo(frame, headerLength);

        return frame;
    }

    private static void Write(byte[] target, int at, string value, int length)
    {
        var bytes = Encoding.ASCII.GetBytes(value);

        Array.Copy(bytes, 0, target, at, Math.Min(bytes.Length, length));
    }
}
