using System.Text;

namespace Kolvir.Feature.Audio.Mp3;

/// <summary>
/// The tags an MPEG file carries: the <c>ID3v2</c> frames in front of the audio, or the 128 bytes of
/// <c>ID3v1</c> at the end when there is no v2 tag.
/// </summary>
/// <remarks>
/// <para>
/// <b>A player's window is made of these frames.</b> A title, a line of artists, an album, a track
/// number and a square of artwork are five addresses in a tag, and reading them is the whole feature -
/// nothing here writes.
/// </para>
/// <para>
/// <b>Every length is treated as a claim by an untrusted writer.</b> A tag is the easiest part of a
/// file to corrupt and the first thing a broken encoder gets wrong, so nothing is indexed before it is
/// bounded: a frame that runs past the tag ends the parse with what has been read so far, a frame id
/// that means nothing is stepped over, and a text encoding byte that is not 0 to 3 skips the frame. The
/// only outcomes are a tag or an empty tag - never an exception from a length, and never an index
/// outside the buffer.
/// </para>
/// <para>
/// <b>Artwork is bytes.</b> The picture is kept exactly as the file stores it - the encoded JPEG or PNG -
/// because decoding it is the image package's job and this package has no business owning a second
/// sniffer.
/// </para>
/// </remarks>
internal static class Id3Tags
{
    /// <summary>The largest tag this will read, which is bigger than any tag a player should meet.</summary>
    public const int MaxTagBytes = 16 * 1024 * 1024;

    /// <summary>Where an <c>ID3v1</c> tag sits, at the very end of a file.</summary>
    public const int Id3v1Length = 128;


    /// <summary>The genre names an <c>ID3v1</c> byte stands for, which <c>TCON</c> also quotes by number.</summary>
    private static readonly string[] Genres =
    [
        "Blues", "Classic Rock", "Country", "Dance", "Disco", "Funk", "Grunge", "Hip-Hop",
        "Jazz", "Metal", "New Age", "Oldies", "Other", "Pop", "R&B", "Rap",
        "Reggae", "Rock", "Techno", "Industrial", "Alternative", "Ska", "Death Metal", "Pranks",
        "Soundtrack", "Euro-Techno", "Ambient", "Trip-Hop", "Vocal", "Jazz+Funk", "Fusion", "Trance",
        "Classical", "Instrumental", "Acid", "House", "Game", "Sound Clip", "Gospel", "Noise",
        "Alternative Rock", "Bass", "Soul", "Punk", "Space", "Meditative", "Instrumental Pop",
        "Instrumental Rock", "Ethnic", "Gothic", "Darkwave", "Techno-Industrial", "Electronic",
        "Pop-Folk", "Eurodance", "Dream", "Southern Rock", "Comedy", "Cult", "Gangsta", "Top 40",
        "Christian Rap", "Pop/Funk", "Jungle", "Native American", "Cabaret", "New Wave", "Psychedelic",
        "Rave", "Showtunes", "Trailer", "Lo-Fi", "Tribal", "Acid Punk", "Acid Jazz", "Polka",
        "Retro", "Musical", "Rock & Roll", "Hard Rock",
    ];

    /// <summary>Whether these bytes start an <c>ID3v2</c> tag.</summary>
    public static bool IsId3v2Header(ReadOnlySpan<byte> data) =>
        data.Length >= 3 && data[0] == (byte)'I' && data[1] == (byte)'D' && data[2] == (byte)'3';

    /// <summary>How many bytes the tag at the front of <paramref name="header"/> occupies, header included.</summary>
    /// <param name="header">At least ten bytes of the tag's header.</param>
    /// <returns>The length, or -1 when the header is not one or declares an impossible size.</returns>
    public static int DeclaredLength(ReadOnlySpan<byte> header)
    {
        if (header.Length < 10 || !IsId3v2Header(header) || header[3] is < 2 or > 4)
        {
            return -1;
        }

        int size = SyncSafe(header[6..10]);

        if (size < 0)
        {
            return -1;
        }

        int footer = header[3] == 4 && (header[5] & 0x10) != 0 ? 10 : 0;

        return 10 + size + footer;
    }

    /// <summary>Reads the tag a file starts with.</summary>
    /// <param name="tag">The bytes of the tag, header included; a shorter buffer is a truncated tag.</param>
    /// <returns>The fields the tag carried, empty when it carried none this parser understands.</returns>
    public static AudioTags Read(ReadOnlySpan<byte> tag)
    {
        if (tag.Length < 10 || !IsId3v2Header(tag))
        {
            return AudioTags.Empty;
        }

        int major = tag[3];

        if (major is < 2 or > 4)
        {
            return AudioTags.Empty;
        }

        int flags = tag[5];
        int declared = SyncSafe(tag[6..10]);

        if (declared < 0)
        {
            return AudioTags.Empty;
        }

        // A tag whose body is not all there is still a source of the fields that are: a truncated file
        // is a file a player should still show.
        int start = 10;
        int end = Math.Min(tag.Length, start + declared);

        if (end <= start)
        {
            return AudioTags.Empty;
        }

        ReadOnlySpan<byte> body = tag[start..end];

        // An unsynchronised tag escapes every 0xFF with a following 0x00, which is what keeps a frame
        // sync out of the payload. It is undone per frame rather than over the tag, because the frame
        // sizes describe the bytes *before* the escaping: undoing it first would start every later
        // frame one byte early.
        bool unsynchronised = (flags & 0x80) != 0;

        int at = ExtendedHeaderLength(body, major, (flags & 0x40) != 0);

        if (at < 0)
        {
            return AudioTags.Empty;
        }

        return ReadFrames(body[at..], major, unsynchronised);
    }

    /// <summary>Reads the 128 bytes of an <c>ID3v1</c> tag, which a file may carry instead.</summary>
    /// <param name="tag">The last 128 bytes of the file.</param>
    /// <returns>The fields, empty when these are not an <c>ID3v1</c> tag.</returns>
    public static AudioTags ReadV1(ReadOnlySpan<byte> tag)
    {
        if (tag.Length < Id3v1Length
            || tag[0] != (byte)'T'
            || tag[1] != (byte)'A'
            || tag[2] != (byte)'G')
        {
            return AudioTags.Empty;
        }

        string? title = V1Text(tag.Slice(3, 30));
        string? artist = V1Text(tag.Slice(33, 30));
        string? album = V1Text(tag.Slice(63, 30));

        // The year is four characters that are not always a number, and a year that is not one is not a
        // year: the field is nullable for exactly this.
        int? year = int.TryParse(V1Text(tag.Slice(93, 4)), out int parsed) ? parsed : null;

        // A v1.1 tag puts the track number in the last byte of the comment, which is why the comment is
        // 28 bytes when the byte before it is zero.
        int? track = tag[125] == 0 && tag[126] != 0 ? tag[126] : null;
        string? comment = V1Text(tag.Slice(97, track is null ? 30 : 28));
        string? genre = tag[127] < Genres.Length ? Genres[tag[127]] : null;

        return Build(title, artist, album, albumArtist: null, track, disc: null, year, genre, comment, composer: null, artwork: null);
    }

    private static AudioTags ReadFrames(ReadOnlySpan<byte> frames, int major, bool tagUnsynchronised)
    {
        string? title = null;
        string? artist = null;
        string? album = null;
        string? albumArtist = null;
        string? genre = null;
        string? comment = null;
        string? composer = null;
        int? track = null;
        int? disc = null;
        int? year = null;
        AudioArtwork? artwork = null;

        // v2.2 ids are three characters and carry no frame header beyond a three-byte size.
        int idLength = major == 2 ? 3 : 4;
        int headerLength = major == 2 ? 6 : 10;
        int at = 0;

        while (at + headerLength <= frames.Length)
        {
            string id = Encoding.ASCII.GetString(frames.Slice(at, idLength));

            if (id[0] == '\0')
            {
                // A zero id is the padding that fills the rest of the tag.
                break;
            }

            int size = major switch
            {
                2 => (frames[at + 3] << 16) | (frames[at + 4] << 8) | frames[at + 5],
                3 => BigEndian32(frames, at + 4),
                _ => SyncSafe(frames.Slice(at + 4, 4)),
            };

            if (size <= 0 || at + headerLength + size > frames.Length)
            {
                // A frame that is not all there ends the tag: everything after it is a claim about
                // bytes that are missing.
                break;
            }

            var body = frames.Slice(at + headerLength, size);
            bool unsynchronised = false;
            int next = at + headerLength + size;

            if (major >= 3)
            {
                int frameFlags = (frames[at + 8] << 8) | frames[at + 9];
                unsynchronised = (frameFlags & 0x02) != 0;
                bool hasLength = major == 4 && (frameFlags & 0x01) != 0;

                if (hasLength && body.Length > 4)
                {
                    body = body[4..];
                }

                if (unsynchronised && major == 4)
                {
                    body = Deunsynchronise(body);
                }
            }

            switch (id)
            {
                case "TIT2":
                case "TT2":
                    title ??= Text(body);
                    break;
                case "TPE1":
                case "TP1":
                    artist ??= Text(body);
                    break;
                case "TALB":
                case "TAL":
                    album ??= Text(body);
                    break;
                case "TPE2":
                case "TP2":
                    albumArtist ??= Text(body);
                    break;
                case "TRCK":
                case "TRK":
                    track ??= Number(Text(body));
                    break;
                case "TPOS":
                case "TPA":
                    disc ??= Number(Text(body));
                    break;
                case "TYER":
                case "TYE":
                    year ??= Number(Text(body));
                    break;
                case "TDRC":
                    // v2.4 replaced TYER with a timestamp, and the year is its first four characters.
                    year ??= Number(Text(body) is { Length: >= 4 } text ? text[..4] : Text(body));
                    break;
                case "TCON":
                case "TCO":
                    genre ??= GenreName(Text(body));
                    break;
                case "TCOM":
                case "TCM":
                    composer ??= Text(body);
                    break;
                case "COMM":
                case "COM":
                    comment ??= CommentText(body);
                    break;
                case "APIC":
                    artwork ??= Picture(body, v22: false);
                    break;
                case "PIC":
                    artwork ??= Picture(body, v22: true);
                    break;
            }

            at = next;
        }

        return Build(title, artist, album, albumArtist, track, disc, year, genre, comment, composer, artwork);
    }

    /// <summary>How many bytes the extended header takes, which sits before the first frame.</summary>
    private static int ExtendedHeaderLength(ReadOnlySpan<byte> body, int major, bool present)
    {
        if (!present)
        {
            return 0;
        }

        if (major == 2)
        {
            // v2.2 has no extended header, so a flag that says it does is a broken header.
            return -1;
        }

        if (body.Length < 4)
        {
            return -1;
        }

        // v2.3 declares the size of what follows it; v2.4 declares the size including itself.
        int size = major == 3 ? BigEndian32(body, 0) : SyncSafe(body[..4]);

        if (size < 0)
        {
            return -1;
        }

        int total = major == 3 ? 4 + size : size;

        return total <= body.Length ? total : -1;
    }

    /// <summary>Reads a text frame, whose first byte says how the rest is encoded.</summary>
    private static string? Text(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 2)
        {
            return null;
        }

        string? text = Decode(frame[0], frame[1..]);

        return string.IsNullOrEmpty(text) ? null : text;
    }

    /// <summary>Reads a comment frame, which has a three-byte language before its text.</summary>
    private static string? CommentText(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 5)
        {
            return null;
        }

        // The description comes first and the text follows it, both in the frame's encoding.
        var rest = frame[4..];
        int skip = Termination(rest, frame[0]);

        if (skip < 0 || skip >= rest.Length)
        {
            return null;
        }

        string? text = Decode(frame[0], rest[(skip + 1)..]);

        return string.IsNullOrEmpty(text) ? null : text;
    }

    /// <summary>Reads a picture frame: a MIME type, a type byte, a description and the encoded image.</summary>
    private static AudioArtwork? Picture(ReadOnlySpan<byte> frame, bool v22)
    {
        if (frame.Length < 6)
        {
            return null;
        }

        int encoding = frame[0];
        int at = 1;
        string mime;

        if (v22)
        {
            // v2.2 stores a three-character format instead of a MIME type, and "PNG" is not
            // "image/png": the mapping is what makes the artwork usable by an image decoder.
            string format = Encoding.ASCII.GetString(frame.Slice(at, 3)).TrimEnd('\0');

            at += 3;
            mime = MimeFor(format);
        }
        else
        {
            int end = frame[at..].IndexOf((byte)0);

            if (end < 0)
            {
                return null;
            }

            mime = Encoding.ASCII.GetString(frame.Slice(at, end));

            at += end + 1;
        }

        if (at >= frame.Length)
        {
            return null;
        }

        int pictureType = frame[at];
        at++;

        int description = Termination(frame[at..], encoding);

        if (description < 0)
        {
            return null;
        }

        at += description + 1;

        if (at >= frame.Length)
        {
            return null;
        }

        var data = frame[at..];

        return data.Length == 0
            ? null
            : new AudioArtwork(
                string.IsNullOrWhiteSpace(mime) ? GuessMime(data) : mime,
                data.ToArray(),
                pictureType);
    }

    private static string MimeFor(string format) => format.ToUpperInvariant() switch
    {
        "PNG" => "image/png",
        "JPG" or "JPEG" => "image/jpeg",
        "GIF" => "image/gif",
        "BMP" => "image/bmp",
        _ => GuessMime(default),
    };

    /// <summary>Names the image an artwork payload is, from its own first bytes.</summary>
    private static string GuessMime(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 4 && data[0] == 0x89 && data[1] == (byte)'P' && data[2] == (byte)'N')
        {
            return "image/png";
        }

        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return "image/jpeg";
        }

        if (data.Length >= 3 && data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F')
        {
            return "image/gif";
        }

        return "application/octet-stream";
    }

    /// <summary>Decodes text in one of the four encodings a tag may declare.</summary>
    private static string? Decode(int encoding, ReadOnlySpan<byte> data)
    {
        int end = Termination(data, encoding);

        if (end < 0)
        {
            end = data.Length;
        }

        data = data[..end];

        if (data.Length == 0)
        {
            return null;
        }

        try
        {
            return encoding switch
            {
                0 => Latin1(data),
                1 => Utf16(data, littleEndian: null),
                2 => Utf16(data, littleEndian: false),
                3 => Encoding.UTF8.GetString(data),
                _ => null,
            };
        }
        catch (ArgumentException)
        {
            // A byte string that is not valid in its declared encoding is a bad tag, not a crash.
            return null;
        }
    }

    /// <summary>Where the string ends, in bytes, or -1 when the frame holds no terminator.</summary>
    private static int Termination(ReadOnlySpan<byte> data, int encoding)
    {
        if (encoding is 1 or 2)
        {
            for (int at = 0; at + 1 < data.Length; at += 2)
            {
                if (data[at] == 0 && data[at + 1] == 0)
                {
                    return at;
                }
            }

            return data.Length;
        }

        int end = data.IndexOf((byte)0);

        return end < 0 ? data.Length : end;
    }

    private static string Latin1(ReadOnlySpan<byte> data)
    {
        var chars = new char[data.Length];

        for (int at = 0; at < data.Length; at++)
        {
            chars[at] = (char)data[at];
        }

        return new string(chars);
    }

    /// <summary>Decodes UTF-16, honouring a byte-order mark or the declared order.</summary>
    private static string? Utf16(ReadOnlySpan<byte> data, bool? littleEndian)
    {
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(data[2..]);
        }

        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
        {
            return Encoding.BigEndianUnicode.GetString(data[2..]);
        }

        // No mark: the encoding byte decided, and encoding 1 without a mark is big-endian by the
        // specification's default for a tag written by an ambiguous tool.
        return littleEndian switch
        {
            true => Encoding.Unicode.GetString(data),
            false => Encoding.BigEndianUnicode.GetString(data),
            _ => Encoding.BigEndianUnicode.GetString(data),
        };
    }

    /// <summary>Reverses a tag's unsynchronisation, which escapes 0xFF so a frame can never look like a sync.</summary>
    private static byte[] Deunsynchronise(ReadOnlySpan<byte> data)
    {
        var clean = new byte[data.Length];
        int written = 0;

        for (int at = 0; at < data.Length; at++)
        {
            clean[written++] = data[at];

            if (data[at] == 0xFF && at + 1 < data.Length && data[at + 1] == 0x00)
            {
                at++;
            }
        }

        return clean[..written];
    }

    /// <summary>Reads a genre, which is a name, or a number in a v1 table, wrapped in parentheses or not.</summary>
    private static string? GenreName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        string value = text.Trim();

        // "(17)" and "17" both mean the seventeenth genre of the v1 table, and a refinement such as
        // "(17)Rock" carries its own name after the number.
        if (value.StartsWith('(') && value.IndexOf(')') is int close and > 1)
        {
            string inner = value[1..close];
            string rest = value[(close + 1)..].Trim();

            if (rest.Length > 0)
            {
                return rest;
            }

            value = inner;
        }

        return int.TryParse(value, out int index) && index >= 0 && index < Genres.Length
            ? Genres[index]
            : value;
    }

    /// <summary>The leading number of a "3/12"-shaped field.</summary>
    private static int? Number(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        int slash = text.IndexOf('/');
        string value = (slash < 0 ? text : text[..slash]).Trim();

        return int.TryParse(value, out int number) && number > 0 ? number : null;
    }

    private static string? V1Text(ReadOnlySpan<byte> data)
    {
        int end = data.IndexOf((byte)0);

        if (end >= 0)
        {
            data = data[..end];
        }

        // The trailing spaces are padding rather than part of the name.
        string text = Latin1(data).TrimEnd(' ', '\0').Trim();

        return text.Length == 0 ? null : text;
    }

    private static int SyncSafe(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4
            || (data[0] & 0x80) != 0
            || (data[1] & 0x80) != 0
            || (data[2] & 0x80) != 0
            || (data[3] & 0x80) != 0)
        {
            return -1;
        }

        return (data[0] << 21) | (data[1] << 14) | (data[2] << 7) | data[3];
    }

    private static int BigEndian32(ReadOnlySpan<byte> data, int at) =>
        (data[at] << 24) | (data[at + 1] << 16) | (data[at + 2] << 8) | data[at + 3];

    private static AudioTags Build(
        string? title,
        string? artist,
        string? album,
        string? albumArtist,
        int? track,
        int? disc,
        int? year,
        string? genre,
        string? comment,
        string? composer,
        AudioArtwork? artwork)
    {
        if (title is null && artist is null && album is null && albumArtist is null && track is null
            && disc is null && year is null && genre is null && comment is null && composer is null
            && artwork is null)
        {
            return AudioTags.Empty;
        }

        return new AudioTags
        {
            Title = title,
            Artist = artist,
            Album = album,
            AlbumArtist = albumArtist,
            TrackNumber = track,
            DiscNumber = disc,
            Year = year,
            Genre = genre,
            Comment = comment,
            Composer = composer,
            Artwork = artwork,
        };
    }
}
