using System.Collections.Generic;
using SkiaSharp;
using Kolvir.Backend.AppKit;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// Registers a window's view for dragged pasteboard types once the native window exists, wires the
/// view's drags into the router, and unregisters it again when the window goes away.
/// </summary>
/// <remarks>
/// <para>
/// This is the native half of drag and drop. The portable half is
/// <see cref="DragDropWindowHook"/>, which installs the router the host routes drags through;
/// this half is what makes AppKit send those drags in the first place.
/// </para>
/// <para>
/// The view cannot shed its <c>NSDraggingDestination</c> overrides, so it speaks only in its own
/// terms instead: it hands over an <see cref="AppKitDragPayload"/> and asks for an
/// <see cref="AppKitDragEffect"/>. This class translates between that and the feature's types, which
/// is what keeps the backend assembly free of any reference to the feature.
/// </para>
/// <para>
/// Registration happens at <see cref="WindowPhase.Shown"/> rather than
/// <see cref="WindowPhase.Created"/>, because the view does not exist until the backend has
/// shown the window.
/// </para>
/// </remarks>
internal sealed class AppKitDragDropWindowHook : IAppKitWindowHook, IAppKitDragSink
{
    private static readonly string[] Types =
    [
        "public.file-url",
        "public.url",
        "public.html",
        "Apple HTML pasteboard type",
        "public.utf8-plain-text",
        "public.plain-text",
        "public.utf16-plain-text",
        "NSStringPboardType",
        "public.rtf",
        "NeXT Rich Text Format v1.0 pasteboard type",
        "public.png",
        "image/png",
        "public.tiff",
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
        "NSFilenamesPboardType",
        DragDropSourceRegistry.MacTokenType,
    ];

    private DragDropRouter? _router;
    private AppKitDragPayload? _payload;
    private DataObject? _data;
    private bool _ownsData;

    /// <inheritdoc />
    public IReadOnlyList<string> DraggedTypes => Types;

    /// <inheritdoc />
    public void OnPhase(WindowPhase phase, Window window, AppKitWindowBackend backend)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(backend);

        switch (phase)
        {
            case WindowPhase.Shown:
                _router = DragDropRouter.For(window);
                backend.DragSink = this;
                break;

            case WindowPhase.Closing:
            case WindowPhase.Disposed:
                backend.DragSink = null;
                _router = null;
                ReleaseData();
                break;
        }
    }

    /// <inheritdoc />
    public AppKitDragEffect DragEntered(SKPoint location, AppKitDragPayload payload)
    {
        if (_router is null)
        {
            return AppKitDragEffect.None;
        }

        var data = DataFor(payload);
        return ToEffect(
            _router.DragEnter(location, data, ToEffects(payload.AllowedEffects), payload.Modifiers));
    }

    /// <inheritdoc />
    public AppKitDragEffect DragUpdated(SKPoint location, AppKitDragPayload payload)
    {
        if (_router is null)
        {
            return AppKitDragEffect.None;
        }

        var data = DataFor(payload);
        return ToEffect(
            _router.DragOver(location, data, ToEffects(payload.AllowedEffects), payload.Modifiers));
    }

    /// <inheritdoc />
    public void DragExited()
    {
        _router?.DragLeave();
        ReleaseData();
    }

    /// <inheritdoc />
    public AppKitDragEffect Dropped(SKPoint location, AppKitDragPayload payload)
    {
        if (_router is null)
        {
            ReleaseData();
            return AppKitDragEffect.None;
        }

        try
        {
            var data = DataFor(payload);
            return ToEffect(
                _router.DragDrop(location, data, ToEffects(payload.AllowedEffects), payload.Modifiers));
        }
        finally
        {
            ReleaseData();
        }
    }

    private DataObject DataFor(AppKitDragPayload payload)
    {
        if (ReferenceEquals(_payload, payload) && _data is not null)
        {
            return _data;
        }

        ReleaseData();
        _payload = payload;

        var token = payload.ReadString(DragDropSourceRegistry.MacTokenType);
        if (DragDropSourceRegistry.TryResolve(token, out var live) && live is not null)
        {
            _data = live;
            _ownsData = false;
            return live;
        }

        _data = DataObject.FromSource(new AppKitDragData(payload));
        _ownsData = true;
        return _data;
    }

    private void ReleaseData()
    {
        var data = _data;
        var owned = _ownsData;
        _data = null;
        _payload = null;
        _ownsData = false;
        if (owned)
        {
            data?.Release();
        }
    }

    private static DragDropEffects ToEffects(AppKitDragEffect effect)
    {
        var effects = DragDropEffects.None;

        if ((effect & AppKitDragEffect.Copy) != 0)
        {
            effects |= DragDropEffects.Copy;
        }

        if ((effect & AppKitDragEffect.Move) != 0)
        {
            effects |= DragDropEffects.Move;
        }

        if ((effect & AppKitDragEffect.Link) != 0)
        {
            effects |= DragDropEffects.Link;
        }

        return effects;
    }

    private static AppKitDragEffect ToEffect(DragDropEffects effect)
    {
        var result = AppKitDragEffect.None;

        if ((effect & DragDropEffects.Copy) != 0)
        {
            result |= AppKitDragEffect.Copy;
        }

        if ((effect & DragDropEffects.Move) != 0)
        {
            result |= AppKitDragEffect.Move;
        }

        if ((effect & DragDropEffects.Link) != 0)
        {
            result |= AppKitDragEffect.Link;
        }

        return result;
    }

    /// <summary>
    /// The lazy, pasteboard-backed source behind a macOS drag's <see cref="DataObject"/>.
    /// </summary>
    private sealed class AppKitDragData : IDataObjectSource
    {
        private static readonly string[] TextTypes =
        [
            "public.utf8-plain-text",
            "public.plain-text",
            "public.utf16-plain-text",
            "NSStringPboardType",
        ];

        private static readonly string[] HtmlTypes =
        [
            "public.html",
            "Apple HTML pasteboard type",
        ];

        private static readonly string[] RtfTypes =
        [
            "public.rtf",
            "NeXT Rich Text Format v1.0 pasteboard type",
        ];

        private static readonly string[] ImageTypes =
        [
            "public.png",
            "image/png",
            "public.tiff",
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

        private static readonly HashSet<string> MappedTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "public.file-url",
            "public.url",
            "public.html",
            "Apple HTML pasteboard type",
            "public.utf8-plain-text",
            "public.plain-text",
            "public.utf16-plain-text",
            "NSStringPboardType",
            "public.rtf",
            "NeXT Rich Text Format v1.0 pasteboard type",
            "public.png",
            "image/png",
            "public.tiff",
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
            "NSFilenamesPboardType",
            DragDropSourceRegistry.MacTokenType,
        };

        private readonly AppKitDragPayload _payload;
        private readonly HashSet<string> _types;
        private readonly Dictionary<DataFormat, string> _customTypes = [];
        private readonly List<DataFormat> _formats = [];

        public AppKitDragData(AppKitDragPayload payload)
        {
            _payload = payload;
            _types = new HashSet<string>(payload.Types, StringComparer.OrdinalIgnoreCase);

            bool Has(string type) => _types.Contains(type);

            var text = TextTypes.Any(Has);
            var html = HtmlTypes.Any(Has);
            var rtf = RtfTypes.Any(Has);
            var image = ImageTypes.Any(Has);
            var files = Has("public.file-url") || Has("NSFilenamesPboardType");
            var uris = Has("public.url") || Has("public.file-url") || Has("NSFilenamesPboardType") || html;

            Order(DataFormats.Text, text);
            Order(DataFormats.Html, html);
            Order(DataFormats.Rtf, rtf);
            Order(DataFormats.ImagePng, image);
            Order(DataFormats.FileDrop, files);
            Order(DataFormats.UriList, uris);

            foreach (var type in payload.Types)
            {
                if (string.IsNullOrWhiteSpace(type)
                    || MappedTypes.Contains(type)
                    || type.StartsWith("com.apple.", StringComparison.OrdinalIgnoreCase)
                    || type.StartsWith("org.nspasteboard.", StringComparison.OrdinalIgnoreCase)
                    || type.StartsWith("Apple ", StringComparison.OrdinalIgnoreCase)
                    || type.StartsWith("NS", StringComparison.Ordinal))
                {
                    continue;
                }

                var format = DataFormats.Custom(type);
                _customTypes[format] = type;
                Order(format, true);
            }
        }

        public IReadOnlyCollection<DataFormat> Formats => _formats;

        public object? Read(DataFormat format)
        {
            if (format == DataFormats.Text)
            {
                return ReadString(TextTypes);
            }

            if (format == DataFormats.Html)
            {
                return DragDataConversions.HtmlFragment(ReadString(HtmlTypes));
            }

            if (format == DataFormats.Rtf)
            {
                return ReadString(RtfTypes);
            }

            if (format == DataFormats.ImagePng)
            {
                foreach (var type in ImageTypes)
                {
                    if (_payload.ReadBytes(type) is not { Length: > 0 } bytes)
                    {
                        continue;
                    }

                    return DragDataConversions.IsPng(bytes)
                        ? bytes
                        : AppKitClipboard.ConvertToPng(bytes);
                }

                return null;
            }

            if (format == DataFormats.FileDrop)
            {
                var paths = _payload.ReadFilePaths();
                return paths.Count > 0 ? paths.ToArray() : null;
            }

            if (format == DataFormats.UriList)
            {
                var urls = new List<string>(_payload.ReadUrls());
                if (urls.Count == 0 && _payload.ReadString("public.url") is { Length: > 0 } webUrl)
                {
                    urls.Add(webUrl);
                }

                if (urls.Count == 0)
                {
                    var paths = _payload.ReadFilePaths();
                    if (paths.Count > 0)
                    {
                        urls.AddRange(DragDataConversions.FileUrisFromPaths(paths));
                    }
                }

                return urls.Count > 0 ? urls.ToArray() : null;
            }

            if (_customTypes.TryGetValue(format, out var customType))
            {
                return _payload.ReadBytes(customType);
            }

            return null;
        }

        public void Dispose()
        {
        }

        private string? ReadString(string[] types)
        {
            foreach (var type in types)
            {
                if (_payload.ReadString(type) is { Length: > 0 } text)
                {
                    return text;
                }

                if (_payload.ReadBytes(type) is { Length: > 0 } bytes)
                {
                    if (DragDataConversions.DecodeUtf8(bytes) is { Length: > 0 } decoded)
                    {
                        return decoded;
                    }
                }
            }

            return null;
        }

        private void Order(DataFormat format, bool present)
        {
            if (present && !_formats.Contains(format))
            {
                _formats.Add(format);
            }
        }
    }
}
