using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Kolvir;
using SkiaSharp;

namespace Kolvir.Backend.Win32;

/// <summary>
/// Clipboard access for the Windows host, implemented directly over the Win32 clipboard so the
/// harness needs no Windows Forms or System.Drawing reference.
/// </summary>
/// <remarks>
/// The Windows clipboard is a list of independently allocated <c>HGLOBAL</c> blocks, each identified
/// by a format id. Text, HTML, RTF, PNG, file lists and custom formats are all read while holding
/// the clipboard open once, so a snapshot cannot mix two applications' data. The image format is
/// published both as PNG (the canonical cross-platform form) and as a 32-bit <c>CF_DIB</c> for
/// applications that still read only bitmaps.
/// </remarks>
internal sealed class Win32Clipboard : IClipboard
{
    private const int OpenAttempts = 10;
    private const int OpenRetryDelayMs = 10;
    private const int DibHeaderSize = 40;
    private const int DropFilesHeaderSize = 20;

    /// <summary>
    /// The registered "HTML Format" clipboard format. Windows has no constant for it, so the
    /// name is registered once and the id it returns is used from then on.
    /// </summary>
    private static readonly uint HtmlFormat = NativeMethods.RegisterClipboardFormatW("HTML Format");

    private static readonly uint RtfFormat = NativeMethods.RegisterClipboardFormatW("Rich Text Format");
    private static readonly uint PngFormat = NativeMethods.RegisterClipboardFormatW("PNG");

    // The byte offsets in a CF_HTML header are fixed width, so filling them in does not change
    // the header length and the offsets stay correct.
    private const string HtmlHeader =
        "Version:0.9\r\n" +
        "StartHTML:{0:0000000000}\r\n" +
        "EndHTML:{1:0000000000}\r\n" +
        "StartFragment:{2:0000000000}\r\n" +
        "EndFragment:{3:0000000000}\r\n";

    private const string HtmlPrefix = "<html><body>\r\n<!--StartFragment-->";
    private const string HtmlSuffix = "<!--EndFragment-->\r\n</body></html>";

    private readonly Win32ApplicationBackend _backend;
    private readonly object _changedGate = new();
    private Action<object>? _changed;
    private IDisposable? _watch;

    public Win32Clipboard(Win32ApplicationBackend backend) => _backend = backend;

    public IDisposable AddChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_changedGate)
        {
            _changed += handler;
            _watch ??= _backend.AddClipboardChangedHandler(OnClipboardChanged);
        }

        return new HandlerToken<Action<object>>(RemoveChangedHandler, handler);
    }

    public void RemoveChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_changedGate)
        {
            _changed -= handler;

            if (_changed is null && _watch is not null)
            {
                _watch.Dispose();
                _watch = null;
            }
        }
    }

    public string? GetText()
    {
        if (!TryOpen())
        {
            return null;
        }

        try
        {
            return ReadTextOpen();
        }
        finally
        {
            NativeMethods.CloseClipboard();
        }
    }

    public string? GetHtml()
    {
        if (HtmlFormat == 0 || !TryOpen())
        {
            return null;
        }

        try
        {
            var bytes = ReadBytesOpen(HtmlFormat);
            return bytes is null ? null : ParseHtmlFragment(bytes);
        }
        finally
        {
            NativeMethods.CloseClipboard();
        }
    }

    public void SetText(string? text) => Write(ClipboardContent.FromText(text));

    public void SetHtml(string? text, string? html) => Write(ClipboardContent.FromHtml(text, html));

    public void Clear()
    {
        if (!TryOpen())
        {
            return;
        }

        try
        {
            NativeMethods.EmptyClipboard();
        }
        finally
        {
            NativeMethods.CloseClipboard();
        }
    }

    public ClipboardContent Read()
    {
        if (!TryOpen())
        {
            return ClipboardContent.Empty;
        }

        try
        {
            var content = ClipboardContent.Empty;

            var text = ReadTextOpen();
            if (!string.IsNullOrEmpty(text))
            {
                content = content.WithText(text);
            }

            if (HtmlFormat != 0 && ReadBytesOpen(HtmlFormat) is { } htmlBytes)
            {
                var html = ParseHtmlFragment(htmlBytes);
                if (!string.IsNullOrEmpty(html))
                {
                    content = content.WithHtml(html);
                }
            }

            if (RtfFormat != 0 && ReadBytesOpen(RtfFormat) is { Length: > 0 } rtfBytes)
            {
                content = content.WithData(ClipboardFormats.Rtf, TrimTrailingNulls(rtfBytes));
            }

            if (ReadImagePngOpen() is { Length: > 0 } pngBytes)
            {
                content = content.WithImagePng(pngBytes);
            }

            var files = ReadFilesOpen();
            if (files is { Count: > 0 })
            {
                content = content.WithFiles(files);
            }

            uint format = 0;
            while ((format = NativeMethods.EnumClipboardFormats(format)) != 0)
            {
                if (format < 0xC000)
                {
                    continue;
                }

                var name = GetClipboardFormatName(format);
                if (name.Length == 0)
                {
                    continue;
                }

                var canonical = ClipboardFormats.Normalize(name);
                if (IsStandardFormat(canonical))
                {
                    continue;
                }

                if (ReadBytesOpen(format) is { } custom)
                {
                    content = content.WithData(canonical, custom);
                }
            }

            return content;
        }
        finally
        {
            NativeMethods.CloseClipboard();
        }
    }

    public void Write(ClipboardContent content)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (!TryOpen())
        {
            return;
        }

        try
        {
            NativeMethods.EmptyClipboard();

            if (content.IsEmpty)
            {
                return;
            }

            var text = content.GetText();
            if (!string.IsNullOrEmpty(text))
            {
                SetUnicodeText(text);
            }

            if (HtmlFormat != 0 && content.GetHtml() is { Length: > 0 } html)
            {
                SetBytes(HtmlFormat, Encoding.UTF8.GetBytes(BuildHtmlPayload(html)), nullTerminate: true);
            }

            if (RtfFormat != 0 && content.TryGetData(ClipboardFormats.Rtf, out var rtfBytes) && rtfBytes.Length > 0)
            {
                SetBytes(RtfFormat, rtfBytes, nullTerminate: true);
            }

            if (content.TryGetData(ClipboardFormats.ImagePng, out var pngBytes) && pngBytes.Length > 0)
            {
                if (PngFormat != 0)
                {
                    SetBytes(PngFormat, pngBytes);
                }

                if (ConvertPngToDib(pngBytes) is { Length: > 0 } dib)
                {
                    SetBytes(NativeMethods.CfDib, dib);
                }
            }

            var files = content.GetFiles();
            if (files is { Count: > 0 })
            {
                var drop = BuildDropFiles(files);
                if (drop.Length > 0)
                {
                    SetBytes(NativeMethods.CfHDrop, drop);
                }
            }

            foreach (var format in content.Formats)
            {
                if (IsStandardFormat(format) || !content.TryGetData(format, out var data) || data.Length == 0)
                {
                    continue;
                }

                var registered = NativeMethods.RegisterClipboardFormatW(format);
                if (registered != 0)
                {
                    SetBytes(registered, data);
                }
            }
        }
        finally
        {
            NativeMethods.CloseClipboard();
        }
    }

    public IReadOnlyList<string> GetFormats()
    {
        var formats = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string format)
        {
            if (seen.Add(format))
            {
                formats.Add(format);
            }
        }

        var opened = TryOpen();

        try
        {
            if (IsAvailable(NativeMethods.CfUnicodeText))
            {
                Add(ClipboardFormats.Text);
            }

            if (IsAvailable(HtmlFormat))
            {
                Add(ClipboardFormats.Html);
            }

            if (IsAvailable(RtfFormat))
            {
                Add(ClipboardFormats.Rtf);
            }

            if (IsAvailable(PngFormat) || IsAvailable(NativeMethods.CfDibV5) || IsAvailable(NativeMethods.CfDib))
            {
                Add(ClipboardFormats.ImagePng);
            }

            if (IsAvailable(NativeMethods.CfHDrop))
            {
                Add(ClipboardFormats.FileList);
            }

            if (opened)
            {
                uint format = 0;
                while ((format = NativeMethods.EnumClipboardFormats(format)) != 0)
                {
                    if (format < 0xC000)
                    {
                        continue;
                    }

                    var name = GetClipboardFormatName(format);
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    var canonical = ClipboardFormats.Normalize(name);
                    if (!IsStandardFormat(canonical))
                    {
                        Add(canonical);
                    }
                }
            }
        }
        finally
        {
            if (opened)
            {
                NativeMethods.CloseClipboard();
            }
        }

        return formats;
    }

    public bool Contains(string format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return false;
        }

        var canonical = ClipboardFormats.Normalize(format);
        return canonical switch
        {
            ClipboardFormats.Text => IsAvailable(NativeMethods.CfUnicodeText),
            ClipboardFormats.Html => IsAvailable(HtmlFormat),
            ClipboardFormats.Rtf => IsAvailable(RtfFormat),
            ClipboardFormats.ImagePng => IsAvailable(PngFormat)
                || IsAvailable(NativeMethods.CfDibV5)
                || IsAvailable(NativeMethods.CfDib),
            ClipboardFormats.FileList => IsAvailable(NativeMethods.CfHDrop),
            _ => IsAvailable(NativeMethods.RegisterClipboardFormatW(canonical)),
        };
    }

    /// <summary>Builds a CF_HTML payload: a header of byte offsets, then the fragment markers.</summary>
    internal static string BuildHtmlPayload(string html)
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
    internal static string? ParseHtmlFragment(byte[] payload)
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

    /// <summary>
    /// Converts a PNG image to a 32-bit bottom-up <c>CF_DIB</c>. The PNG format stays the canonical
    /// copy; the DIB is what older Windows applications still expect.
    /// </summary>
    internal static byte[]? ConvertPngToDib(byte[] pngBytes)
    {
        SKBitmap? bitmap;
        try
        {
            bitmap = SKBitmap.Decode(pngBytes);
        }
        catch (Exception)
        {
            return null;
        }

        if (bitmap is null)
        {
            return null;
        }

        using var owned = bitmap;
        if (bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            return null;
        }

        var width = bitmap.Width;
        var height = bitmap.Height;
        var stride = checked(width * 4);
        var pixelSize = checked(stride * height);
        var dib = new byte[DibHeaderSize + pixelSize];
        var header = dib.AsSpan(0, DibHeaderSize);

        BinaryPrimitives.WriteInt32LittleEndian(header[0..], DibHeaderSize);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], width);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], height);
        BinaryPrimitives.WriteInt16LittleEndian(header[12..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(header[14..], 32);
        BinaryPrimitives.WriteInt32LittleEndian(header[16..], 0);
        BinaryPrimitives.WriteInt32LittleEndian(header[20..], pixelSize);

        var pixels = bitmap.Pixels;
        for (var y = 0; y < height; y++)
        {
            var sourceRow = y * width;
            var destination = DibHeaderSize + (height - 1 - y) * stride;

            for (var x = 0; x < width; x++)
            {
                var color = pixels[sourceRow + x];
                var index = destination + x * 4;
                dib[index] = color.Blue;
                dib[index + 1] = color.Green;
                dib[index + 2] = color.Red;
                dib[index + 3] = color.Alpha;
            }
        }

        return dib;
    }

    /// <summary>Converts a DIB, in any layout Skia can decode, to a PNG image.</summary>
    internal static byte[]? ConvertDibToPng(byte[] dib)
    {
        if (dib.Length < DibHeaderSize)
        {
            return null;
        }

        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(0, 4));
        if (headerSize < DibHeaderSize || headerSize > dib.Length)
        {
            return null;
        }

        var width = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4, 4));
        var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8, 4));
        var bitCount = BinaryPrimitives.ReadInt16LittleEndian(dib.AsSpan(14, 2));
        var compression = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(16, 4));

        if (width <= 0 || rawHeight == 0 || rawHeight == int.MinValue
            || bitCount is not (24 or 32) || compression != 0)
        {
            return ConvertDibToPngThroughBmp(dib);
        }

        var height = Math.Abs(rawHeight);
        var topDown = rawHeight < 0;
        var sourceStride = ((width * bitCount + 31) / 32) * 4;
        var pixelOffset = headerSize;
        if (sourceStride <= 0
            || (long)pixelOffset + (long)sourceStride * height > dib.Length)
        {
            return ConvertDibToPngThroughBmp(dib);
        }

        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        var destination = bitmap.GetPixelSpan();
        var destinationStride = bitmap.RowBytes;

        for (var y = 0; y < height; y++)
        {
            var sourceY = topDown ? y : height - 1 - y;
            var sourceOffset = pixelOffset + sourceY * sourceStride;
            var destinationRow = y * destinationStride;

            if (bitCount == 32)
            {
                for (var x = 0; x < width; x++)
                {
                    var source = sourceOffset + x * 4;
                    var target = destinationRow + x * 4;
                    destination[target] = dib[source];
                    destination[target + 1] = dib[source + 1];
                    destination[target + 2] = dib[source + 2];
                    destination[target + 3] = 255;
                }
            }
            else
            {
                for (var x = 0; x < width; x++)
                {
                    var source = sourceOffset + x * 3;
                    var target = destinationRow + x * 4;
                    destination[target] = dib[source];
                    destination[target + 1] = dib[source + 1];
                    destination[target + 2] = dib[source + 2];
                    destination[target + 3] = 255;
                }
            }
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded?.ToArray();
    }

    /// <summary>Builds the <c>DROPFILES</c> payload CF_HDROP carries: a header then wide paths.</summary>
    internal static byte[] BuildDropFiles(IEnumerable<string> paths)
    {
        var list = new List<string>();
        foreach (var path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                list.Add(path);
            }
        }

        if (list.Count == 0)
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

    /// <summary>Parses a <c>DROPFILES</c> payload into its file paths, wide or ANSI.</summary>
    internal static IReadOnlyList<string> ParseDropFiles(byte[] bytes)
    {
        var paths = new List<string>();
        if (bytes.Length < DropFilesHeaderSize)
        {
            return paths;
        }

        var filesOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
        var wide = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16, 4)) != 0;
        if (filesOffset < DropFilesHeaderSize || filesOffset >= bytes.Length)
        {
            return paths;
        }

        var current = new StringBuilder();
        var offset = (int)filesOffset;

        if (wide)
        {
            while (offset + 1 < bytes.Length)
            {
                var character = (char)(bytes[offset] | (bytes[offset + 1] << 8));
                offset += 2;

                if (character == '\0')
                {
                    if (current.Length == 0)
                    {
                        break;
                    }

                    paths.Add(current.ToString());
                    current.Clear();
                }
                else
                {
                    current.Append(character);
                }
            }
        }
        else
        {
            while (offset < bytes.Length)
            {
                var character = (char)bytes[offset++];
                if (character == '\0')
                {
                    if (current.Length == 0)
                    {
                        break;
                    }

                    paths.Add(current.ToString());
                    current.Clear();
                }
                else
                {
                    current.Append(character);
                }
            }
        }

        if (current.Length > 0)
        {
            paths.Add(current.ToString());
        }

        return paths;
    }

    private void OnClipboardChanged()
    {
        Action<object>? handlers;

        lock (_changedGate)
        {
            handlers = _changed;
        }

        handlers?.Invoke(this);
    }

    private static byte[] TrimTrailingNulls(byte[] bytes)
    {
        var length = bytes.Length;
        while (length > 0 && bytes[length - 1] == 0)
        {
            length--;
        }

        return length == bytes.Length ? bytes : bytes[..length];
    }

    private static bool IsStandardFormat(string canonical) =>
        canonical is ClipboardFormats.Text
            or ClipboardFormats.Html
            or ClipboardFormats.Rtf
            or ClipboardFormats.ImagePng
            or ClipboardFormats.FileList;

    private static bool IsAvailable(uint format) =>
        format != 0 && NativeMethods.IsClipboardFormatAvailable(format);

    private static string GetClipboardFormatName(uint format)
    {
        var buffer = new StringBuilder(256);
        var length = NativeMethods.GetClipboardFormatNameW(format, buffer, buffer.Capacity);
        return length > 0 ? buffer.ToString(0, length) : string.Empty;
    }

    private static string? ReadTextOpen()
    {
        var text = ReadStringOpen(NativeMethods.CfUnicodeText);
        if (!string.IsNullOrEmpty(text))
        {
            return text;
        }

        return ReadAnsiOpen(NativeMethods.CfText);
    }

    private static string? ReadStringOpen(uint format)
    {
        var handle = NativeMethods.GetClipboardData(format);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        var pointer = NativeMethods.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    private static string? ReadAnsiOpen(uint format)
    {
        var handle = NativeMethods.GetClipboardData(format);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        var pointer = NativeMethods.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringAnsi(pointer);
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    private static byte[]? ReadBytesOpen(uint format)
    {
        if (format == 0)
        {
            return null;
        }

        var handle = NativeMethods.GetClipboardData(format);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        var size = NativeMethods.GlobalSize(handle);
        if (size == 0 || size > (nuint)int.MaxValue)
        {
            return null;
        }

        var pointer = NativeMethods.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var bytes = new byte[(int)size];
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }
    }

    private static byte[]? ReadImagePngOpen()
    {
        if (PngFormat != 0 && ReadBytesOpen(PngFormat) is { Length: >= 8 } png
            && png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47)
        {
            return png;
        }

        if (ReadBytesOpen(NativeMethods.CfDibV5) is { Length: > 0 } dibV5
            && ConvertDibToPng(dibV5) is { Length: > 0 } fromV5)
        {
            return fromV5;
        }

        if (ReadBytesOpen(NativeMethods.CfDib) is { Length: > 0 } dib
            && ConvertDibToPng(dib) is { Length: > 0 } fromDib)
        {
            return fromDib;
        }

        return null;
    }

    private static IReadOnlyList<string>? ReadFilesOpen()
    {
        var bytes = ReadBytesOpen(NativeMethods.CfHDrop);
        return bytes is null ? null : ParseDropFiles(bytes);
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

    private static byte[]? ConvertDibToPngThroughBmp(byte[] dib)
    {
        if (dib.Length < DibHeaderSize)
        {
            return null;
        }

        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(0, 4));
        if (headerSize < DibHeaderSize || headerSize > dib.Length)
        {
            return null;
        }

        var bitCount = BinaryPrimitives.ReadInt16LittleEndian(dib.AsSpan(14, 2));
        var compression = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(16, 4));
        var colorsUsed = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(32, 4));
        var colorCount = colorsUsed != 0 ? colorsUsed : (bitCount <= 8 ? 1 << bitCount : 0);
        if (colorCount < 0)
        {
            colorCount = 0;
        }

        var masks = headerSize == DibHeaderSize && compression == 3
            ? 12
            : headerSize == DibHeaderSize && compression == 6 ? 16 : 0;
        var pixelOffset = 14 + headerSize + masks + colorCount * 4;
        var bmp = new byte[14 + dib.Length];

        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), pixelOffset);
        Array.Copy(dib, 0, bmp, 14, dib.Length);

        SKBitmap? bitmap;
        try
        {
            bitmap = SKBitmap.Decode(bmp);
        }
        catch (Exception)
        {
            return null;
        }

        if (bitmap is null)
        {
            return null;
        }

        using var owned = bitmap;
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded?.ToArray();
    }

    /// <summary>Copies text into the open clipboard. The caller owns opening and closing it.</summary>
    private static void SetUnicodeText(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var bytes = (nuint)((text.Length + 1) * sizeof(char));
        var handle = NativeMethods.GlobalAlloc(NativeMethods.GmemMoveable, bytes);
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var pointer = NativeMethods.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            NativeMethods.GlobalFree(handle);
            return;
        }

        try
        {
            var characters = text.ToCharArray();
            Marshal.Copy(characters, 0, pointer, characters.Length);
            Marshal.WriteInt16(pointer, characters.Length * sizeof(char), 0);
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }

        // The clipboard takes ownership of the block on success, so only free it on failure.
        if (NativeMethods.SetClipboardData(NativeMethods.CfUnicodeText, handle) == IntPtr.Zero)
        {
            NativeMethods.GlobalFree(handle);
        }
    }

    /// <summary>Copies a byte payload into the open clipboard. The caller owns opening and closing it.</summary>
    private static void SetBytes(uint format, byte[] data, bool nullTerminate = false)
    {
        if (format == 0 || data.Length == 0)
        {
            return;
        }

        var size = data.Length + (nullTerminate ? 1 : 0);
        var handle = NativeMethods.GlobalAlloc(NativeMethods.GmemMoveable, (nuint)size);
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var pointer = NativeMethods.GlobalLock(handle);
        if (pointer == IntPtr.Zero)
        {
            NativeMethods.GlobalFree(handle);
            return;
        }

        try
        {
            Marshal.Copy(data, 0, pointer, data.Length);
            if (nullTerminate)
            {
                Marshal.WriteByte(pointer, data.Length, 0);
            }
        }
        finally
        {
            NativeMethods.GlobalUnlock(handle);
        }

        if (NativeMethods.SetClipboardData(format, handle) == IntPtr.Zero)
        {
            NativeMethods.GlobalFree(handle);
        }
    }

    /// <summary>The clipboard is a shared, singly-owned resource, so retry briefly when another app holds it.</summary>
    private static bool TryOpen()
    {
        for (var attempt = 0; attempt < OpenAttempts; attempt++)
        {
            if (NativeMethods.OpenClipboard(IntPtr.Zero))
            {
                return true;
            }

            Thread.Sleep(OpenRetryDelayMs);
        }

        return false;
    }
}