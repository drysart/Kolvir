using System.Text;
using Gdk;
using GLib;
using Kolvir.Backend.Gtk4;

namespace Kolvir.Feature.DragDrop;

/// <summary>Chooses the GTK4 outbound platform adapter for feature common code.</summary>
internal static class PlatformDragDropSource
{
    internal static IDragDropSourcePlatform Instance { get; } = new Gtk4DragSourcePlatform();
}

internal sealed class Gtk4DragSourcePlatform : IDragDropSourcePlatform
{
    public bool TrySchedule(DragDropSourceSession session)
    {
        if (session.Window.Backend is not Gtk4WindowBackend backend || backend.View is not { } view)
        {
            return false;
        }

        return view.TryQueueDragStart(context => Gtk4DragSource.Start(session, view, context));
    }
}

/// <summary>Builds GDK content providers and starts one explicit GTK4 drag operation.</summary>
internal static class Gtk4DragSource
{
    private static DragState? s_active;

    internal static void Start(
        DragDropSourceSession session,
        Gtk4SkiaView view,
        Gtk4DragStartContext context)
    {
        if (session.IsCompleted)
        {
            return;
        }

        if (session.Window.IsClosed
            || !ReferenceEquals(session.Control.Window, session.Window))
        {
            session.CancelPending();
            return;
        }

        if (!session.TryBeginNativeStart())
        {
            return;
        }

        ContentProvider? provider = null;
        try
        {
            provider = BuildProvider(session);
            if (provider is null)
            {
                session.Complete(DragDropEffects.None, canceled: true);
                return;
            }

            var hotspot = session.Options.DragImageHotspot;
            var drag = Gdk.Drag.Begin(
                context.Surface,
                context.Device,
                provider,
                ToAction(session.AllowedEffects),
                hotspot.X,
                hotspot.Y);
            if (drag is null)
            {
                provider.Dispose();
                session.Complete(DragDropEffects.None, canceled: true);
                return;
            }

            var state = new DragState(session, view, provider, drag);
            s_active = state;
            drag.OnDndFinished += state.OnDndFinished;
            drag.OnCancel += state.OnCancel;
            drag.OnDropPerformed += state.OnDropPerformed;

            // From here GDK owns the pointer; reset the click gesture so no pairless release
            // is routed into the host when the drag finishes.
            view.ReleasePressForDrag();
        }
        catch (Exception ex)
        {
            provider?.Dispose();
            session.Complete(DragDropEffects.None, canceled: true, ex);
            Application.HandleNativeBoundary(ex);
        }
    }

    private static ContentProvider? BuildProvider(DragDropSourceSession session)
    {
        var data = session.Data;
        var providers = new List<IntPtr>();

        void Add(string mime, byte[]? bytes)
        {
            if (bytes is null || bytes.Length == 0 || !mime.Contains('/'))
            {
                return;
            }

            using var nativeBytes = Bytes.New(bytes);
            var provider = Gtk4Clipboard.CreateContentProviderForBytes(
                mime,
                nativeBytes.Handle.DangerousGetHandle());
            if (provider != 0)
            {
                providers.Add(provider);
            }
        }

        if (data.GetText() is { Length: > 0 } text)
        {
            Add("text/plain;charset=utf-8", Encoding.UTF8.GetBytes(text));
        }

        if (data.GetHtml() is { Length: > 0 } html)
        {
            Add("text/html", Encoding.UTF8.GetBytes(html));
        }

        if (data.GetRtf() is { Length: > 0 } rtf)
        {
            var bytes = Encoding.UTF8.GetBytes(rtf);
            Add("text/rtf", bytes);
            Add("application/rtf", bytes);
        }

        if (data.GetImagePng() is { Length: > 0 } png)
        {
            Add("image/png", png);
        }

        var files = data.GetFiles();
        if (files.Length > 0)
        {
            Add("text/uri-list", ClipboardFileList.Encode(files));
            Add("x-special/gnome-copied-files", ClipboardFileList.EncodeGnomeCopiedFiles(files));
        }

        if (data.GetUris() is { Length: > 0 } uris)
        {
            Add("text/uri-list", DragSourceEncoders.EncodeUriList(uris));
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

            Add(format.Name, data.GetBytes(format));
        }

        Add(DragDropSourceRegistry.GtkTokenMime, Encoding.UTF8.GetBytes(session.Token));

        if (providers.Count == 0)
        {
            return null;
        }

        var root = providers.Count == 1
            ? providers[0]
            : Gtk4Clipboard.CreateContentProviderUnion([.. providers], (nuint)providers.Count);

        if (root == 0)
        {
            foreach (var provider in providers)
            {
                Gtk4Clipboard.UnrefObject(provider);
            }

            return null;
        }

        return ContentProvider.NewFromPointer(root, ownsHandle: true);
    }

    private static DragAction ToAction(DragDropEffects effect)
    {
        var actions = DragAction.None;
        if ((effect & DragDropEffects.Copy) != 0)
        {
            actions |= DragAction.Copy;
        }

        if ((effect & DragDropEffects.Move) != 0)
        {
            actions |= DragAction.Move;
        }

        if ((effect & DragDropEffects.Link) != 0)
        {
            actions |= DragAction.Link;
        }

        return actions;
    }

    private static DragDropEffects FromAction(DragAction action)
    {
        var effect = DragDropEffects.None;
        if ((action & DragAction.Copy) != 0)
        {
            effect |= DragDropEffects.Copy;
        }

        if ((action & DragAction.Move) != 0)
        {
            effect |= DragDropEffects.Move;
        }

        if ((action & DragAction.Link) != 0)
        {
            effect |= DragDropEffects.Link;
        }

        return effect;
    }

    private sealed class DragState
    {
        private readonly DragDropSourceSession _session;
        private readonly Gtk4SkiaView _view;
        private readonly ContentProvider _provider;
        private readonly Gdk.Drag _drag;
        private DragAction _lastAction;
        private bool _completed;

        public DragState(
            DragDropSourceSession session,
            Gtk4SkiaView view,
            ContentProvider provider,
            Gdk.Drag drag)
        {
            _session = session;
            _view = view;
            _provider = provider;
            _drag = drag;
        }

        public void OnDropPerformed(Gdk.Drag sender, EventArgs args)
        {
            try
            {
                _lastAction = sender.SelectedAction;
            }
            catch (Exception)
            {
                // The drag may already be tearing down.
            }
        }

        public void OnDndFinished(Gdk.Drag sender, EventArgs args)
        {
            DragAction action;
            try
            {
                action = sender.SelectedAction;
            }
            catch (Exception)
            {
                action = _lastAction;
            }

            var effect = FromAction(action) & _session.AllowedEffects;
            Complete(effect, canceled: effect == DragDropEffects.None);
        }

        public void OnCancel(Gdk.Drag sender, Gdk.Drag.CancelSignalArgs args) =>
            Complete(DragDropEffects.None, canceled: true);

        private void Complete(DragDropEffects effect, bool canceled)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            if (ReferenceEquals(s_active, this))
            {
                s_active = null;
            }

            try
            {
                _drag.OnDndFinished -= OnDndFinished;
                _drag.OnCancel -= OnCancel;
                _drag.OnDropPerformed -= OnDropPerformed;
            }
            catch (Exception)
            {
                // Signal teardown is best effort.
            }

            _session.Complete(effect, canceled);
            _provider.Dispose();
        }
    }
}
