using System.Text;
using SkiaSharp;

namespace Kolvir;

/// <summary>
/// The canonical identifiers a <see cref="ClipboardContent"/> uses for the data formats every
/// platform shares. The names are MIME types where one exists, so a custom format read from or
/// written to a Linux or macOS clipboard already has the right spelling.
/// </summary>
public static class ClipboardFormats
{
    /// <summary>Plain Unicode text, carried by every platform's native text format.</summary>
    public const string Text = "text/plain";

    /// <summary>An HTML fragment, without the Windows CF_HTML envelope.</summary>
    public const string Html = "text/html";

    /// <summary>Rich Text Format bytes.</summary>
    public const string Rtf = "text/rtf";

    /// <summary>An image encoded as PNG. Other native image formats are converted to PNG on read.</summary>
    public const string ImagePng = "image/png";

    /// <summary>
    /// A list of file paths, serialized as an RFC 2483 <c>text/uri-list</c> of <c>file:</c> URIs.
    /// Windows and macOS expose their native file-list formats under this same name.
    /// </summary>
    public const string FileList = "text/uri-list";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    /// <summary>
    /// Maps the native aliases of a standard format - a pasteboard UTI, a Windows format name, a
    /// MIME type with a charset parameter - to the canonical identifier in this class. Any other
    /// name is returned trimmed, with MIME types lower-cased and non-MIME names left as given.
    /// </summary>
    /// <param name="format">The format identifier to normalize.</param>
    /// <returns>The canonical identifier.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="format"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="format"/> is empty or white space.</exception>
    public static string Normalize(string format)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(format);

        var trimmed = format.Trim();
        var parameters = trimmed.IndexOf(';');
        if (parameters >= 0)
        {
            trimmed = trimmed[..parameters].Trim();
        }

        var lower = trimmed.ToLowerInvariant();
        return lower switch
        {
            "text" or Text or "utf8_string" or "string"
                or "public.utf8-plain-text" or "public.plain-text" or "public.utf16-plain-text"
                or "nsstringpboardtype" or "com.apple.traditional-mac-plain-text" => Text,
            "html" or Html or "public.html" or "apple html pasteboard type"
                or "nshtmlpboardtype" => Html,
            "rtf" or Rtf or "application/rtf" or "public.rtf" or "rich text format"
                or "nsrtfpboardtype" => Rtf,
            "png" or ImagePng or "public.png" => ImagePng,
            "files" or "file-list" or "filelist" or FileList or "public.file-url"
                or "nsfilenamespboardtype" or "x-special/gnome-copied-files" => FileList,
            _ => lower.Contains('/') ? lower : trimmed,
        };
    }

    internal static Encoding TextEncoding => Utf8;
}

/// <summary>
/// An immutable snapshot of clipboard data, or the set of formats to place on the clipboard.
/// </summary>
/// <remarks>
/// <para>
/// Every format is stored as bytes. Plain text, HTML and RTF are UTF-8, images are PNG, and the
/// file list is an RFC 2483 <c>text/uri-list</c> of <c>file:</c> URIs. The typed accessors
/// (<see cref="GetText"/>, <see cref="GetHtml"/>, <see cref="GetImage"/>, <see cref="GetFiles"/>)
/// give the convenient view, while <see cref="GetData"/>, <see cref="GetString"/> and
/// <see cref="WithData"/> expose raw application-specific formats as well.
/// </para>
/// <para>
/// The object is immutable: every <c>With*</c> method returns a new content, and the byte arrays
/// returned by the getters are copies. A backend can therefore read a content value from the UI
/// thread without worrying that another caller - or the platform - will mutate it underneath it.
/// </para>
/// </remarks>
public sealed class ClipboardContent
{
    private readonly Dictionary<string, byte[]> _data;

    /// <summary>An empty clipboard content, carrying no formats.</summary>
    public static ClipboardContent Empty { get; } = new(new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase));

    private ClipboardContent(Dictionary<string, byte[]> data) => _data = data;

    /// <summary>True when no format is present.</summary>
    public bool IsEmpty => _data.Count == 0;

    /// <summary>
    /// The canonical identifiers of every format in this content, in the order they were added.
    /// </summary>
    public IReadOnlyList<string> Formats => [.. _data.Keys];

    /// <summary>Creates content holding plain text, or empty content when <paramref name="text"/> is null or empty.</summary>
    /// <param name="text">The text to place on the clipboard.</param>
    /// <returns>The new content.</returns>
    public static ClipboardContent FromText(string? text) => Empty.WithText(text);

    /// <summary>
    /// Creates content holding plain text and, when non-empty, an HTML flavour of it. This is the
    /// shape controls such as <see cref="UiHost"/> copy a rich selection with.
    /// </summary>
    /// <param name="text">The plain-text fallback, or null for HTML only.</param>
    /// <param name="html">The HTML fragment, or null for text only.</param>
    /// <returns>The new content.</returns>
    public static ClipboardContent FromHtml(string? text, string? html) => Empty.WithText(text).WithHtml(html);

    /// <summary>Creates content holding an RTF document and optional plain-text fallback.</summary>
    /// <param name="text">The plain-text fallback, or null for RTF only.</param>
    /// <param name="rtf">The RTF document, or null for text only.</param>
    /// <returns>The new content.</returns>
    public static ClipboardContent FromRtf(string? text, string? rtf) => Empty.WithText(text).WithRtf(rtf);

    /// <summary>Creates content holding a PNG image.</summary>
    /// <param name="png">The PNG bytes. Null or empty produces empty content.</param>
    /// <returns>The new content.</returns>
    public static ClipboardContent FromImagePng(byte[]? png) => Empty.WithImagePng(png);

    /// <summary>Creates content holding <paramref name="bitmap"/> encoded as PNG.</summary>
    /// <param name="bitmap">The bitmap to encode. Null produces empty content.</param>
    /// <returns>The new content.</returns>
    public static ClipboardContent FromImage(SKBitmap? bitmap) => Empty.WithImage(bitmap);

    /// <summary>Creates content holding a file list and its <c>text/uri-list</c> representation.</summary>
    /// <param name="paths">The absolute file paths. Null or empty produces empty content.</param>
    /// <returns>The new content.</returns>
    public static ClipboardContent FromFiles(IEnumerable<string>? paths) => Empty.WithFiles(paths);

    /// <summary>Whether <paramref name="format"/> is present, using the aliases <see cref="ClipboardFormats.Normalize"/> understands.</summary>
    /// <param name="format">The format identifier to check.</param>
    /// <returns>True when the content carries that format.</returns>
    public bool Contains(string format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return false;
        }

        return _data.ContainsKey(ClipboardFormats.Normalize(format));
    }

    /// <summary>Returns a copy of the bytes stored for <paramref name="format"/>, or null when absent.</summary>
    /// <param name="format">The format identifier to read.</param>
    /// <returns>The stored bytes, or null when the format is not present.</returns>
    public byte[]? GetData(string format)
    {
        if (!TryGetData(format, out var data))
        {
            return null;
        }

        return [.. data];
    }

    /// <summary>Returns the stored bytes as UTF-8 text, or null when the format is absent.</summary>
    /// <param name="format">The format identifier to read.</param>
    /// <returns>The decoded string, or null when the format is not present.</returns>
    public string? GetString(string format)
    {
        if (!TryGetData(format, out var data))
        {
            return null;
        }

        return ClipboardFormats.TextEncoding.GetString(data);
    }

    /// <summary>Returns the plain text, or null when the clipboard holds none.</summary>
    /// <returns>The text held under <see cref="ClipboardFormats.Text"/>.</returns>
    public string? GetText() => GetString(ClipboardFormats.Text);

    /// <summary>Returns the HTML fragment, or null when none is present.</summary>
    /// <returns>The HTML held under <see cref="ClipboardFormats.Html"/>.</returns>
    public string? GetHtml() => GetString(ClipboardFormats.Html);

    /// <summary>Returns the RTF document, or null when none is present.</summary>
    /// <returns>The RTF held under <see cref="ClipboardFormats.Rtf"/>.</returns>
    public string? GetRtf() => GetString(ClipboardFormats.Rtf);

    /// <summary>Returns a copy of the PNG image bytes, or null when no image is present.</summary>
    /// <returns>The PNG bytes held under <see cref="ClipboardFormats.ImagePng"/>.</returns>
    public byte[]? GetImagePng() => GetData(ClipboardFormats.ImagePng);

    /// <summary>
    /// Decodes the PNG image into a bitmap. The caller owns the returned bitmap and must dispose it.
    /// </summary>
    /// <returns>The decoded bitmap, or null when the content carries no valid PNG image.</returns>
    public SKBitmap? GetImage()
    {
        var png = GetImagePng();
        if (png is null)
        {
            return null;
        }

        try
        {
            return SKBitmap.Decode(png);
        }
        catch (Exception)
        {
            // Clipboard data comes from other applications; invalid image bytes must not crash.
            return null;
        }
    }

    /// <summary>
    /// Returns the file paths in the file-list format, or null when the clipboard holds no file
    /// list. The list may be empty when the format is present but contains no local file URI.
    /// </summary>
    /// <returns>The local file paths carried by <see cref="ClipboardFormats.FileList"/>.</returns>
    public IReadOnlyList<string>? GetFiles()
    {
        if (!TryGetData(ClipboardFormats.FileList, out var data))
        {
            return null;
        }

        return ClipboardFileList.Parse(data);
    }

    /// <summary>Returns new content with the plain-text format set to <paramref name="text"/>, or removed when null or empty.</summary>
    /// <param name="text">The text to store.</param>
    /// <returns>The new content.</returns>
    public ClipboardContent WithText(string? text) => SetTextFormat(ClipboardFormats.Text, text);

    /// <summary>Returns new content with the HTML format set to <paramref name="html"/>, or removed when null or empty.</summary>
    /// <param name="html">The HTML fragment to store.</param>
    /// <returns>The new content.</returns>
    public ClipboardContent WithHtml(string? html) => SetTextFormat(ClipboardFormats.Html, html);

    /// <summary>Returns new content with the RTF format set to <paramref name="rtf"/>, or removed when null or empty.</summary>
    /// <param name="rtf">The RTF document to store.</param>
    /// <returns>The new content.</returns>
    public ClipboardContent WithRtf(string? rtf) => SetTextFormat(ClipboardFormats.Rtf, rtf);

    /// <summary>Returns new content with the PNG image format set to a copy of <paramref name="png"/>, or removed when null or empty.</summary>
    /// <param name="png">The PNG bytes to store.</param>
    /// <returns>The new content.</returns>
    public ClipboardContent WithImagePng(byte[]? png) =>
        png is null || png.Length == 0
            ? Without(ClipboardFormats.ImagePng)
            : Replace(ClipboardFormats.ImagePng, [.. png]);

    /// <summary>Returns new content with <paramref name="bitmap"/> encoded as PNG, or the image format removed when null.</summary>
    /// <param name="bitmap">The bitmap to encode; null removes the image.</param>
    /// <returns>The new content.</returns>
    public ClipboardContent WithImage(SKBitmap? bitmap)
    {
        if (bitmap is null)
        {
            return Without(ClipboardFormats.ImagePng);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        var png = data?.ToArray() ?? [];
        return png.Length == 0 ? Without(ClipboardFormats.ImagePng) : Replace(ClipboardFormats.ImagePng, png);
    }

    /// <summary>
    /// Returns new content with the file-list format rebuilt from <paramref name="paths"/>, or
    /// removed when the sequence is null or empty. Every path is made absolute and written as a
    /// <c>file:</c> URI.
    /// </summary>
    /// <param name="paths">The file paths to store.</param>
    /// <returns>The new content.</returns>
    public ClipboardContent WithFiles(IEnumerable<string>? paths)
    {
        if (paths is null)
        {
            return Without(ClipboardFormats.FileList);
        }

        var encoded = ClipboardFileList.Encode(paths);
        return encoded.Length == 0 ? Without(ClipboardFormats.FileList) : Replace(ClipboardFormats.FileList, encoded);
    }

    /// <summary>
    /// Returns new content with a copy of <paramref name="data"/> stored under <paramref name="format"/>.
    /// Empty data is stored as a present, zero-length format.
    /// </summary>
    /// <param name="format">The format identifier, normalized by <see cref="ClipboardFormats.Normalize"/>.</param>
    /// <param name="data">The bytes to store.</param>
    /// <returns>The new content.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="format"/> or <paramref name="data"/> is null.</exception>
    public ClipboardContent WithData(string format, byte[] data)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        ArgumentNullException.ThrowIfNull(data);

        return Replace(ClipboardFormats.Normalize(format), [.. data]);
    }

    /// <summary>Returns new content without <paramref name="format"/>.</summary>
    /// <param name="format">The format identifier to remove, normalized by <see cref="ClipboardFormats.Normalize"/>.</param>
    /// <returns>The new content, which is this instance when the format was not present.</returns>
    public ClipboardContent Without(string format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return this;
        }

        var normalized = ClipboardFormats.Normalize(format);
        if (!_data.ContainsKey(normalized))
        {
            return this;
        }

        var copy = new Dictionary<string, byte[]>(_data, StringComparer.OrdinalIgnoreCase);
        copy.Remove(normalized);
        return new ClipboardContent(copy);
    }

    internal bool TryGetData(string format, out byte[] data)
    {
        data = [];
        if (string.IsNullOrWhiteSpace(format))
        {
            return false;
        }

        if (_data.TryGetValue(ClipboardFormats.Normalize(format), out var stored))
        {
            data = stored;
            return true;
        }

        return false;
    }

    private ClipboardContent SetTextFormat(string format, string? value) =>
        string.IsNullOrEmpty(value)
            ? Without(format)
            : Replace(format, ClipboardFormats.TextEncoding.GetBytes(value));

    private ClipboardContent Replace(string format, byte[] data)
    {
        var copy = new Dictionary<string, byte[]>(_data, StringComparer.OrdinalIgnoreCase)
        {
            [format] = data,
        };
        return new ClipboardContent(copy);
    }
}

/// <summary>
/// The file-list representation shared by the backends: an RFC 2483 <c>text/uri-list</c> of
/// <c>file:</c> URIs, plus the <c>x-special/gnome-copied-files</c> header form GNOME file managers
/// expect.
/// </summary>
internal static class ClipboardFileList
{
    public static byte[] Encode(IEnumerable<string> paths)
    {
        var builder = new StringBuilder();
        var count = 0;

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            string uri;
            try
            {
                uri = new Uri(Path.GetFullPath(path)).AbsoluteUri;
            }
            catch (Exception)
            {
                continue;
            }

            builder.Append(uri).Append("\r\n");
            count++;
        }

        return count == 0 ? [] : ClipboardFormats.TextEncoding.GetBytes(builder.ToString());
    }

    public static byte[] EncodeGnomeCopiedFiles(IEnumerable<string> paths)
    {
        var builder = new StringBuilder("copy\n");

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            try
            {
                builder.Append(new Uri(Path.GetFullPath(path)).AbsoluteUri).Append('\n');
            }
            catch (Exception)
            {
                // An unusable path cannot be represented as a file URI.
            }
        }

        return ClipboardFormats.TextEncoding.GetBytes(builder.ToString());
    }

    public static IReadOnlyList<string> Parse(ReadOnlySpan<byte> data)
    {
        var text = ClipboardFormats.TextEncoding.GetString(data);
        var paths = new List<string>();

        foreach (var raw in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (line.Equals("copy", StringComparison.OrdinalIgnoreCase)
                || line.Equals("cut", StringComparison.OrdinalIgnoreCase)
                || line.Equals("move", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (line.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(line, UriKind.Absolute, out var uri)
                && uri.IsFile)
            {
                var path = uri.LocalPath;
                if (!string.IsNullOrEmpty(path))
                {
                    paths.Add(path);
                }
            }
            else if (Path.IsPathRooted(line))
            {
                paths.Add(line);
            }
        }

        return paths;
    }
}
