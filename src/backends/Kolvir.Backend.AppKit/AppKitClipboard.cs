using System.Text;
using AppKit;
using Foundation;
using Kolvir;
using ObjCRuntime;

namespace Kolvir.Backend.AppKit;

/// <summary>
/// The macOS clipboard over <see cref="NSPasteboard"/>. Reads and writes are synchronous, so menu
/// commands call them straight from the main thread.
/// </summary>
/// <remarks>
/// The pasteboard exposes typed data rather than a merged blob: the textual types map onto the
/// canonical <see cref="ClipboardFormats"/> names, TIFF and JPEG images are converted to PNG, and
/// file URLs are read and written as <c>public.file-url</c> pasteboard items. Any other
/// application-specific type is carried as raw bytes under its pasteboard type name.
/// </remarks>
internal sealed class AppKitClipboard : IClipboard
{
    private const string PlainTextType = "public.utf8-plain-text";
    private const string HtmlType = "public.html";
    private const string RtfType = "public.rtf";
    private const string PngType = "public.png";
    private const string TiffType = "public.tiff";
    private const string FileUrlType = "public.file-url";
    private const string LegacyHtmlType = "Apple HTML pasteboard type";
    private const string LegacyTextType = "NSStringPboardType";

    private static readonly string[] TextTypes =
    [
        PlainTextType,
        "public.plain-text",
        "public.utf16-plain-text",
        LegacyTextType,
    ];

    private static readonly string[] HtmlTypes = [HtmlType, LegacyHtmlType];
    private static readonly string[] RtfTypes = [RtfType, "NeXT Rich Text Format v1.0 pasteboard type"];
    private static readonly string[] ImageTypes =
    [
        PngType,
        TiffType,
        "public.jpeg",
        "public.heic",
        "public.gif",
        "com.compuserve.gif",
        "public.bmp",
        "org.webmproject.webp",
        "image/png",
        "image/jpeg",
        "image/tiff",
        "image/bmp",
        "image/webp",
        "image/gif",
    ];
    private static readonly string[] FallbackImageTypes =
    [
        TiffType,
        "public.jpeg",
        "public.heic",
        "public.gif",
        "com.compuserve.gif",
        "public.bmp",
        "org.webmproject.webp",
        "image/jpeg",
        "image/tiff",
        "image/bmp",
        "image/webp",
        "image/gif",
    ];

    private static readonly HashSet<string> StandardTypeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        PlainTextType,
        "public.plain-text",
        "public.utf16-plain-text",
        LegacyTextType,
        HtmlType,
        LegacyHtmlType,
        RtfType,
        "NeXT Rich Text Format v1.0 pasteboard type",
        PngType,
        TiffType,
        "public.jpeg",
        "public.heic",
        "public.gif",
        "com.compuserve.gif",
        "public.bmp",
        "org.webmproject.webp",
        "image/png",
        "image/jpeg",
        "image/tiff",
        "image/bmp",
        "image/webp",
        "image/gif",
        FileUrlType,
        "NSFilenamesPboardType",
    };

    private readonly object _changedGate = new();
    private Action<object>? _changed;
    private NSTimer? _timer;
    private nint _lastChangeCount;

    public IDisposable AddChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_changedGate)
        {
            _changed += handler;
            EnsureChangeTimer();
        }

        return new HandlerToken<Action<object>>(RemoveChangedHandler, handler);
    }

    public void RemoveChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_changedGate)
        {
            _changed -= handler;

            if (_changed is null)
            {
                StopChangeTimer();
            }
        }
    }

    public string? GetText()
    {
        try
        {
            return ReadText(NSPasteboard.GeneralPasteboard);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void SetText(string? text) => Write(ClipboardContent.FromText(text));

    public string? GetHtml()
    {
        try
        {
            return ReadHtml(NSPasteboard.GeneralPasteboard);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void SetHtml(string? text, string? html) => Write(ClipboardContent.FromHtml(text, html));

    public void Clear()
    {
        try
        {
            NSPasteboard.GeneralPasteboard.ClearContents();
        }
        catch (Exception)
        {
            // Losing the clipboard is not worth taking the application down for.
        }
    }

    public ClipboardContent Read()
    {
        try
        {
            return ReadContent(NSPasteboard.GeneralPasteboard);
        }
        catch (Exception)
        {
            return ClipboardContent.Empty;
        }
    }

    public void Write(ClipboardContent content)
    {
        ArgumentNullException.ThrowIfNull(content);

        try
        {
            WriteContent(NSPasteboard.GeneralPasteboard, content);
        }
        catch (Exception)
        {
            // A pasteboard that refuses a write leaves the previous contents; do not crash.
        }
    }

    public IReadOnlyList<string> GetFormats()
    {
        try
        {
            return ReadFormats(NSPasteboard.GeneralPasteboard);
        }
        catch (Exception)
        {
            return [];
        }
    }

    public bool Contains(string format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return false;
        }

        var canonical = ClipboardFormats.Normalize(format);
        foreach (var available in GetFormats())
        {
            if (string.Equals(available, canonical, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static ClipboardContent ReadContent(NSPasteboard pasteboard)
    {
        var content = ClipboardContent.Empty;

        if (ReadText(pasteboard) is { Length: > 0 } text)
        {
            content = content.WithText(text);
        }

        if (ReadHtml(pasteboard) is { Length: > 0 } html)
        {
            content = content.WithHtml(html);
        }

        if (ReadData(pasteboard, RtfTypes) is { Length: > 0 } rtf)
        {
            content = content.WithData(ClipboardFormats.Rtf, rtf);
        }

        if (ReadImagePng(pasteboard) is { Length: > 0 } png)
        {
            content = content.WithImagePng(png);
        }

        if (ReadFiles(pasteboard) is { Count: > 0 } files)
        {
            content = content.WithFiles(files);
        }

        foreach (var type in pasteboard.Types ?? [])
        {
            if (IsStandardType(type) || IsImageType(type) || IsSystemMetadataType(type))
            {
                continue;
            }

            if (ReadData(pasteboard, [type]) is { Length: > 0 } bytes)
            {
                content = content.WithData(ClipboardFormats.Normalize(type), bytes);
            }
        }

        return content;
    }

    private static void WriteContent(NSPasteboard pasteboard, ClipboardContent content)
    {
        pasteboard.ClearContents();
        if (content.IsEmpty)
        {
            return;
        }

        var items = new List<NSPasteboardItem>();
        NSPasteboardItem? primary = null;

        NSPasteboardItem Primary()
        {
            if (primary is null)
            {
                primary = new NSPasteboardItem();
                items.Add(primary);
            }

            return primary;
        }

        var text = content.GetText();
        if (!string.IsNullOrEmpty(text))
        {
            Primary().SetStringForType(text, PlainTextType);
        }

        if (content.GetHtml() is { Length: > 0 } html)
        {
            Primary().SetStringForType(html, HtmlType);
        }

        if (content.TryGetData(ClipboardFormats.Rtf, out var rtf) && rtf.Length > 0)
        {
            SetData(Primary(), RtfType, rtf);
        }

        if (content.TryGetData(ClipboardFormats.ImagePng, out var png) && png.Length > 0)
        {
            SetData(Primary(), PngType, png);

            if (ConvertPngToTiff(png) is { Length: > 0 } tiff)
            {
                SetData(Primary(), TiffType, tiff);
            }
        }

        if (content.GetFiles() is { Count: > 0 } files)
        {
            var first = true;
            foreach (var path in files)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                var item = first ? Primary() : new NSPasteboardItem();
                if (!first)
                {
                    items.Add(item);
                }

                first = false;

                using var url = NSUrl.CreateFileUrl(path);
                if (url?.AbsoluteString is { Length: > 0 } absolute)
                {
                    item.SetStringForType(absolute, FileUrlType);
                }
            }
        }

        foreach (var format in content.Formats)
        {
            if (IsStandardFormat(format) || !content.TryGetData(format, out var data) || data.Length == 0)
            {
                continue;
            }

            SetData(Primary(), format, data);
        }

        if (items.Count > 0)
        {
            pasteboard.WriteObjects([.. items]);
        }
    }

    private static IReadOnlyList<string> ReadFormats(NSPasteboard pasteboard)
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

        foreach (var type in pasteboard.Types ?? [])
        {
            if (IsImageType(type))
            {
                Add(ClipboardFormats.ImagePng);
                continue;
            }

            var canonical = ClipboardFormats.Normalize(type);
            if (IsStandardFormat(canonical))
            {
                Add(canonical);
                continue;
            }

            if (!IsSystemMetadataType(type))
            {
                Add(canonical);
            }
        }

        return formats;
    }

    private static string? ReadText(NSPasteboard pasteboard)
    {
        var type = pasteboard.GetAvailableTypeFromArray(TextTypes);
        if (type is not null && pasteboard.GetStringForType(type) is { } value)
        {
            return value;
        }

        var data = pasteboard.GetDataForType(PlainTextType) ?? pasteboard.GetDataForType(LegacyTextType);
        return data is null || data.Length.ToUInt64() == 0
            ? null
            : Encoding.UTF8.GetString(data.ToArray());
    }

    private static string? ReadHtml(NSPasteboard pasteboard)
    {
        var type = pasteboard.GetAvailableTypeFromArray(HtmlTypes);
        if (type is not null && pasteboard.GetStringForType(type) is { } value)
        {
            return value;
        }

        var data = ReadData(pasteboard, HtmlTypes);
        return data is { Length: > 0 } ? Encoding.UTF8.GetString(data) : null;
    }

    private static byte[]? ReadImagePng(NSPasteboard pasteboard)
    {
        if (ReadData(pasteboard, [PngType, "image/png"]) is { Length: > 0 } png)
        {
            return png;
        }

        foreach (var type in FallbackImageTypes)
        {
            if (ReadData(pasteboard, [type]) is { Length: > 0 } image)
            {
                if (ConvertToPng(image) is { Length: > 0 } converted)
                {
                    return converted;
                }
            }
        }

        return null;
    }

    private static IReadOnlyList<string>? ReadFiles(NSPasteboard pasteboard)
    {
        var paths = new List<string>();
        var objects = pasteboard.ReadObjectsForClasses([new Class(typeof(NSUrl))], null!);
        if (objects is not null)
        {
            foreach (var value in objects)
            {
                if (value is NSUrl { IsFileUrl: true, Path: { Length: > 0 } path })
                {
                    paths.Add(path);
                }
            }
        }

        if (paths.Count == 0 && pasteboard.GetPropertyListForType("NSFilenamesPboardType") is NSArray legacy)
        {
            foreach (var value in legacy)
            {
                if (value is NSString text)
                {
                    var path = (string)text;
                    if (!string.IsNullOrEmpty(path))
                    {
                        paths.Add(path);
                    }
                }
            }
        }

        return paths.Count > 0 ? paths : null;
    }

    private static byte[]? ReadData(NSPasteboard pasteboard, IEnumerable<string> types)
    {
        foreach (var type in types)
        {
            var data = pasteboard.GetDataForType(type);
            if (data is not null && data.Length.ToUInt64() > 0)
            {
                return data.ToArray();
            }
        }

        return null;
    }

    private static void SetData(NSPasteboardItem item, string type, byte[] bytes)
    {
        using var data = NSData.FromArray(bytes);
        item.SetDataForType(data, type);
    }

    internal static byte[]? ConvertToPng(byte[] imageBytes)
    {
        try
        {
            using var data = NSData.FromArray(imageBytes);
            using var image = new NSImage(data);
            using var tiff = image.AsTiff();
            if (tiff is null || tiff.Length.ToUInt64() == 0)
            {
                return null;
            }

            using var rep = new NSBitmapImageRep(tiff);
            using var png = rep.RepresentationUsingTypeProperties(NSBitmapImageFileType.Png);
            return png is null || png.Length.ToUInt64() == 0 ? null : png.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static byte[]? ConvertPngToTiff(byte[] pngBytes)
    {
        try
        {
            using var data = NSData.FromArray(pngBytes);
            using var image = new NSImage(data);
            using var tiff = image.AsTiff();
            return tiff is null || tiff.Length.ToUInt64() == 0 ? null : tiff.ToArray();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool IsImageType(string type)
    {
        foreach (var imageType in ImageTypes)
        {
            if (string.Equals(type, imageType, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsStandardType(string type) => StandardTypeNames.Contains(type);

    private static bool IsStandardFormat(string canonical) =>
        canonical is ClipboardFormats.Text
            or ClipboardFormats.Html
            or ClipboardFormats.Rtf
            or ClipboardFormats.ImagePng
            or ClipboardFormats.FileList;

    private static bool IsSystemMetadataType(string type) =>
        type.StartsWith("com.apple.", StringComparison.OrdinalIgnoreCase)
        || type.StartsWith("org.nspasteboard.", StringComparison.OrdinalIgnoreCase)
        || type.StartsWith("Apple ", StringComparison.OrdinalIgnoreCase)
        || type.StartsWith("NS", StringComparison.Ordinal);

    private void EnsureChangeTimer()
    {
        if (_timer is not null)
        {
            return;
        }

        try
        {
            _lastChangeCount = NSPasteboard.GeneralPasteboard.ChangeCount;
            _timer = NSTimer.CreateRepeatingScheduledTimer(TimeSpan.FromMilliseconds(250), OnTimer);
        }
        catch (Exception)
        {
            _timer = null;
        }
    }

    private void StopChangeTimer()
    {
        if (_timer is null)
        {
            return;
        }

        try
        {
            _timer.Invalidate();
            _timer.Dispose();
        }
        catch (Exception)
        {
            // The run loop may already be shutting down.
        }

        _timer = null;
    }

    private void OnTimer(NSTimer timer)
    {
        Action<object>? handlers;

        lock (_changedGate)
        {
            handlers = _changed;
        }

        if (handlers is null)
        {
            return;
        }

        nint changeCount;
        try
        {
            changeCount = NSPasteboard.GeneralPasteboard.ChangeCount;
        }
        catch (Exception)
        {
            return;
        }

        if (changeCount == _lastChangeCount)
        {
            return;
        }

        _lastChangeCount = changeCount;
        handlers.Invoke(this);
    }
}