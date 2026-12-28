using System.Globalization;
using System.Text;

namespace Kolvir;

/// <summary>
/// The Windows <c>HTML Format</c> (CF_HTML) envelope, shared by the clipboard and drag and drop so
/// both read and write the same fragment.
/// </summary>
internal static class HtmlClipboardFormat
{
    private const string HtmlHeader =
        "Version:0.9\r\n" +
        "StartHTML:{0:0000000000}\r\n" +
        "EndHTML:{1:0000000000}\r\n" +
        "StartFragment:{2:0000000000}\r\n" +
        "EndFragment:{3:0000000000}\r\n";

    private const string HtmlPrefix = "<html><body>\r\n<!--StartFragment-->";
    private const string HtmlSuffix = "<!--EndFragment-->\r\n</body></html>";

    /// <summary>Builds a CF_HTML payload: a header of byte offsets, then the fragment markers.</summary>
    internal static string Build(string html)
    {
        var prefixBytes = Encoding.UTF8.GetByteCount(HtmlPrefix);
        var htmlBytes = Encoding.UTF8.GetByteCount(html);
        var suffixBytes = Encoding.UTF8.GetByteCount(HtmlSuffix);
        var headerBytes = Encoding.UTF8.GetByteCount(string.Format(
            CultureInfo.InvariantCulture,
            HtmlHeader,
            0,
            0,
            0,
            0));

        var startHtml = headerBytes;
        var startFragment = startHtml + prefixBytes;
        var endFragment = startFragment + htmlBytes;
        var endHtml = endFragment + suffixBytes;

        var header = string.Format(
            CultureInfo.InvariantCulture,
            HtmlHeader,
            startHtml,
            endHtml,
            startFragment,
            endFragment);

        return string.Concat(header, HtmlPrefix, html, HtmlSuffix);
    }

    /// <summary>Extracts the fragment from a CF_HTML payload, falling back to the raw UTF-8 bytes.</summary>
    internal static string? ParseFragment(byte[] payload)
    {
        if (payload.Length == 0)
        {
            return null;
        }

        var start = FindHeaderOffset(payload, "StartFragment:");
        var end = FindHeaderOffset(payload, "EndFragment:");
        if (start >= 0 && end > start && end <= payload.Length)
        {
            return Encoding.UTF8.GetString(payload, start, end - start);
        }

        var startMarker = Encoding.ASCII.GetBytes("<!--StartFragment-->");
        var endMarker = Encoding.ASCII.GetBytes("<!--EndFragment-->");
        var markerStart = payload.AsSpan().IndexOf(startMarker);
        if (markerStart >= 0)
        {
            var fragmentStart = markerStart + startMarker.Length;
            var markerEnd = payload.AsSpan(fragmentStart).IndexOf(endMarker);
            var fragmentLength = markerEnd >= 0 ? markerEnd : payload.Length - fragmentStart;
            return Encoding.UTF8.GetString(payload, fragmentStart, fragmentLength);
        }

        var raw = Encoding.UTF8.GetString(payload).TrimEnd('\0');
        return raw.Length == 0 ? null : raw;
    }

    /// <summary>Extracts the fragment from a string payload, trimming the trailing zero terminator.</summary>
    internal static string? ParseFragment(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return null;
        }

        return ParseFragment(Encoding.UTF8.GetBytes(payload.TrimEnd('\0')));
    }

    /// <summary>Reads the <c>SourceURL</c> header field from a CF_HTML payload, when present.</summary>
    internal static string? SourceUrl(byte[] payload) => ReadHeaderValue(payload, "SourceURL:");

    private static string? ReadHeaderValue(byte[] payload, string field)
    {
        var fieldBytes = Encoding.ASCII.GetBytes(field);
        var limit = Math.Min(payload.Length, 1024);
        var found = payload.AsSpan(0, limit).IndexOf(fieldBytes);
        if (found < 0)
        {
            return null;
        }

        var position = found + fieldBytes.Length;
        while (position < limit && payload[position] is (byte)' ' or (byte)'\t')
        {
            position++;
        }

        var end = position;
        while (end < limit && payload[end] is not ((byte)'\r' or (byte)'\n'))
        {
            end++;
        }

        if (end <= position)
        {
            return null;
        }

        var value = Encoding.UTF8.GetString(payload, position, end - position).Trim();
        return value.Length == 0 ? null : value;
    }

    private static int FindHeaderOffset(byte[] payload, string field)
    {
        var fieldBytes = Encoding.ASCII.GetBytes(field);
        var limit = Math.Min(payload.Length, 1024);
        var found = payload.AsSpan(0, limit).IndexOf(fieldBytes);
        if (found < 0)
        {
            return -1;
        }

        var position = found + fieldBytes.Length;
        while (position < limit && payload[position] is (byte)' ' or (byte)'\t')
        {
            position++;
        }

        var value = 0;
        var digits = false;
        while (position < limit && payload[position] >= '0' && payload[position] <= '9')
        {
            digits = true;
            value = value * 10 + (payload[position] - '0');
            if (value < 0)
            {
                return -1;
            }

            position++;
        }

        return digits ? value : -1;
    }
}
