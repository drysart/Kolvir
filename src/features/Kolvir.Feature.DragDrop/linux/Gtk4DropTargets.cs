using System.Collections.Generic;
using SkiaSharp;
using Kolvir.Backend.Gtk4;

namespace Kolvir.Feature.DragDrop;

/// <summary>
/// The GTK4 half of drag and drop: the drop target controllers a window's drawing area carries, and
/// the signal handlers that route what they report into the control tree.
/// </summary>
/// <remarks>
/// <para>
/// GTK matches a drop target by GType, so there is one controller for each kind the feature knows:
/// files, text and images. The accept signal sees every MIME type the drag offers and only one
/// controller accepts, so only that controller drives the drag.
/// </para>
/// <para>
/// The drag advertises its MIME types synchronously, which is what <see cref="DataObject.Formats"/>
/// and <c>Contains</c> read. The payload bytes themselves come through GDK's asynchronous drop
/// read; the backend's bounded pump drives it with the same timeout and size limit as a clipboard
/// read, so a stuck source or a huge image cannot hang the UI.
/// </para>
/// </remarks>
internal sealed class Gtk4DropTargets(Gtk.DrawingArea area, DragDropRouter router) : IDisposable
{
    private const Gdk.DragAction DragActions =
        Gdk.DragAction.Copy | Gdk.DragAction.Move | Gdk.DragAction.Link;

    private static readonly string[] ImageMimeTypes =
    [
        "image/png",
        "image/jpeg",
        "image/tiff",
        "image/bmp",
        "image/webp",
        "image/gif",
    ];

    private readonly Gtk.DrawingArea _area = area;
    private readonly DragDropRouter _router = router;
    private readonly List<Gtk.DropTarget> _targets = [];

    private Gtk.DropTarget? _fileTarget;
    private Gtk.DropTarget? _textTarget;
    private Gtk.DropTarget? _textureTarget;

    private IntPtr _dropHandle;
    private DataObject? _dragData;
    private bool _ownsData;

    /// <summary>Starts accepting drags, and does nothing if that has already happened.</summary>
    internal void Attach()
    {
        if (_targets.Count > 0)
        {
            return;
        }

        _fileTarget = AddDropTarget(Gdk.FileList.GetGType(), preload: false);
        _textTarget = AddDropTarget(GObject.Type.String, preload: false);
        _textureTarget = AddDropTarget(Gdk.Texture.GetGType(), preload: false);
    }

    /// <summary>Stops accepting drags, and forgets any payload the last one left behind.</summary>
    public void Dispose()
    {
        foreach (var target in _targets)
        {
            _area.RemoveController(target);
        }

        _targets.Clear();
        _fileTarget = null;
        _textTarget = null;
        _textureTarget = null;
        ReleaseData();
    }

    /// <summary>Adds a drop target for one GType, and hooks the signals a drag raises on it.</summary>
    private Gtk.DropTarget AddDropTarget(GObject.Type type, bool preload)
    {
        var target = Gtk.DropTarget.New(type, DragActions);
        target.SetPreload(preload);
        target.OnAccept += OnDragAccept;
        target.OnEnter += OnDragEnter;
        target.OnMotion += OnDragMotion;
        target.OnLeave += OnDragLeaveSignal;
        target.OnDrop += OnDragDrop;
        _area.AddController(target);
        _targets.Add(target);
        return target;
    }

    /// <summary>Decides whether a drag may be dropped, and by which controller.</summary>
    /// <remarks>
    /// The payload is not necessarily in hand yet, so the formats on offer decide the kind. File
    /// drags belong to the file controller, image drags to the texture controller, and everything
    /// else to the text controller, so only one controller reports each drag to the router.
    /// </remarks>
    private bool OnDragAccept(Gtk.DropTarget sender, Gtk.DropTarget.AcceptSignalArgs args)
    {
        var formats = args.Drop?.GetFormats();
        if (formats is null)
        {
            return ReferenceEquals(sender, _textTarget);
        }

        try
        {
            var kind = ChooseKind(formats);
            var chosen = kind switch
            {
                DragKind.File => _fileTarget,
                DragKind.Image => _textureTarget,
                _ => _textTarget,
            };

            return ReferenceEquals(sender, chosen);
        }
        finally
        {
            formats.Dispose();
        }
    }

    /// <summary>Reports the drag crossing into the view, and what a drop there would do.</summary>
    private Gdk.DragAction OnDragEnter(Gtk.DropTarget sender, Gtk.DropTarget.EnterSignalArgs args)
    {
        try
        {
            var data = EnsureData(sender);
            if (data is null)
            {
                return Gdk.DragAction.Copy;
            }

            var point = new SKPoint((float)args.X, (float)args.Y);
            return ToAction(_router.DragEnter(
                point,
                data,
                AllowedEffects(sender),
                CurrentModifiers(sender)));
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
            return Gdk.DragAction.None;
        }
    }

    /// <summary>Reports the drag moving over the view, and what a drop there would do.</summary>
    private Gdk.DragAction OnDragMotion(Gtk.DropTarget sender, Gtk.DropTarget.MotionSignalArgs args)
    {
        try
        {
            var data = EnsureData(sender);
            if (data is null)
            {
                return Gdk.DragAction.Copy;
            }

            var point = new SKPoint((float)args.X, (float)args.Y);
            return ToAction(_router.DragOver(
                point,
                data,
                AllowedEffects(sender),
                CurrentModifiers(sender)));
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
            return Gdk.DragAction.None;
        }
    }

    /// <summary>Reports the drag leaving the view without being dropped.</summary>
    private void OnDragLeaveSignal(Gtk.DropTarget sender, EventArgs args)
    {
        if (_dragData is null)
        {
            return;
        }

        try
        {
            _router.DragLeave();
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
        }

        ReleaseData();
    }

    /// <summary>Routes the drop into the control tree.</summary>
    private bool OnDragDrop(Gtk.DropTarget sender, Gtk.DropTarget.DropSignalArgs args)
    {
        try
        {
            var data = EnsureData(sender);
            if (data is null)
            {
                return false;
            }

            var point = new SKPoint((float)args.X, (float)args.Y);
            var effect = _router.DragDrop(
                point,
                data,
                AllowedEffects(sender),
                CurrentModifiers(sender));

            return effect != DragDropEffects.None;
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
            return false;
        }
        finally
        {
            ReleaseData();
        }
    }

    private DataObject? EnsureData(Gtk.DropTarget sender)
    {
        var drop = sender.GetDrop() ?? sender.GetCurrentDrop();
        if (drop is null)
        {
            // During the drop signal the controller may already have detached the drop, so the
            // session built at enter still owns the handle the payload is read through.
            return _dragData;
        }

        var handle = drop.Handle.DangerousGetHandle();
        if (_dragData is not null && handle == _dropHandle)
        {
            return _dragData;
        }

        ReleaseData();

        if (handle == IntPtr.Zero)
        {
            return null;
        }

        var (hasFiles, hasImage, mimes) = ReadFormats(drop);
        if (mimes.Length == 0 && !hasFiles && !hasImage)
        {
            return null;
        }

        _dropHandle = handle;

        var token = DragDataConversions.DecodeUtf8(
            Gtk4Clipboard.ReadDropMime(handle, [DragDropSourceRegistry.GtkTokenMime]));
        if (DragDropSourceRegistry.TryResolve(token, out var live) && live is not null)
        {
            _dragData = live;
            _ownsData = false;
            return live;
        }

        _dragData = DataObject.FromSource(new Gtk4DragData(handle, hasFiles, hasImage, mimes));
        _ownsData = true;
        return _dragData;
    }

    private void ReleaseData()
    {
        var data = _dragData;
        var owned = _ownsData;
        _dragData = null;
        _dropHandle = IntPtr.Zero;
        _ownsData = false;
        if (owned)
        {
            data?.Release();
        }
    }

    private static (bool HasFiles, bool HasImage, string[] Mimes) ReadFormats(Gdk.Drop drop)
    {
        try
        {
            var formats = drop.GetFormats();
            if (formats is null)
            {
                return (false, false, []);
            }

            try
            {
                var mimes = formats.GetMimeTypes(out _) ?? [];
                var hasFiles =
                    formats.ContainGtype(Gdk.FileList.GetGType())
                    || formats.ContainMimeType("text/uri-list")
                    || formats.ContainMimeType("x-special/gnome-copied-files")
                    || formats.ContainMimeType("application/vnd.portal.filetransfer");
                var hasImage =
                    formats.ContainGtype(Gdk.Texture.GetGType())
                    || mimes.Any(IsImageMime);

                return (hasFiles, hasImage, mimes);
            }
            finally
            {
                formats.Dispose();
            }
        }
        catch (Exception)
        {
            return (false, false, []);
        }
    }

    private static DragKind ChooseKind(Gdk.ContentFormats formats)
    {
        var mimes = formats.GetMimeTypes(out _) ?? [];
        var hasFiles =
            formats.ContainGtype(Gdk.FileList.GetGType())
            || formats.ContainMimeType("text/uri-list")
            || formats.ContainMimeType("x-special/gnome-copied-files")
            || formats.ContainMimeType("application/vnd.portal.filetransfer");

        if (hasFiles)
        {
            return DragKind.File;
        }

        if (formats.ContainGtype(Gdk.Texture.GetGType()) || mimes.Any(IsImageMime))
        {
            return DragKind.Image;
        }

        return DragKind.Text;
    }

    private static DragDropEffects AllowedEffects(Gtk.DropTarget sender)
    {
        var drop = sender.GetDrop();
        var actions = drop?.GetActions() ?? Gdk.DragAction.None;
        if (actions == Gdk.DragAction.None)
        {
            actions = sender.GetActions();
        }

        var effects = DragDropEffects.None;
        if ((actions & Gdk.DragAction.Copy) != 0)
        {
            effects |= DragDropEffects.Copy;
        }

        if ((actions & Gdk.DragAction.Move) != 0)
        {
            effects |= DragDropEffects.Move;
        }

        if ((actions & Gdk.DragAction.Link) != 0)
        {
            effects |= DragDropEffects.Link;
        }

        return effects == DragDropEffects.None ? DragDropEffects.Copy | DragDropEffects.Move : effects;
    }

    /// <summary>Reads the modifier keys that are down right now, as the drag controller sees them.</summary>
    private static Modifiers CurrentModifiers(Gtk.DropTarget sender)
    {
        var state = sender.GetCurrentEventState();
        var modifiers = Modifiers.None;

        if ((state & Gdk.ModifierType.ShiftMask) != 0)
        {
            modifiers |= Modifiers.Shift;
        }

        if ((state & Gdk.ModifierType.ControlMask) != 0)
        {
            modifiers |= Modifiers.Control;
        }

        if ((state & Gdk.ModifierType.AltMask) != 0)
        {
            modifiers |= Modifiers.Alt;
        }

        return modifiers;
    }

    private static bool IsImageMime(string mime) =>
        ImageMimeTypes.Contains(mime, StringComparer.OrdinalIgnoreCase)
        || mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Translates the effect the UI accepted into the action GTK shows for it.</summary>
    private static Gdk.DragAction ToAction(DragDropEffects effect)
    {
        if (effect.HasFlag(DragDropEffects.Move))
        {
            return Gdk.DragAction.Move;
        }

        if (effect.HasFlag(DragDropEffects.Copy))
        {
            return Gdk.DragAction.Copy;
        }

        return effect.HasFlag(DragDropEffects.Link) ? Gdk.DragAction.Link : Gdk.DragAction.None;
    }

    private enum DragKind
    {
        File,
        Image,
        Text,
    }

    /// <summary>
    /// The lazy, GDK-backed source behind a GTK drag's <see cref="DataObject"/>.
    /// </summary>
    private sealed class Gtk4DragData : IDataObjectSource
    {
        private static readonly string[] TextMimeTypes = ["text/plain;charset=utf-8", "text/plain"];
        private static readonly string[] HtmlMimeTypes = ["text/html", "text/html;charset=utf-8"];
        private static readonly string[] RtfMimeTypes = ["text/rtf", "application/rtf"];
        private static readonly string[] FileListMimeTypes = ["text/uri-list", "x-special/gnome-copied-files"];

        private static readonly HashSet<string> MappedMimes = new(StringComparer.OrdinalIgnoreCase)
        {
            "text/plain;charset=utf-8",
            "text/plain",
            "text/html",
            "text/html;charset=utf-8",
            "text/rtf",
            "application/rtf",
            "text/uri-list",
            "x-special/gnome-copied-files",
            "application/vnd.portal.filetransfer",
            DragDropSourceRegistry.GtkTokenMime,
        };

        private readonly IntPtr _drop;
        private readonly HashSet<string> _mimes;
        private readonly Dictionary<DataFormat, string> _customMimes = [];
        private readonly List<DataFormat> _formats = [];

        public Gtk4DragData(IntPtr drop, bool hasFiles, bool hasImage, string[] mimes)
        {
            _drop = drop;
            _mimes = new HashSet<string>(mimes, StringComparer.OrdinalIgnoreCase);

            bool HasMime(string mime) => _mimes.Contains(mime);

            var text = TextMimeTypes.Any(HasMime);
            var html = HtmlMimeTypes.Any(HasMime);
            var rtf = RtfMimeTypes.Any(HasMime);
            var image = hasImage || _mimes.Any(IsImageMime);
            var files = hasFiles || FileListMimeTypes.Any(HasMime);
            var uris = files || _mimes.Any(m => m.Equals("text/uri-list", StringComparison.OrdinalIgnoreCase));

            Order(DataFormats.Text, text);
            Order(DataFormats.Html, html);
            Order(DataFormats.Rtf, rtf);
            Order(DataFormats.ImagePng, image);
            Order(DataFormats.FileDrop, files);
            Order(DataFormats.UriList, uris);

            foreach (var mime in mimes)
            {
                if (string.IsNullOrWhiteSpace(mime)
                    || !mime.Contains('/')
                    || MappedMimes.Contains(mime)
                    || IsImageMime(mime)
                    || TextMimeTypes.Contains(mime, StringComparer.OrdinalIgnoreCase)
                    || HtmlMimeTypes.Contains(mime, StringComparer.OrdinalIgnoreCase)
                    || RtfMimeTypes.Contains(mime, StringComparer.OrdinalIgnoreCase)
                    || FileListMimeTypes.Contains(mime, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var format = DataFormats.Custom(mime);
                _customMimes[format] = mime;
                Order(format, true);
            }
        }

        public IReadOnlyCollection<DataFormat> Formats => _formats;

        public object? Read(DataFormat format)
        {
            if (format == DataFormats.Text)
            {
                return ReadText(TextMimeTypes);
            }

            if (format == DataFormats.Html)
            {
                return DragDataConversions.HtmlFragment(ReadText(HtmlMimeTypes));
            }

            if (format == DataFormats.Rtf)
            {
                return ReadText(RtfMimeTypes);
            }

            if (format == DataFormats.ImagePng)
            {
                var bytes = Gtk4Clipboard.ReadDropMime(_drop, ImageMimeTypes);
                return DragDataConversions.NormalizeImagePng(bytes);
            }

            if (format == DataFormats.FileDrop)
            {
                var files = ReadFiles();
                return files.Length > 0 ? files : null;
            }

            if (format == DataFormats.UriList)
            {
                var text = Decode(Gtk4Clipboard.ReadDropMime(_drop, FileListMimeTypes));
                var uris = DragDataConversions.ParseUriList(text);
                if (uris.Length > 0)
                {
                    return uris;
                }

                var files = ReadFiles();
                if (files.Length > 0)
                {
                    return DragDataConversions.FileUrisFromPaths(files);
                }

                if (ReadText(TextMimeTypes) is { Length: > 0 } plain)
                {
                    var single = plain.Trim();
                    if (!single.Contains('\n') && Uri.TryCreate(single, UriKind.Absolute, out _))
                    {
                        return new[] { single };
                    }
                }

                return null;
            }

            if (_customMimes.TryGetValue(format, out var mime))
            {
                return Gtk4Clipboard.ReadDropMime(_drop, [mime]);
            }

            return null;
        }

        public void Dispose()
        {
        }

        private string? ReadText(string[] mimeTypes) =>
            Decode(Gtk4Clipboard.ReadDropMime(_drop, mimeTypes));

        private string[] ReadFiles()
        {
            var text = Decode(Gtk4Clipboard.ReadDropMime(_drop, FileListMimeTypes));
            var files = DragDataConversions.ParseFileList(text);
            if (files.Length > 0)
            {
                return files;
            }

            // Some file managers offer only the plain-text form of a file drag, one path per line.
            var plain = Decode(Gtk4Clipboard.ReadDropMime(_drop, TextMimeTypes));
            if (string.IsNullOrWhiteSpace(plain))
            {
                return [];
            }

            var paths = new List<string>();
            foreach (var line in plain.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (line.Length == 0)
                {
                    continue;
                }

                if (Uri.TryCreate(line, UriKind.Absolute, out var uri) && uri.IsFile)
                {
                    if (uri.LocalPath.Length > 0)
                    {
                        paths.Add(uri.LocalPath);
                    }
                }
                else if (Path.IsPathRooted(line))
                {
                    paths.Add(line);
                }
            }

            return [.. paths];
        }

        private static string? Decode(byte[]? data)
        {
            if (data is null || data.Length == 0)
            {
                return null;
            }

            return System.Text.Encoding.UTF8.GetString(data).TrimEnd('\0');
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
