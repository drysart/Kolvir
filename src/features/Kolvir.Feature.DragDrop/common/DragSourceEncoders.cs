using System.Buffers.Binary;
using System.Text;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// Shared encoders for outbound native formats. They are pure managed code so the byte layouts
/// can be tested on every platform.
/// </summary>
internal static class DragSourceEncoders
{
    private const int DropFilesHeaderSize = 20;

    /// <summary>UTF-16LE text with a terminating NUL, the shape CF_UNICODETEXT expects.</summary>
    internal static byte[] EncodeUtf16Z(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Encoding.Unicode.GetBytes(text + "\0");
    }

    /// <summary>UTF-8 text with a terminating NUL.</summary>
    internal static byte[] EncodeUtf8Z(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return [.. Encoding.UTF8.GetBytes(text), 0];
    }

    /// <summary>RFC 2483 text/uri-list encoding, one absolute URI per CRLF line.</summary>
    internal static byte[] EncodeUriList(IEnumerable<string> uris)
    {
        ArgumentNullException.ThrowIfNull(uris);
        var lines = uris.Where(uri => !string.IsNullOrWhiteSpace(uri)).ToArray();
        var text = lines.Length == 0 ? "" : string.Join("\r\n", lines) + "\r\n";
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>
    /// Builds the DROPFILES payload CF_HDROP carries: a 20-byte header followed by wide paths,
    /// each terminated by NUL and the list terminated by a second NUL.
    /// </summary>
    internal static byte[] EncodeDropFiles(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var list = paths.Where(path => !string.IsNullOrWhiteSpace(path)).ToArray();
        if (list.Length == 0)
        {
            return [];
        }

        var characters = 1;
        foreach (var path in list)
        {
            characters += path.Length + 1;
        }

        var bytes = new byte[DropFilesHeaderSize + characters * sizeof(char)];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), DropFilesHeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16, 4), 1);

        var offset = DropFilesHeaderSize;
        foreach (var path in list)
        {
            foreach (var character in path)
            {
                bytes[offset] = (byte)character;
                bytes[offset + 1] = (byte)(character >> 8);
                offset += 2;
            }

            offset += 2;
        }

        return bytes;
    }

    /// <summary>Builds the Windows CF_HTML envelope as UTF-8 bytes with a terminating NUL.</summary>
    internal static byte[] EncodeCfHtml(string fragment)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        return EncodeUtf8Z(HtmlClipboardFormat.Build(fragment));
    }

    /// <summary>Preferred-drop-effect DWORD from a canonical effect mask.</summary>
    internal static uint PreferredDropEffect(DragDropEffects effects)
    {
        uint value = 0;
        if ((effects & DragDropEffects.Copy) != 0)
        {
            value |= 1;
        }

        if ((effects & DragDropEffects.Move) != 0)
        {
            value |= 2;
        }

        if ((effects & DragDropEffects.Link) != 0)
        {
            value |= 4;
        }

        return value;
    }
}
