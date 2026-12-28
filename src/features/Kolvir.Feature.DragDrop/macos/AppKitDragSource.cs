using System.Text;
using AppKit;
using CoreGraphics;
using Foundation;
using ObjCRuntime;
using SkiaSharp;
using Kolvir.Backend.AppKit;

namespace Kolvir.Feature.DragDrop;

/// <summary>Chooses the AppKit outbound platform adapter for feature common code.</summary>
internal static class PlatformDragDropSource
{
    internal static IDragDropSourcePlatform Instance { get; } = new AppKitDragSourcePlatform();
}

internal sealed class AppKitDragSourcePlatform : IDragDropSourcePlatform
{
    public bool TrySchedule(DragDropSourceSession session)
    {
        if (session.Window.Backend is not AppKitWindowBackend backend || backend.View is not { } view)
        {
            return false;
        }

        return view.TryQueueDragStart(theEvent => AppKitDragSource.Start(session, view, theEvent));
    }
}

/// <summary>Builds the pasteboard/dragging items and starts one AppKit dragging session.</summary>
internal static class AppKitDragSource
{
    private static AppKitDragSourceDelegate? s_active;

    private const string PlainTextType = "public.utf8-plain-text";
    private const string HtmlType = "public.html";
    private const string RtfType = "public.rtf";
    private const string PngType = "public.png";
    private const string FileUrlType = "public.file-url";
    private const string UrlType = "public.url";
    private const string UriListType = "text/uri-list";

    private static readonly byte[] TransparentPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    internal static void Start(
        DragDropSourceSession session,
        AppKitSkiaView view,
        NSEvent theEvent)
    {
        if (session.IsCompleted)
        {
            return;
        }

        if (session.Window.IsClosed
            || view.Window is null
            || !ReferenceEquals(session.Control.Window, session.Window))
        {
            session.CancelPending();
            return;
        }

        if (!session.TryBeginNativeStart())
        {
            return;
        }

        AppKitDragSourceDelegate? source = null;
        List<IDisposable>? resources = null;
        try
        {
            var built = BuildPasteboardItems(session);
            resources = built.Resources;
            if (built.Items.Count == 0)
            {
                DisposeResources(resources);
                session.Complete(DragDropEffects.None, canceled: true);
                return;
            }

            var (dragImage, width, height) = CreateDragImage(session.Options.DragImage);
            resources.Add(dragImage);

            var location = view.ConvertPointFromView(theEvent.LocationInWindow, null!);
            var hotspot = session.Options.DragImageHotspot;
            var draggingItems = new List<NSDraggingItem>(built.Items.Count);

            for (var index = 0; index < built.Items.Count; index++)
            {
                var draggingItem = new NSDraggingItem(built.Items[index]);
                var offset = index * 6f;
                var frame = new CGRect(
                    location.X - hotspot.X + offset,
                    location.Y - hotspot.Y - offset,
                    width,
                    height);
                draggingItem.SetDraggingFrame(frame, dragImage);
                draggingItems.Add(draggingItem);
            }

            source = new AppKitDragSourceDelegate(session, resources);
            s_active = source;
            var draggingSession = view.BeginDraggingSession(
                [.. draggingItems],
                theEvent,
                source);
            if (draggingSession is null)
            {
                ClearActive(source);
                DisposeResources(resources);
                session.Complete(DragDropEffects.None, canceled: true);
                return;
            }

            // AppKit owns the pointer for the whole dragging session, and the matching mouse-up may
            // never arrive. End the application's gesture now, exactly as the window-drag handoff does.
            view.NotifyPointerHandedOff();
        }
        catch (Exception ex)
        {
            if (source is not null)
            {
                ClearActive(source);
            }

            if (resources is not null)
            {
                DisposeResources(resources);
            }

            session.Complete(DragDropEffects.None, canceled: true, ex);
            Application.HandleNativeBoundary(ex);
        }
    }

    internal static void ClearActive(AppKitDragSourceDelegate source)
    {
        if (ReferenceEquals(s_active, source))
        {
            s_active = null;
        }
    }

    private static (List<NSPasteboardItem> Items, List<IDisposable> Resources) BuildPasteboardItems(
        DragDropSourceSession session)
    {
        var data = session.Data;
        var items = new List<NSPasteboardItem>();
        var resources = new List<IDisposable>();

        var primary = new NSPasteboardItem();
        items.Add(primary);

        if (data.GetText() is { Length: > 0 } text)
        {
            primary.SetStringForType(text, PlainTextType);
        }

        if (data.GetHtml() is { Length: > 0 } html)
        {
            primary.SetStringForType(html, HtmlType);
        }

        if (data.GetRtf() is { Length: > 0 } rtf)
        {
            SetBytes(primary, RtfType, Encoding.UTF8.GetBytes(rtf));
        }

        if (data.GetImagePng() is { Length: > 0 } png)
        {
            SetBytes(primary, PngType, png);
        }

        if (data.GetUris() is { Length: > 0 } uris)
        {
            primary.SetStringForType(uris[0], UrlType);
            SetBytes(primary, UriListType, DragSourceEncoders.EncodeUriList(uris));
        }

        foreach (var format in data.Formats)
        {
            if (format == DataFormats.Text
                || format == DataFormats.Html
                || format == DataFormats.Rtf
                || format == DataFormats.ImagePng
                || format == DataFormats.FileDrop
                || format == DataFormats.UriList
                || format == DataFormats.FilePromise)
            {
                continue;
            }

            if (data.GetBytes(format) is { Length: > 0 } bytes)
            {
                SetBytes(primary, format.Name, bytes);
            }
        }

        primary.SetStringForType(session.Token, DragDropSourceRegistry.MacTokenType);

        var files = data.GetFiles();
        if (files.Length > 0)
        {
            for (var index = 0; index < files.Length; index++)
            {
                var path = files[index];
                if (string.IsNullOrWhiteSpace(path))
                {
                    continue;
                }

                var item = index == 0 ? primary : new NSPasteboardItem();
                if (index > 0)
                {
                    items.Add(item);
                }

                using var url = NSUrl.CreateFileUrl(path);
                if (url?.AbsoluteString is { Length: > 0 } absolute)
                {
                    item.SetStringForType(absolute, FileUrlType);
                }
            }
        }

        return (items, resources);
    }

    private static void SetBytes(NSPasteboardItem item, string type, byte[] bytes)
    {
        using var data = NSData.FromArray(bytes);
        item.SetDataForType(data, type);
    }

    private static (NSImage Image, double Width, double Height) CreateDragImage(SKBitmap? bitmap)
    {
        if (bitmap is not null)
        {
            try
            {
                using var image = SKImage.FromBitmap(bitmap);
                using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
                if (encoded is not null)
                {
                    using var data = NSData.FromArray(encoded.ToArray());
                    var nsImage = new NSImage(data);
                    return (nsImage, Math.Max(bitmap.Width, 1), Math.Max(bitmap.Height, 1));
                }
            }
            catch (Exception)
            {
                // Fall back to the transparent placeholder below.
            }
        }

        using var fallback = NSData.FromArray(TransparentPng);
        return (new NSImage(fallback), 1, 1);
    }

    private static void DisposeResources(List<IDisposable> resources)
    {
        for (var index = resources.Count - 1; index >= 0; index--)
        {
            try
            {
                resources[index].Dispose();
            }
            catch (Exception)
            {
                // Best effort during teardown.
            }
        }
    }
}

/// <summary>Implements the AppKit dragging-source protocol for one session.</summary>
[Register("KolvirAppKitDragSource")]
internal sealed class AppKitDragSourceDelegate : NSObject, INSDraggingSource
{
    private readonly DragDropSourceSession _session;
    private readonly List<IDisposable> _resources;
    private bool _ended;

    internal AppKitDragSourceDelegate(DragDropSourceSession session, List<IDisposable> resources)
    {
        _session = session;
        _resources = resources;
    }

    [Export("draggingSourceOperationMaskForLocal:")]
    public NSDragOperation DraggingSourceOperationMaskForLocal(bool flag) =>
        ToOperation(_session.AllowedEffects);

    [Export("ignoreModifierKeysWhileDragging")]
    public bool IgnoreModifierKeysWhileDragging => false;

    [Export("namesOfPromisedFilesDroppedAtDestination:")]
    public string[] NamesOfPromisedFilesDroppedAtDestination(NSUrl dropDestination) => [];

    [Export("draggedImage:beganAt:")]
    public void DraggedImageBeganAt(NSImage image, CGPoint screenPoint)
    {
    }

    [Export("draggedImage:endedAt:operation:")]
    public void DraggedImageEndedAtOperation(NSImage image, CGPoint screenPoint, NSDragOperation operation) =>
        Complete(operation);

    [Export("draggedImage:movedTo:")]
    public void DraggedImageMovedTo(NSImage image, CGPoint screenPoint)
    {
    }

    [Export("draggedImage:endedAt:deposited:")]
    public void DraggedImageEndedAtDeposited(NSImage image, CGPoint screenPoint, bool deposited) =>
        Complete(deposited ? NSDragOperation.Copy : NSDragOperation.None);

    [Export("draggingSession:sourceOperationMaskForDraggingContext:")]
    public NSDragOperation DraggingSessionSourceOperationMaskForDraggingContext(
        NSDraggingSession session,
        NSDraggingContext context) =>
        ToOperation(_session.AllowedEffects);

    [Export("draggingSession:willBeginAtPoint:")]
    public void DraggingSessionWillBegin(NSDraggingSession session, CGPoint screenPoint)
    {
    }

    [Export("draggingSession:movedToPoint:")]
    public void DraggingSessionMoved(NSDraggingSession session, CGPoint screenPoint)
    {
        _session.GiveFeedback(_session.AllowedEffects, null, Modifiers.None);
        _session.QueryContinueDrag(false, Modifiers.None, _session.AllowedEffects);
    }

    [Export("draggingSession:endedAtPoint:operation:")]
    public void DraggingSessionEnded(NSDraggingSession session, CGPoint screenPoint, NSDragOperation operation) =>
        Complete(operation);

    [Export("ignoreModifierKeysForDraggingSession:")]
    public bool IgnoreModifierKeysForDraggingSession(NSDraggingSession session) => false;

    private void Complete(NSDragOperation operation)
    {
        if (_ended)
        {
            return;
        }

        _ended = true;
        AppKitDragSource.ClearActive(this);

        var effect = FromOperation(operation) & _session.AllowedEffects;
        _session.Complete(effect, canceled: effect == DragDropEffects.None);

        for (var index = _resources.Count - 1; index >= 0; index--)
        {
            try
            {
                _resources[index].Dispose();
            }
            catch (Exception)
            {
                // AppKit may already have released the resource with the session.
            }
        }
    }

    private static NSDragOperation ToOperation(DragDropEffects effect)
    {
        var operation = NSDragOperation.None;
        if ((effect & DragDropEffects.Copy) != 0)
        {
            operation |= NSDragOperation.Copy;
        }

        if ((effect & DragDropEffects.Move) != 0)
        {
            operation |= NSDragOperation.Move;
        }

        if ((effect & DragDropEffects.Link) != 0)
        {
            operation |= NSDragOperation.Link;
        }

        return operation;
    }

    private static DragDropEffects FromOperation(NSDragOperation operation)
    {
        var effect = DragDropEffects.None;
        if ((operation & NSDragOperation.Copy) != 0)
        {
            effect |= DragDropEffects.Copy;
        }

        if ((operation & NSDragOperation.Move) != 0)
        {
            effect |= DragDropEffects.Move;
        }

        if ((operation & NSDragOperation.Link) != 0)
        {
            effect |= DragDropEffects.Link;
        }

        return effect;
    }
}
