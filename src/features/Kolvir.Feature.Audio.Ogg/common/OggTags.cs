using System.Buffers.Binary;
using System.Globalization;
using NVorbis.Contracts;

namespace Kolvir.Feature.Audio.Ogg;

/// <summary>
/// Maps a Vorbis comment block onto <see cref="AudioTags"/>, including the cover art convention the
/// format borrowed from FLAC.
/// </summary>
/// <remarks>
/// <para>
/// <b>Vorbis comments are a bag of key/value pairs, not a schema</b>, so every read here is a lookup
/// that may find nothing and a parse that may fail: a file whose <c>TRACKNUMBER</c> is "4 of 12" has a
/// track number of 4 and no disc number, and one whose <c>DATE</c> is "1997-03-04" has a year of 1997.
/// A field that will not parse becomes null rather than an exception, because a badly written
/// comment does not make the audio unreadable.
/// </para>
/// <para>
/// <b>Artwork arrives two ways.</b> The current convention is <c>METADATA_BLOCK_PICTURE</c>: a base64
/// FLAC picture block, which is why the parser below reads a FLAC structure in the Ogg package. The
/// older one is <c>COVERART</c> with a separate <c>COVERARTMIME</c>. Both are tried, newest first, and
/// a picture whose base64 will not decode is dropped rather than failing the load.
/// </para>
/// </remarks>
internal static class OggTags
{
    /// <summary>The tags a comment block holds, or <see cref="AudioTags.Empty"/> when it holds none.</summary>
    /// <param name="tags">The decoder's comment block.</param>
    public static AudioTags From(ITagData tags)
    {
        ArgumentNullException.ThrowIfNull(tags);

        var all = tags.All;

        if (all.Count == 0)
        {
            return AudioTags.Empty;
        }

        return new AudioTags
        {
            Title = First(all, "TITLE"),
            Artist = First(all, "ARTIST"),
            Album = First(all, "ALBUM"),
            AlbumArtist = First(all, "ALBUMARTIST"),
            TrackNumber = Number(First(all, "TRACKNUMBER")),
            DiscNumber = Number(First(all, "DISCNUMBER")),
            Year = Year(First(all, "DATE")),
            Genre = First(all, "GENRE"),
            Comment = First(all, "COMMENT") ?? First(all, "DESCRIPTION"),
            Composer = First(all, "COMPOSER"),
            Artwork = Picture(all),
        };
    }

    /// <summary>The first value of a key, or null.</summary>
    private static string? First(IReadOnlyDictionary<string, IReadOnlyList<string>> all, string key) =>
        all.TryGetValue(key, out var values) && values.Count > 0 && !string.IsNullOrWhiteSpace(values[0])
            ? values[0]
            : null;

    /// <summary>A count from a field that may be "4" or "4/12", or null.</summary>
    private static int? Number(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        int slash = text.IndexOf('/');

        if (slash >= 0)
        {
            text = text[..slash];
        }

        return int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value > 0
            ? value
            : null;
    }

    /// <summary>A year from a date that may be "1997" or "1997-03-04", or null.</summary>
    private static int? Year(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        ReadOnlySpan<char> span = text.AsSpan().Trim();

        if (span.Length < 4 || !int.TryParse(span[..4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int year))
        {
            return null;
        }

        return year is > 0 and < 10_000 ? year : null;
    }

    /// <summary>The cover art, from either convention, or null.</summary>
    private static AudioArtwork? Picture(IReadOnlyDictionary<string, IReadOnlyList<string>> all)
    {
        // The current convention: a base64 FLAC picture block, which carries its own MIME type.
        if (First(all, "METADATA_BLOCK_PICTURE") is { } block && Decode(block) is { } picture && ReadPictureBlock(picture) is { } artwork)
        {
            return artwork;
        }

        // The older one: the image bytes and its type in two keys.
        if (First(all, "COVERART") is { } cover && Decode(cover) is { } bytes && bytes.Length > 0)
        {
            return new AudioArtwork(First(all, "COVERARTMIME") ?? GuessMimeType(bytes), bytes);
        }

        return null;
    }

    /// <summary>Decodes base64, or null when the comment holds something that is not base64.</summary>
    /// <remarks>
    /// <b>The padding is restored rather than required.</b> A tagger may write a picture as unpadded
    /// base64 - the encoder used by this package's fixtures drops the trailing <c>=</c> - and a
    /// comment that is one character short is still a comment that says exactly which bytes it means.
    /// The missing padding is a fact about its length, not lost information.
    /// </remarks>
    private static byte[]? Decode(string text)
    {
        int remainder = text.Length % 4;

        if (remainder != 0)
        {
            switch (remainder)
            {
                case 2:
                    text += "==";
                    break;

                case 3:
                    text += "=";
                    break;

                default:
                    // One character over a group boundary is not base64 at all: nothing to restore.
                    return null;
            }
        }

        var buffer = new byte[text.Length];

        return Convert.TryFromBase64String(text, buffer, out int written) && written > 0
            ? buffer.AsSpan(0, written).ToArray()
            : null;
    }

    /// <summary>
    /// Reads a FLAC picture block - the structure <c>METADATA_BLOCK_PICTURE</c> is defined as - and
    /// returns the image inside it.
    /// </summary>
    private static AudioArtwork? ReadPictureBlock(byte[] block)
    {
        if (block.Length < 8)
        {
            return null;
        }

        int at = 0;
        int pictureType = BinaryPrimitives.ReadInt32BigEndian(block.AsSpan(at));
        at += 4;

        int mimeLength = BinaryPrimitives.ReadInt32BigEndian(block.AsSpan(at));
        at += 4;

        if (mimeLength < 0 || at + mimeLength > block.Length)
        {
            return null;
        }

        string mimeType = System.Text.Encoding.ASCII.GetString(block, at, mimeLength);
        at += mimeLength;

        if (at + 4 > block.Length)
        {
            return null;
        }

        int descriptionLength = BinaryPrimitives.ReadInt32BigEndian(block.AsSpan(at));
        at += 4;

        if (descriptionLength < 0 || at + descriptionLength > block.Length)
        {
            return null;
        }

        // The description is skipped rather than mapped: AudioTags has no field for it, and inventing
        // one to hold a second title would say the wrong thing about what a tag is.
        at += descriptionLength;

        // Width, height, depth and colour count: the decoder reports these and nothing here needs
        // them, so they are stepped over.
        if (at + 20 > block.Length)
        {
            return null;
        }

        at += 16;
        int dataLength = BinaryPrimitives.ReadInt32BigEndian(block.AsSpan(at));
        at += 4;

        if (dataLength <= 0 || at + dataLength > block.Length)
        {
            return null;
        }

        return new AudioArtwork(
            string.IsNullOrEmpty(mimeType) ? GuessMimeType(block.AsSpan(at, dataLength)) : mimeType,
            block.AsMemory(at, dataLength),
            pictureType);
    }

    /// <summary>A MIME type from a file's first bytes, for the cases that do not say.</summary>
    private static string GuessMimeType(ReadOnlySpan<byte> bytes) =>
        bytes switch
        {
            [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => "image/png",
            [0xFF, 0xD8, ..] => "image/jpeg",
            [(byte)'G', (byte)'I', (byte)'F', (byte)'8', ..] => "image/gif",
            [(byte)'R', (byte)'I', (byte)'F', (byte)'F', .., (byte)'W', (byte)'E', (byte)'B', (byte)'P'] => "image/webp",
            _ => "application/octet-stream",
        };
}
