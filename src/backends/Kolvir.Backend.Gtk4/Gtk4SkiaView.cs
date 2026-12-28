using System.Text;
using SkiaSharp;

namespace Kolvir.Backend.Gtk4;

/// <summary>
/// The GTK4 host widget for the Kolvir library. It owns an <see cref="UiHost"/>, presents
/// the control tree with SkiaSharp either through a <see cref="Gtk.GLArea"/> or through a
/// premultiplied BGRA bitmap shown by a <see cref="Gtk.Picture"/>, and forwards mouse and keyboard
/// input from GTK's event controllers. This is the counterpart of the Win32 host and of the AppKit
/// view: same duties, different native API.
/// </summary>
/// <remarks>
/// <para>
/// The accelerated path is the one described in dev-docs/DEVELOPER-GUIDE.md, "Hardware acceleration (Linux)": a
/// <see cref="Gtk.GLArea"/> whose context GTK already has current when it emits the render signal,
/// Skia's GLES interface assembled over <c>eglGetProcAddress</c>, a retained offscreen surface that
/// the control tree paints its damage into, and one Skia blit onto the area's own framebuffer. The
/// CPU texture below is what a window falls back to, and what a window that did not ask for
/// acceleration uses from the start.
/// </para>
/// <para>
/// The frame is handed to GTK as a <see cref="Gdk.MemoryTexture"/> rather than painted into the
/// Cairo context of a <see cref="Gtk.DrawingArea"/>. GTK4 gives a drawing area a Cairo recording
/// surface, so compositing a bitmap into it means using the bitmap as a Cairo source, and Cairo
/// answers a mutable source with a full size snapshot. GTK keeps the render nodes those snapshots
/// end up in, so every repaint leaked one frame buffer. A texture copies its pixels once, on
/// construction, and owns the copy - which is also what lets the Skia surface be resized without
/// leaving the renderer pointing at freed memory.
/// </para>
/// <para>
/// The picture and a transparent <see cref="Gtk.DrawingArea"/> share one cell of a
/// <see cref="Gtk.Grid"/>. The drawing area is what reports the widget's size and scale factor and
/// what receives input, and its draw function is also what paints the frame; the picture is added
/// first so that the area stays on top of it for input. A grid snapshots its children in the order
/// they were added, so the picture is snapshotted before the area paints, and setting a paintable
/// queues a resize as well - either one alone leaves the picture holding the frame from before
/// when GTK reaches it in that pass. The view therefore asks for one more pass once the frame is
/// painted; see <see cref="SchedulePicturePass"/>. A window paints often enough for that to go
/// unnoticed, but a popover paints only when something asks it to, so without the extra pass a
/// popup kept showing its first, empty frame until the pointer moved over it.
/// </para>
/// <para>
/// The view does not run a timer. Time based behaviour is the business of whichever control needs
/// it: a control that animates owns an <see cref="Timer"/> and only runs it while it matters.
/// </para>
/// </remarks>
public sealed class Gtk4SkiaView : IDisposable
{
    private Action<object>? _metricsChanged;
    /// <summary>
    /// A control that invalidates while it is being painted would otherwise keep the drawing area
    /// permanently dirty, so repaints requested during a paint are deferred and capped.
    /// </summary>
    private const int MaxDeferredRepaints = 8;

    private const long MemoryReportIntervalMs = 5000;

    /// <summary>Set <c>KOLVIR_DEBUG=1</c> to trace host work to stderr, which helps on odd setups.</summary>
    private static readonly bool DebugTrace =
        Environment.GetEnvironmentVariable("KOLVIR_DEBUG") is "1" or "true";

    internal string DebugTag { get; set; } = "window";

    private readonly Gtk.Grid _root;
    private readonly Gtk.DrawingArea _area;
    private readonly Gtk.Picture _picture;
    private readonly Gtk.GLArea? _glArea;
    private readonly Gtk.IMContext _im;
    private readonly GLib.SourceFunc _redrawIdle;
    private readonly GLib.SourceFunc _pictureIdle;
    private readonly GLib.SourceFunc _notifyMetrics;
    private readonly GLib.SourceFunc _presentationSwap;

    private Gtk4GlSurface? _gl;
    private bool _glUnavailable;
    private bool _presentationSwapPending;
    private bool _gfxDecided;
    private Action<object>? _graphicsPathChanged;
    private string _gfxReason;

    private SKSurface? _frame;
    private IntPtr _framePixels;
    private int _frameWidth;
    private int _frameHeight;
    private int _frameStride;

    private int _width;
    private int _height;
    private int _scale;

    private int _metricsWidth;
    private int _metricsHeight;
    private int _metricsScale;

    /// <summary>True while the input method has told the host about uncommitted text.</summary>
    private bool _composing;

    /// <summary>
    /// The key currently held, so a press GTK does not label as a repeat can be recognised as one.
    /// GTK4's key signal carries no repeat flag at all, so the browser-level auto-repeat is
    /// indistinguishable from a fresh press; see <see cref="Gtk4KeyRepeat"/>.
    /// </summary>
    private Gtk4KeyRepeat _keyRepeat;

    /// <summary>
    /// The emoji chooser, created on first use and parented to the drawing area. A custom-drawn
    /// widget gets none of the emoji affordances GTK gives its own editable widgets.
    /// </summary>
    private Gtk.EmojiChooser? _emojiChooser;

    /// <summary>
    /// The action group that holds the emoji action. Kept alive here: the activation closure belongs
    /// to this view, and the drawing area only references the group by name.
    /// </summary>
    private Gio.SimpleActionGroup? _emojiActions;

    private bool _inDraw;
    private bool _redrawPending;
    private bool _picturePassPending;
    private bool _metricsPending;
    private int _deferredRepaints;
    private bool _disposed;

    /// <summary>True while a pointer press/move callback is dispatching into the host.</summary>
    private bool _inDragGesture;

    /// <summary>An outbound drag waiting to start at the tail of the current GTK input callback.</summary>
    private PendingDragStart? _pendingDragStart;

    /// <summary>
    /// The last pointer position GTK reported. The scroll signal carries a delta but no position,
    /// so the wheel has to be routed to wherever the pointer was last seen.
    /// </summary>
    private SKPoint _pointer;

    /// <summary>
    /// The press currently in flight, which is the only moment a window drag can be started.
    /// </summary>
    /// <remarks>
    /// GDK4 exposes no event serial, so <c>begin_move</c> works from GDK's own implicit grab and does
    /// nothing at all outside a real press. Caching the press lets the backend start a drag from the
    /// application's own mouse-down, where the grab is live, without the application knowing anything
    /// about devices or timestamps.
    /// </remarks>
    internal PressRecord? LastPress { get; private set; }

    /// <summary>
    /// The click gesture every press arrives through, kept so a press the compositor takes can be
    /// cancelled at the handoff.
    /// </summary>
    private Gtk.GestureClick? _click;

    private long _frames;
    private long _reportedAt;
    private long _reportedFrames;

    /// <summary>
    /// Creates the host widget on the CPU path, for a window that did not ask for acceleration.
    /// </summary>
    /// <param name="host">The control tree to paint.</param>
    public Gtk4SkiaView(UiHost host)
        : this(host, false)
    {
    }

    /// <summary>
    /// Creates the host widget, choosing at creation whether the window may present through a
    /// <see cref="Gtk.GLArea"/> instead of the CPU texture.
    /// </summary>
    /// <param name="host">The control tree to paint.</param>
    /// <param name="hardwareAcceleration">
    /// True to try the GL seam. The attempt is made on the first render pass and any failure leaves
    /// the view on the CPU path, so this only decides whether it is tried at all.
    /// </param>
    internal Gtk4SkiaView(UiHost host, bool hardwareAcceleration)
    {
        Host = host;
        _gfxReason = hardwareAcceleration ? "cpu (not created)" : "cpu (disabled)";

        if (!hardwareAcceleration)
        {
            _glUnavailable = true;
            _gfxDecided = true;
        }

        // The delegates must stay rooted for as long as GLib may call them.
        _redrawIdle = OnRedrawIdle;
        _pictureIdle = OnPictureIdle;
        _notifyMetrics = OnNotifyMetrics;
        _presentationSwap = OnPresentationSwap;

        _area = Gtk.DrawingArea.New();
        _area.SetHexpand(true);
        _area.SetVexpand(true);
        _area.SetFocusable(true);
        _area.SetCanFocus(true);
        _area.SetDrawFunc(OnDraw);

        _picture = Gtk.Picture.New();
        _picture.SetHexpand(true);
        _picture.SetVexpand(true);
        _picture.SetHalign(Gtk.Align.Fill);
        _picture.SetValign(Gtk.Align.Fill);
        _picture.SetContentFit(Gtk.ContentFit.Fill);
        _picture.SetCanShrink(true);
        _picture.SetFocusable(false);
        _picture.SetCanFocus(false);

        _root = Gtk.Grid.New();
        _root.SetHexpand(true);
        _root.SetVexpand(true);

        // The GL area goes in first, so every other child is drawn over it: the picture keeps
        // showing the CPU frame while the GL seam proves itself, and the drawing area stays on top
        // for input exactly as it did before. GTK still snapshots - and so still renders - an area
        // that an opaque sibling covers, which is what lets the seam come up underneath the frame
        // the user is already looking at instead of showing an empty window while it tries.
        //
        // It is built even for a window that did not ask for acceleration, because a switch made while
        // the window runs has to be able to turn it on. A hidden widget is never realized, so a window
        // on the CPU path pays nothing for it until it is shown.
        _glArea = Gtk.GLArea.New();
        _glArea.SetHexpand(true);
        _glArea.SetVexpand(true);
        _glArea.SetHasDepthBuffer(false);
        _glArea.SetHasStencilBuffer(true);
        _glArea.OnRender += OnGlRender;
        _glArea.OnUnrealize += OnGlAreaUnrealize;
        _glArea.SetVisible(!_glUnavailable);
        _root.Attach(_glArea, 0, 0, 1, 1);

        // The picture goes in before the drawing area so that the area, which receives input, stays
        // on top of it.
        _root.Attach(_picture, 0, 0, 1, 1);
        _root.Attach(_area, 0, 0, 1, 1);

        Host.AddInvalidatedHandler(OnHostInvalidated);
        Host.AddCursorChangedHandler(OnHostCursorChanged);
        Theme.AddChangedHandler(OnThemeChanged);

        // The input method drives the same text path a keystroke does: it decides whether a key is a
        // composition step or ordinary text, and answers with preedit signals or a commit. The
        // multicontext is the object that selects an implementation from GTK_IM_MODULE and falls back
        // to the simple context; Gtk.IMContext is only its base class.
        _im = Gtk.IMMulticontext.New();
        _im.SetClientWidget(_area);

        // A drawing area is not a GtkEntry, so this is stated rather than inherited. The simplest
        // context honours it by reporting the preedit for us to draw instead of showing none.
        _im.SetUsePreedit(true);
        _im.OnCommit += OnImCommit;
        _im.OnPreeditStart += OnImPreeditStart;
        _im.OnPreeditChanged += OnImPreeditChanged;
        _im.OnPreeditEnd += OnImPreeditEnd;

        AttachInput();
    }

    /// <summary>
    /// What this view is presenting with, for a one-line diagnostic: <c>gl</c> when the GL seam is
    /// live, or <c>cpu (...)</c> naming the step that put it there.
    /// </summary>
    internal string GraphicsPath => _gl is not null ? "gl" : _gfxReason;

    /// <summary>The GL vendor and renderer when <see cref="GraphicsPath"/> is <c>gl</c>, else null.</summary>
    internal string? GraphicsRenderer => _gl?.Renderer;

    /// <summary>
    /// Makes this view draw with <paramref name="option"/> from now on.
    /// </summary>
    /// <param name="option">The choice, already known to be one this machine offers.</param>
    /// <param name="reason">One sentence saying what happened. Never null.</param>
    /// <returns>True when the view is drawing with <paramref name="option"/> afterwards.</returns>
    /// <remarks>
    /// macOS and Windows rebuild something native here; GTK does not have to. Both tiers are already
    /// children of the same grid - the <see cref="Gtk.GLArea"/> and the picture the CPU path draws
    /// into - and which one is on top is a visibility flip the presentation swap already performs. So a
    /// switch drops one Skia surface and builds the other, and the window, its controls and their state
    /// are untouched. There is no transition to hide for the same reason: no window is shown again.
    /// </remarks>
    internal bool TrySwitchAcceleration(GpuAccelerationOption option, out string reason)
    {
        ArgumentNullException.ThrowIfNull(option);

        if (option.Kind == GpuAccelerationKind.Cpu)
        {
            // The same path a failed seam takes, so the picture, the full repaint and the swap back are
            // the ones every other fallback already uses.
            DropToCpu("cpu (chosen)");
            reason = "Now drawing on the CPU path.";
            return true;
        }

        if (option.Kind != GpuAccelerationKind.OpenGl)
        {
            reason = $"{option.Name} cannot draw this window on Linux.";
            return false;
        }

        if (_glArea is null)
        {
            reason = "This window has no GL area to draw through.";
            return false;
        }

        _glUnavailable = false;
        _gfxReason = "cpu (gl not up yet)";

        // Shown from here on: the swap makes the area visible and asks it for a frame, which is what
        // realizes it when the window had been on the CPU path.
        SchedulePresentationSwap();

        var width = _area.GetWidth();
        var height = _area.GetHeight();
        var scale = Math.Max(_area.ScaleFactor, 1);

        if (!_glArea.GetRealized() || width <= 0 || height <= 0)
        {
            // A context cannot be made on a widget that has never been realized, so this window answers
            // optimistically and the seam reports what really happened when it comes up on its first
            // frame - the same way a window that had not been sized yet reports on its first paint.
            _glArea.QueueRender();
            reason = "Switching to OpenGL; the next frame reports what it built.";
            return true;
        }

        _glArea.MakeCurrent();

        // A surface cannot be replaced in place: the old one owns GPU resources that have to be given
        // back while the context it was made on is still current, which it is right now.
        _gl?.Dispose();
        _gl = null;

        TryCreateGl(_glArea, width, height, scale);

        if (_gl is null)
        {
            // The window stays on the CPU path: the seam has already put the picture back and asked for
            // a full frame, so the only thing left to say is why.
            reason = $"Fell back to the CPU path: {_gfxReason}.";
            return false;
        }

        reason = $"Now drawing with OpenGL: {_gl.Renderer}.";
        return true;
    }

    /// <summary>
    /// Adds a handler that runs when <see cref="GraphicsPath"/> stops saying "not decided". The GL
    /// seam is chosen on the first render pass rather than when the window is created, so this is
    /// how a caller learns the outcome; a view that already knows it - because acceleration was
    /// never asked for - runs the handler immediately.
    /// </summary>
    internal IDisposable AddGraphicsPathChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        // Answering now is not instead of listening: a view that has already decided still reports
        // every change after it, and a caller that attaches late - which a window starting on the CPU
        // path does, because that decision is made on its first frame - would otherwise hear the first
        // answer and nothing that comes after it.
        if (_gfxDecided)
        {
            handler(this);
        }

        _graphicsPathChanged += handler;

        return new HandlerToken<Action<object>>(RemoveGraphicsPathChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddGraphicsPathChangedHandler"/> added.</summary>
    internal void RemoveGraphicsPathChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _graphicsPathChanged -= handler;
    }

    private void MarkGraphicsPathDecided()
    {
        // Every change, not just the first: a switch made while the window runs moves the path as well,
        // and whatever is showing the answer in a settings list has to hear about that one too.
        _gfxDecided = true;
        _graphicsPathChanged?.Invoke(this);
    }

    /// <summary>Adds a handler that runs after a paint when the widget's size or scale factor changed.</summary>
    public IDisposable AddMetricsChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _metricsChanged += handler;
        return new HandlerToken<Action<object>>(RemoveMetricsChangedHandler, handler);
    }

    /// <summary>Removes a handler that <see cref="AddMetricsChangedHandler"/> added.</summary>
    public void RemoveMetricsChangedHandler(Action<object> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _metricsChanged -= handler;
    }

    /// <summary>The GTK widget that shows the UI tree.</summary>
    public Gtk.Widget Widget => _root;

    /// <summary>The platform independent UI host.</summary>
    public UiHost Host { get; }

    /// <summary>The drawing area input arrives on, which is where a controller has to be added.</summary>
    public Gtk.DrawingArea InputArea => _area;

    /// <summary>The widget's width in logical pixels.</summary>
    public int Width => _metricsWidth > 0 ? _metricsWidth : _area.GetWidth();

    /// <summary>The widget's height in logical pixels.</summary>
    public int Height => _metricsHeight > 0 ? _metricsHeight : _area.GetHeight();

    /// <summary>The integer device pixel ratio GTK reports for the widget's monitor.</summary>
    public int ScaleFactor
    {
        get
        {
            try
            {
                return Math.Max(_area.ScaleFactor, 1);
            }
            catch (Exception)
            {
                return 1;
            }
        }
    }

    /// <summary>Gives the drawing area keyboard focus, which is how key events reach the host.</summary>
    public void Focus() => _area.GrabFocus();

    /// <summary>
    /// Paints the tree now, at a size the widget is about to be allocated, and hands the frame to
    /// the picture before returning.
    /// </summary>
    /// <param name="width">Width in logical pixels.</param>
    /// <param name="height">Height in logical pixels.</param>
    /// <returns>True when a frame was painted.</returns>
    /// <remarks>
    /// A popup changes size while it is up, and GTK applies that geometry in its next layout pass
    /// while a frame produced by the draw signal only reaches the picture one idle later. The pass
    /// therefore runs with the picture still holding the previous frame, and a picture that fills
    /// its allocation stretches that frame across the new size - which reads as the popup jumping
    /// and stretching when a submenu opens. Painting before the pass means the pass already has the
    /// frame for the new size.
    /// </remarks>
    public bool PaintNow(int width, int height)
    {
        if (_disposed || _inDraw || width <= 0 || height <= 0)
        {
            return false;
        }

        var scale = ScaleFactor;

        _width = width;
        _height = height;
        _scale = scale;

        Host.SetClientSize(width, height);
        PaintFrame(width, height, scale);

        return true;
    }

    /// <summary>Called periodically by the application backend; only reports under KOLVIR_DEBUG.</summary>
    public void ReportStatistics()
    {
        if (!DebugTrace)
        {
            return;
        }

        var now = Environment.TickCount64;
        _frames++;

        if (_reportedAt == 0)
        {
            _reportedAt = now;
            _reportedFrames = _frames;
            return;
        }

        if (now - _reportedAt < MemoryReportIntervalMs)
        {
            return;
        }

        var seconds = (now - _reportedAt) / 1000.0;
        var frames = _frames - _reportedFrames;
        var kib = (long)_width * _height * _scale * _scale * 4 / 1024;

        Console.Error.WriteLine(
            $"[kolvir] gtk4 view {_width}x{_height}@{_scale} {frames / seconds:F1} fps, buffer {kib} KiB");

        _reportedAt = now;
        _reportedFrames = _frames;
    }

    /// <summary>
    /// Drops the handlers the view registered with the host and the theme, then releases the frame
    /// texture and the GL surface. Calling it again does nothing.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _pendingDragStart = null;

        Theme.RemoveChangedHandler(OnThemeChanged);
        Host.RemoveInvalidatedHandler(OnHostInvalidated);
        Host.RemoveCursorChangedHandler(OnHostCursorChanged);

        _picture.SetPaintable(null);
        _frame?.Dispose();
        _frame = null;
        _framePixels = IntPtr.Zero;

        _im.OnCommit -= OnImCommit;
        _im.OnPreeditStart -= OnImPreeditStart;
        _im.OnPreeditChanged -= OnImPreeditChanged;
        _im.OnPreeditEnd -= OnImPreeditEnd;
        _im.Dispose();

        // The chooser is parented to the area, so it has to be taken out of it before it is released;
        // its closed handler tolerates being called on the way out.
        if (_emojiChooser is { } chooser)
        {
            _emojiChooser = null;
            chooser.Unparent();
            chooser.Dispose();
        }

        if (_emojiActions is { } emojiActions)
        {
            _emojiActions = null;
            _area.InsertActionGroup("emoji", null);
            emojiActions.Dispose();
        }

        _gl?.Dispose();
        _gl = null;
        _glUnavailable = true;
    }

    private void OnDraw(Gtk.DrawingArea area, Cairo.Context cr, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        _inDraw = true;

        try
        {
            Host.SetClientSize(width, height);

            var scale = Math.Max(area.ScaleFactor, 1);

            _width = width;
            _height = height;
            _scale = scale;

            // A GL area that never renders never reports its own failure through the render signal,
            // so this is where a machine whose compositor refused a context is noticed: the
            // drawing area is snapshotted in the same pass either way.
            if (_gl is null && !_glUnavailable && _glArea is { } candidate && candidate.GetError() is { } error)
            {
                DropToCpu($"cpu (gl area: {error.Message ?? "unknown"})");
            }

            if (_gl is null)
            {
                Trace($"{DebugTag} draw {width}x{height} at {scale}x");
                PaintFrame(width, height, scale);
            }

            ReportMetrics(width, height, scale);
        }
        finally
        {
            _inDraw = false;
            _deferredRepaints = 0;
        }
    }

    /// <summary>
    /// The GL seam's frame: GTK calls this with the area's own framebuffer bound, so this is where
    /// every GL operation for a window happens - creation, paint, blit and flush.
    /// </summary>
    /// <returns>True, so GTK treats the framebuffer as fully painted by the handler.</returns>
    private bool OnGlRender(Gtk.GLArea sender, Gtk.GLArea.RenderSignalArgs args)
    {
        if (_disposed)
        {
            return true;
        }

        // GTK does not re-enter a render, and doing so would paint the same frame twice.
        if (_inDraw)
        {
            return true;
        }

        _inDraw = true;

        try
        {
            var width = _area.GetWidth();
            var height = _area.GetHeight();

            if (width <= 0 || height <= 0)
            {
                return true;
            }

            var scale = Math.Max(_area.ScaleFactor, 1);

            sender.MakeCurrent();

            // Before Skia creates or binds anything: creating a texture surface leaves one of
            // Skia's framebuffers bound, and the target has to name GTK's.
            _gl?.CaptureFrameState();

            if (_gl is null)
            {
                if (_glUnavailable)
                {
                    return true;
                }

                TryCreateGl(sender, width, height, scale);

                if (_gl is null)
                {
                    return true;
                }
            }

            Host.SetClientSize(width, height);

            _width = width;
            _height = height;
            _scale = scale;

            DrawGl(width, height, scale);
            ReportMetrics(width, height, scale);
        }
        catch (Exception exception)
        {
            // A paint that throws must not escape the signal; the next frame is the CPU path.
            DropToCpu($"cpu (gl draw threw {exception.GetType().Name})");
        }
        finally
        {
            _inDraw = false;
            _deferredRepaints = 0;
        }

        return true;
    }

    /// <summary>
    /// Drops the GL stack when the area is unrealized, because its context is destroyed with it.
    /// </summary>
    private void OnGlAreaUnrealize(Gtk.Widget sender, EventArgs args) => DropGl("gl area unrealized");

    /// <summary>
    /// Drops the GL stack because the window's chrome is changing and its surface may change with it.
    /// </summary>
    /// <remarks>
    /// GTK rebuilds its client-side decoration around the title bar the window now has, and on some
    /// platforms that re-creates the surface the application draws into; the area reports an unrealize
    /// of its own on some of them and not on others, so this is asked for rather than waited for. The
    /// retained offscreen buffer belongs to the context, and the framebuffer it presents into is GTK's
    /// and goes with the surface: a frame that presents either afterwards is defined by nobody, which
    /// shows as a window that has vanished and then only repaints the pieces that happen to be damaged.
    /// Both are dropped here and the next frame builds them again - in full, because a buffer that has
    /// never held a frame has nothing to keep. The CPU picture takes over in the meantime, so the
    /// window keeps showing what it was showing.
    /// </remarks>
    internal void DropGlForChromeChange() => DropGl("chrome change");

    private void DropGl(string reason)
    {
        var gl = _gl;

        if (gl is null)
        {
            return;
        }

        _gl = null;

        // Nothing retained survives the context, so the host has to paint complete frames again.
        Host.PartialUpdates = false;

        Trace($"gfx: {reason}");

        // Releasing Skia's GPU resources wants the context current, which it is not while the area is
        // unrealized or its surface is changing, so the release waits for an idle that runs after it.
        GLib.Functions.IdleAdd(0, () =>
        {
            gl.Dispose();
            return false;
        });

        // The area stays the child on top: its next frame builds the context again and paints in full,
        // and until then GTK keeps showing the last frame it presented. Swapping to the CPU picture
        // here would show one that was never painted, which reads as a window that went blank.
        _glArea?.QueueRender();
    }

    /// <summary>
    /// Builds the GL stack on the first render pass, when the area finally has a context. A failure
    /// is remembered for the life of the window, exactly as the Win32 probe is, so a window that
    /// fell back does not retry a losing attempt on every frame.
    /// </summary>
    private void TryCreateGl(Gtk.GLArea area, int width, int height, int scale)
    {
        var gl = Gtk4GlSurface.TryCreate(area, width * scale, height * scale, out var reason);

        _gfxReason = reason;

        if (gl is null)
        {
            DropToCpu(reason);
            return;
        }

        _gl = gl;
        _glUnavailable = false;
        Gtk4GlTrace.Write($"gfx: {reason} ({gl.Renderer})");

        // The picture is still the child on top, so the swap that reveals the GL area is the next
        // thing that has to happen - after this pass, because the grid is being snapshotted now.
        SchedulePresentationSwap();
        MarkGraphicsPathDecided();
    }

    /// <summary>
    /// Presents one frame through GL. The retained tier paints only the host's damage into the
    /// persistent offscreen surface and blits the whole buffer; the direct tier paints the area's
    /// framebuffer in full, because GTK does not promise it still holds the previous frame.
    /// </summary>
    private void DrawGl(int width, int height, int scale)
    {
        var gl = _gl!;

        if (!gl.EnsureSize(width * scale, height * scale))
        {
            DropToCpu("cpu (gl surface invalid)");
            return;
        }

        // The retained buffer keeps the pixels between frames, so the host may paint the damaged
        // region alone. The CPU path rasterizes every frame into a reused buffer and clears what it
        // writes, so it must keep asking for complete frames.
        Host.PartialUpdates = gl.HasRetainedBuffer;

        if (gl.HasRetainedBuffer && gl.Surface is { } retained)
        {
            var damaged = Host.IsUpdatePending || gl.NeedsFullRepaint;

            if (Gtk4GlTrace.IsEnabled)
            {
                Gtk4GlTrace.Write(
                    $"frame {width}x{height}@{scale} retained damaged={damaged} full={gl.NeedsFullRepaint}");
            }

            if (damaged)
            {
                // The offscreen contents are undefined when it is created, and a resize or scale
                // change makes them so again; TakeNeedsFull is what forces that first frame full.
                Paint(retained, gl.TakeNeedsFull(), width, height, scale);
            }

            var result = gl.PresentRetained();

            if (result == Gtk4GlPresentResult.RetryDirect)
            {
                // The retained buffer failed mid-frame. Repaint this one frame against the area's
                // framebuffer and present it; the next frame stays on the direct tier.
                var retry = gl.PresentDirect(surface => Paint(surface, full: true, width, height, scale));

                if (retry == Gtk4GlPresentResult.Lost)
                {
                    DropToCpu("cpu (gl context lost)");
                }

                return;
            }

            if (result == Gtk4GlPresentResult.Lost)
            {
                DropToCpu("cpu (gl context lost)");
            }

            return;
        }

        // The direct tier has no retained contents, so every frame it serves is a full frame.
        var direct = gl.PresentDirect(surface => Paint(surface, full: true, width, height, scale));

        if (direct == Gtk4GlPresentResult.Lost)
        {
            DropToCpu("cpu (gl context lost)");
        }
    }

    /// <summary>Paints the control tree into a GL-backed surface at the widget's device resolution.</summary>
    private void Paint(SKSurface surface, bool full, int width, int height, int scale)
    {
        var canvas = surface.Canvas;
        canvas.Save();
        canvas.Scale(scale);
        canvas.ClipRect(SKRect.Create(0, 0, width, height));
        Host.Paint(canvas, full);
        canvas.Restore();
        canvas.Flush();
    }

    /// <summary>
    /// Abandons the GL seam and returns the view to the CPU texture for the rest of its life. The
    /// CPU buffer may never have been allocated, so the next frame builds it and paints in full.
    /// </summary>
    private void DropToCpu(string reason)
    {
        _gfxReason = reason;
        _glUnavailable = true;

        var gl = _gl;
        _gl = null;
        gl?.Dispose();

        Host.PartialUpdates = false;

        SchedulePresentationSwap();

        Trace($"gfx: {reason}");
        MarkGraphicsPathDecided();
    }

    /// <summary>
    /// Swaps which child is on top. The picture always exists, so the two tiers are a visibility
    /// flip: CPU while the GL seam is unproven or has failed, GL once it has painted.
    /// </summary>
    /// <remarks>
    /// It has to happen outside the pass that is running, because GTK is walking the grid's
    /// children while the decision is made, and changing a child's visibility under it is not
    /// safe. The swap also asks for the frame that shows its result, which is what makes the
    /// picture's first CPU frame reach the screen after a fallback.
    /// </remarks>
    private void SchedulePresentationSwap()
    {
        if (_presentationSwapPending || _disposed)
        {
            return;
        }

        _presentationSwapPending = true;
        GLib.Functions.IdleAdd(0, _presentationSwap);
    }

    private bool OnPresentationSwap()
    {
        _presentationSwapPending = false;

        if (_disposed)
        {
            return false;
        }

        var glLive = _gl is not null;

        _picture.SetVisible(!glLive);
        _glArea?.SetVisible(glLive || !_glUnavailable);

        if (glLive)
        {
            _glArea?.QueueRender();
        }
        else
        {
            _area.QueueDraw();
        }

        return false;
    }

    /// <summary>
    /// Rasterizes the control tree at the widget's device resolution and hands the result to GTK.
    /// </summary>
    private unsafe void PaintFrame(int width, int height, int scale)
    {
        var pixelWidth = width * scale;
        var pixelHeight = height * scale;

        if (!EnsureFrame(pixelWidth, pixelHeight))
        {
            return;
        }

        var canvas = _frame!.Canvas;
        canvas.Save();
        canvas.Scale(scale);
        canvas.ClipRect(SKRect.Create(0, 0, width, height));
        Host.Paint(canvas);
        canvas.Restore();
        canvas.Flush();

        // The bytes must own the pixels. NewStatic only aliases them, which makes the texture read
        // memory that EnsureFrame frees on the next size change, and GTK's renderer still holds the
        // previous frame's node while it renders the new one - a resize then faults inside the GL
        // upload. New copies into GLib's own memory, so a texture outlives the surface it came from.
        var pixels = new Span<byte>((void*)_framePixels, _frameStride * pixelHeight);
        var bytes = GLib.Bytes.New(pixels);
        var texture = Gdk.MemoryTexture.New(
            pixelWidth,
            pixelHeight,
            Gdk.MemoryFormat.B8g8r8a8Premultiplied,
            bytes,
            (nuint)_frameStride);

        _picture.SetPaintable(texture);

        SchedulePicturePass();

        texture.Dispose();
        bytes.Dispose();
    }

    /// <summary>
    /// Asks for the render pass that puts the frame just painted on screen.
    /// </summary>
    /// <remarks>
    /// GTK renders a widget from a render node it caches, and rebuilds that node only for a widget
    /// that has been asked to draw. The picture cannot draw this frame in the pass that produced it:
    /// setting a paintable queues a resize, so when GTK reaches the picture later in the same pass
    /// the picture still needs an allocation and GTK keeps the node it had before - which, the
    /// first time, is no node at all. A window paints often enough for the next pass to fix that
    /// unnoticed, but a popover paints only when something asks it to, so a popup stayed blank
    /// until the user happened to move the pointer over it.
    /// <para>
    /// The request has to be made from outside the pass, and it has to name a widget that is not
    /// already waiting to be drawn: queuing a draw on a widget that already is stops GTK from
    /// walking up to the surfaces above it, so no pass would be scheduled at all.
    /// </para>
    /// </remarks>
    private void SchedulePicturePass()
    {
        if (_picturePassPending || _disposed)
        {
            return;
        }

        _picturePassPending = true;
        GLib.Functions.IdleAdd(0, _pictureIdle);
    }

    private bool OnPictureIdle()
    {
        _picturePassPending = false;

        if (_disposed)
        {
            return false;
        }

        // The picture redraws itself, and the grid redraws so that it snapshots the picture again:
        // the node it cached holds the picture's previous node, not the one about to be built.
        _picture.QueueDraw();
        _root.QueueDraw();

        return false;
    }

    /// <summary>Allocates or reallocates the Skia surface that backs the picture, if needed.</summary>
    private bool EnsureFrame(int pixelWidth, int pixelHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
        {
            return false;
        }

        if (_frame is not null && _frameWidth == pixelWidth && _frameHeight == pixelHeight)
        {
            return true;
        }

        _frame?.Dispose();

        var info = new SKImageInfo(pixelWidth, pixelHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        _frame = SKSurface.Create(info);

        if (_frame is null)
        {
            Trace($"could not allocate a {pixelWidth}x{pixelHeight} frame");
            _framePixels = IntPtr.Zero;
            _frameWidth = 0;
            _frameHeight = 0;
            return false;
        }

        using var pixmap = _frame.PeekPixels();
        _framePixels = pixmap.GetPixels();
        _frameStride = pixmap.RowBytes;
        _frameWidth = pixelWidth;
        _frameHeight = pixelHeight;

        _frame.Canvas.Clear(SKColors.Transparent);

        return _framePixels != IntPtr.Zero;
    }

    private void ReportMetrics(int width, int height, int scale)
    {
        if (width == _metricsWidth && height == _metricsHeight && scale == _metricsScale)
        {
            return;
        }

        _metricsWidth = width;
        _metricsHeight = height;
        _metricsScale = scale;

        if (_metricsPending)
        {
            return;
        }

        // Raised from an idle rather than from inside the paint: the listeners resize the control
        // tree and raise model events, and neither is safe while Skia is mid-frame.
        _metricsPending = true;
        GLib.Functions.IdleAdd(0, _notifyMetrics);
    }

    private bool OnNotifyMetrics()
    {
        _metricsPending = false;

        if (!_disposed)
        {
            _metricsChanged?.Invoke(this);
        }

        return false;
    }

    private void AttachInput()
    {
        // Button 0 listens for every button, so one gesture covers left, right and middle.
        var click = Gtk.GestureClick.New();
        click.SetButton(0);
        click.OnPressed += OnPressed;
        click.OnReleased += OnReleased;
        click.OnCancel += OnCancelled;
        _click = click;
        _area.AddController(click);

        var motion = Gtk.EventControllerMotion.New();
        motion.OnMotion += OnMotion;
        motion.OnLeave += OnLeave;
        _area.AddController(motion);

        // Both axes, so a tilt wheel and a horizontal touchpad swipe arrive here too.
        var scroll = Gtk.EventControllerScroll.New(Gtk.EventControllerScrollFlags.BothAxes);
        scroll.OnScroll += OnScroll;
        _area.AddController(scroll);

        var key = Gtk.EventControllerKey.New();
        key.OnKeyPressed += OnKeyPressed;
        key.OnKeyReleased += OnKeyReleased;
        _area.AddController(key);

        // A composition cannot outlive the focus: the input method is told when the drawing area
        // gains or loses it, and any preedit the host still holds is dropped on the way out.
        var focus = Gtk.EventControllerFocus.New();
        focus.OnEnter += OnFocusEnter;
        focus.OnLeave += OnFocusLeave;
        _area.AddController(focus);

        AttachEmojiAction();
    }

    private void OnFocusEnter(Gtk.EventControllerFocus sender, EventArgs args)
    {
        _im.FocusIn();

        // Told as soon as the area takes focus: an input method that starts composing on the first
        // key already has a current location instead of the one the context held before.
        MoveImCursor();
    }

    private void OnFocusLeave(Gtk.EventControllerFocus sender, EventArgs args)
    {
        _composing = false;

        // The release of a key pressed while this view had the focus goes somewhere else, so nothing
        // is held any more: the next press here is the first one whatever key it is.
        _keyRepeat.Reset();

        Host.CancelComposition();
        _im.FocusOut();
        _im.Reset();
    }

    private void OnPressed(Gtk.GestureClick gesture, Gtk.GestureClick.PressedSignalArgs args)
    {
        var button = ToMouseButton(gesture.GetCurrentButton());
        if (button == MouseButtons.None)
        {
            return;
        }

        // Clicking anywhere inside the view takes keyboard focus, exactly like a Win32 window.
        _area.GrabFocus();
        _pointer = new SKPoint((float)args.X, (float)args.Y);

        // The press is what a window drag is started from, so everything begin_move needs is
        // captured here, while GDK's implicit grab is still the one in force.
        LastPress = new PressRecord(
            gesture.GetCurrentEventDevice(),
            gesture.GetCurrentButton(),
            args.X,
            args.Y,
            gesture.GetCurrentEventTime());

        DispatchDragGesture(() =>
        {
            Host.ProcessMouseDown(
                _pointer,
                button,
                Gtk4KeyMap.MapModifiers(gesture.GetCurrentEventState()),
                Math.Max(args.NPress, 1));

            // This is the click that repositioned the caret. The focus-in above can still have pushed
            // the previous control's caret, so the location is refreshed once the control has it.
            MoveImCursor();
        });
    }

    private void OnReleased(Gtk.GestureClick gesture, Gtk.GestureClick.ReleasedSignalArgs args)
    {
        // The grab this release ends is the one a drag would have used, so it stops being usable
        // here rather than at the next unrelated event.
        LastPress = null;
        _pendingDragStart = null;

        var button = ToMouseButton(gesture.GetCurrentButton());
        if (button == MouseButtons.None)
        {
            return;
        }

        var point = new SKPoint((float)args.X, (float)args.Y);
        Host.ProcessMouseUp(point, button, Gtk4KeyMap.MapModifiers(gesture.GetCurrentEventState()));

        // A drag finalises the caret on release, so the candidate window follows that too.
        MoveImCursor();

        // GTK has no context menu message of its own for a drawing area, so the release drives it,
        // which is also when Win32 asks for one.
        if (button == MouseButtons.Right)
        {
            Host.ProcessContextMenu(point);
        }
    }

    /// <summary>
    /// Ends the press because the compositor took the gesture, without pretending the user released
    /// the button.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Called by the backend right after <c>gdk_toplevel_begin_move</c> or
    /// <c>gdk_toplevel_begin_resize</c> hands the press to the window manager. The compositor owns
    /// the pointer until the drag ends, so the button release that would end this press never
    /// reaches the drawing area: a capture left standing would route every later wheel turn to the
    /// control the drag began on. The press is reset rather than left waiting, which is exactly what
    /// GTK's own <c>GtkWindowHandle</c> does after <c>begin_move</c>.
    /// </para>
    /// <para>
    /// The reset emits <c>GtkGesture::cancel</c>, so the notice travels through the same handler as
    /// the cancels GTK raises itself - a sequence claimed by a parent, or a controller reset for a
    /// grab. A release that still arrived after the reset no longer matches a tracked press, so GTK
    /// reports it as <c>GtkGestureClick::unpaired-release</c> rather than <c>released</c>, and it
    /// cannot end the host's gesture a second time.
    /// </para>
    /// </remarks>
    internal void ReleasePressToPlatform()
    {
        if (_click is null)
        {
            LastPress = null;
            Host.ProcessCaptureLost();
            return;
        }

        _click.Reset();
    }

    /// <summary>
    /// Handles a cancelled sequence: no release is coming, so the host stops routing to the control
    /// the press began on.
    /// </summary>
    private void OnCancelled(Gtk.Gesture gesture, Gtk.Gesture.CancelSignalArgs args)
    {
        LastPress = null;
        _pendingDragStart = null;
        Host.ProcessCaptureLost();
    }

    private void OnMotion(Gtk.EventControllerMotion sender, Gtk.EventControllerMotion.MotionSignalArgs args)
    {
        _pointer = new SKPoint((float)args.X, (float)args.Y);

        if (LastPress is not null)
        {
            DispatchDragGesture(() => Host.ProcessMouseMove(_pointer));
        }
        else
        {
            Host.ProcessMouseMove(_pointer);
        }
    }

    /// <summary>
    /// Queues an outbound drag for the tail of the current press/motion callback, after all Kolvir
    /// application code has returned and while the GDK device/surface context is still live.
    /// </summary>
    internal bool TryQueueDragStart(Action<Gtk4DragStartContext> start)
    {
        ArgumentNullException.ThrowIfNull(start);

        if (_disposed
            || _pendingDragStart is not null
            || !_inDragGesture
            || LastPress is not { Device: { } device } press)
        {
            return false;
        }

        var surface = _area.GetNative()?.GetSurface();
        if (surface is null)
        {
            return false;
        }

        _pendingDragStart = new PendingDragStart(
            start,
            new Gtk4DragStartContext(surface, device, press.X, press.Y, press.Button, press.Time));
        return true;
    }

    /// <summary>Releases the click gesture after GDK has taken the pointer for an outbound drag.</summary>
    internal void ReleasePressForDrag() => ReleasePressToPlatform();

    private void DispatchDragGesture(Action dispatch)
    {
        var previous = _inDragGesture;
        _inDragGesture = true;
        try
        {
            dispatch();
        }
        finally
        {
            ServicePendingDrag();
            _inDragGesture = previous;
        }
    }

    private void ServicePendingDrag()
    {
        var pending = _pendingDragStart;
        if (pending is null)
        {
            return;
        }

        _pendingDragStart = null;
        if (_disposed)
        {
            return;
        }

        try
        {
            pending.Start(pending.Context);
        }
        catch (Exception ex)
        {
            Application.HandleNativeBoundary(ex);
        }
    }

    private sealed record PendingDragStart(Action<Gtk4DragStartContext> Start, Gtk4DragStartContext Context);

    private void OnLeave(Gtk.EventControllerMotion sender, EventArgs args) => Host.ProcessMouseLeave();

    /// <summary>
    /// Forwards a wheel turn or a touchpad swipe; returns true when the UI consumed it.
    /// </summary>
    /// <remarks>
    /// GTK reports a wheel in whole detents and a touchpad in pixels, and says which through the
    /// controller's unit. Its positive deltas point down and right, which is the opposite of the
    /// host's convention, so both are negated on the way through.
    /// </remarks>
    private bool OnScroll(Gtk.EventControllerScroll sender, Gtk.EventControllerScroll.ScrollSignalArgs args)
    {
        var scale = sender.GetUnit() == Gdk.ScrollUnit.Wheel ? UiHost.WheelPixelsPerDetent : 1f;

        var delta = (float)-args.Dy * scale;
        if (MathF.Abs(delta) < 0.01f)
        {
            delta = (float)-args.Dx * scale;
        }

        var handled = Host.ProcessMouseWheel(_pointer, delta, Gtk4KeyMap.MapModifiers(sender.GetCurrentEventState()));

        // Scrolling moves the caret on screen even though it does not move it in the text.
        MoveImCursor();

        return handled;
    }

    /// <summary>Forwards a key press; returns true when the UI or the input method consumed it.</summary>
    /// <remarks>
    /// The library sees the key first, so a shortcut, a menu mnemonic or an editing key it owns is
    /// never handed to the input method. Everything it leaves alone belongs to the input method,
    /// which decides whether the key is a composition step (a dead key, a Compose sequence) or
    /// ordinary text, and answers by emitting <c>Commit</c> or the preedit signals.
    /// </remarks>
    private bool OnKeyPressed(Gtk.EventControllerKey sender, Gtk.EventControllerKey.KeyPressedSignalArgs args)
    {
        var modifiers = ModifiersOf(args.Keyval, args.State);
        var key = Gtk4KeyMap.Map(args.Keyval);

        // Synthesised, not read: GTK reports no repeat flag, so a press identical to the held key is
        // the repeat. It is tracked for every key, including the ones the input method ends up
        // owning, because the release has to clear it either way.
        var isRepeat = _keyRepeat.Track(args.Keyval, args.Keycode, args.State);

        if (key != Key.None && Host.ProcessKeyDown(key, modifiers, isRepeat))
        {
            // The key ended whatever the input method was composing, because it never saw it. Reset
            // the context so its own state does not carry the composition into the next key.
            if (_composing)
            {
                _composing = false;
                _im.Reset();
            }

            // The library may have moved the caret (arrows, Home/End, Backspace, an editing
            // shortcut), so the context is brought up to date before it can see another key.
            MoveImCursor();

            return true;
        }

        // Ctrl+Period is the insertion gesture GNOME and Windows share, and the library's Key names
        // no punctuation, so it can only be recognised here, by key value. Claimed before the input
        // context so a context that would swallow the key cannot: the shortcut only ever exists as
        // the value of an action, never as a key the accelerator machinery has to find.
        if (args.Keyval == Gtk4KeyMap.KeyPeriod && (args.State & Gdk.ModifierType.ControlMask) != 0)
        {
            ActivateEmojiAction();
            return true;
        }

        if (sender.GetCurrentEvent() is not { } keyEvent)
        {
            return false;
        }

        // The context has to know the insertion point on the turn the key arrives: an input method
        // places its candidate window when it starts the composition, not after it has started.
        MoveImCursor();

        return _im.FilterKeypress(keyEvent);
    }

    private void OnImCommit(Gtk.IMContext sender, Gtk.IMContext.CommitSignalArgs args)
    {
        _composing = false;
        Host.CommitComposition(args.Str ?? string.Empty);

        // The commit advanced the caret, which is where the next candidate window goes.
        MoveImCursor();
    }

    private void OnImPreeditStart(Gtk.IMContext sender, EventArgs args)
    {
        _composing = Host.BeginComposition();
        if (_composing)
        {
            MoveImCursor();
        }
    }

    private void OnImPreeditChanged(Gtk.IMContext sender, EventArgs args)
    {
        sender.GetPreeditString(out var text, out var attributes, out int cursor);

        // The attribute list is ours to release: it describes clause styling, which v1 does not use.
        attributes?.Dispose();

        Host.UpdateComposition(text, ToCharacterIndex(text, cursor));
        _composing = text.Length > 0;

        if (_composing)
        {
            MoveImCursor();
        }
    }

    private void OnImPreeditEnd(Gtk.IMContext sender, EventArgs args)
    {
        _composing = false;
        Host.CancelComposition();
    }

    /// <summary>
    /// Tells the input method where the candidate window belongs: at the caret of the focused
    /// control, in the drawing area's own coordinates, which are the host's logical pixels.
    /// </summary>
    private void MoveImCursor()
    {
        if (TryGetCaretRect() is { } caret)
        {
            _im.SetCursorLocation(caret);
        }
    }

    /// <summary>The caret of the focused control as a GTK rectangle, in the area's coordinates.</summary>
    /// <returns>Null when no control is focused, so there is nothing to anchor to.</returns>
    private Gdk.Rectangle? TryGetCaretRect()
    {
        if (!Host.TryGetCaretBounds(out var caret))
        {
            return null;
        }

        return new Gdk.Rectangle
        {
            X = (int)MathF.Round(caret.Left),
            Y = (int)MathF.Round(caret.Top),
            Width = Math.Max(1, (int)MathF.Round(caret.Width)),
            Height = Math.Max(1, (int)MathF.Round(caret.Height)),
        };
    }

    /// <summary>
    /// Installs the emoji action on the drawing area.
    /// </summary>
    /// <remarks>
    /// GNOME's emoji chooser is a widget GTK only gives its own editable widgets, and a custom-drawn
    /// widget gets none of it. The Linux counterpart of Win+Period is therefore the backend's to
    /// provide. The action is installed rather than called directly so a menu or a context menu can
    /// invoke the same path later; the Ctrl+Period key is recognized in <see cref="OnKeyPressed"/>.
    /// </remarks>
    private void AttachEmojiAction()
    {
        var actions = Gio.SimpleActionGroup.New();

        var action = Gio.SimpleAction.New("insert-emoji", null);
        action.OnActivate += (_, _) => ShowEmojiChooser();
        ((Gio.ActionMap)actions).AddAction(action);

        _emojiActions = actions;
        _area.InsertActionGroup("emoji", actions);
    }

    /// <summary>Activates the emoji action, which is the only path that opens the chooser.</summary>
    private void ActivateEmojiAction()
    {
        if (_emojiActions is { } actions)
        {
            ((Gio.ActionGroup)actions).ActivateAction("insert-emoji", null);
        }
    }

    private void ShowEmojiChooser()
    {
        if (_disposed)
        {
            return;
        }

        if (_emojiChooser is null)
        {
            _emojiChooser = Gtk.EmojiChooser.New();
            _emojiChooser.SetParent(_area);

            _emojiChooser.OnEmojiPicked += (_, args) =>
            {
                if (_disposed)
                {
                    return;
                }

                // Through the ordinary text path, so undo, validation, MaxLength and every control
                // that overrides OnTextInput see typed text rather than a value written behind them.
                Host.ProcessTextInput(args.Text);
                MoveImCursor();
            };

            _emojiChooser.OnClosed += (_, _) =>
            {
                // A popover takes the keyboard focus, so it has to be handed back or the drawing
                // area stays deaf and the next keystroke goes nowhere. GTK's own entry does the same
                // from the same signal, which covers a pick, a dismissal and Escape alike.
                if (!_disposed)
                {
                    _area.GrabFocus();
                }
            };
        }

        // Anchored at the same rect the candidate window uses, so it opens against the insertion
        // point rather than the window corner. A control with no caret of its own answers its own
        // bounds, and with nothing focused there is no anchor: the popup still opens, ungated.
        if (TryGetCaretRect() is { } caret)
        {
            _emojiChooser.SetPointingTo(caret);
        }

        _emojiChooser.Popup();
    }

    /// <summary>
    /// Converts the context's preedit caret position to an index into <paramref name="text"/>.
    /// </summary>
    /// <remarks>
    /// The unit is measured on the Linux host rather than assumed, and this converts defensively
    /// either way: a position is pulled back to a character boundary so it never splits a surrogate
    /// pair, and a position past the end of the string can only be a UTF-8 byte offset, which is
    /// mapped back to the character it falls inside. A multi-byte preedit is the case that tells the
    /// two apart.
    /// </remarks>
    private static int ToCharacterIndex(string text, int position)
    {
        if (position <= 0)
        {
            return 0;
        }

        if (position < text.Length)
        {
            return char.IsLowSurrogate(text[position]) ? position - 1 : position;
        }

        if (position == text.Length)
        {
            return position;
        }

        int bytes = 0;
        for (int i = 0; i < text.Length;)
        {
            int chars = char.IsSurrogatePair(text, i) ? 2 : 1;
            int size = Encoding.UTF8.GetByteCount(text.AsSpan(i, chars));
            if (bytes + size > position)
            {
                return i;
            }

            bytes += size;
            i += chars;
        }

        return text.Length;
    }

    private void OnKeyReleased(Gtk.EventControllerKey sender, Gtk.EventControllerKey.KeyReleasedSignalArgs args)
    {
        _keyRepeat.Release(args.Keyval);

        var key = Gtk4KeyMap.Map(args.Keyval);
        if (key != Key.None)
        {
            Host.ProcessKeyUp(key, ModifiersOf(args.Keyval, args.State));
        }
    }

    /// <summary>
    /// Reads the modifiers of a key event. GTK reports shift+Tab as <c>ISO_Left_Tab</c>, a key
    /// value of its own, so the shift bit is not the only place the modifier comes from.
    /// </summary>
    private static Modifiers ModifiersOf(uint keyval, Gdk.ModifierType state)
    {
        var modifiers = Gtk4KeyMap.MapModifiers(state);
        return Gtk4KeyMap.ImpliesShift(keyval) ? modifiers | Modifiers.Shift : modifiers;
    }

    private void OnHostInvalidated(object sender)
    {
        if (_disposed)
        {
            return;
        }

        if (_inDraw)
        {
            if (_deferredRepaints >= MaxDeferredRepaints || _redrawPending)
            {
                return;
            }

            _deferredRepaints++;
            _redrawPending = true;
            GLib.Functions.IdleAdd(0, _redrawIdle);
            return;
        }

        QueueRepaint();
    }

    private bool OnRedrawIdle()
    {
        _redrawPending = false;

        if (!_disposed)
        {
            QueueRepaint();
        }

        return false;
    }

    /// <summary>
    /// Asks for the frame the tier needs. A GL area renders only when something queues a render on
    /// it, and queueing one from inside the render signal is folded into the pass that is already
    /// running - which is why the deferred path runs on an idle.
    /// </summary>
    private void QueueRepaint()
    {
        if (_gl is not null && _glArea is { } glArea)
        {
            glArea.QueueRender();
            return;
        }

        _area.QueueDraw();
    }

    private void OnHostCursorChanged(object sender) =>
        _area.SetCursorFromName(Host.Cursor switch
        {
            Cursor.Hand => "pointer",
            Cursor.IBeam => "text",
            Cursor.Cross => "crosshair",
            Cursor.SizeAll => "move",
            Cursor.SizeNS => "ns-resize",
            Cursor.SizeWE => "ew-resize",
            _ => "default",
        });

    /// <summary>Repaints whenever the palette is swapped, by the system or by the application.</summary>
    private void OnThemeChanged(object sender) => OnHostInvalidated(sender);

    private static void Trace(string message)
    {
        if (DebugTrace)
        {
            Console.Error.WriteLine($"[kolvir] {message}");
        }
    }

    private static MouseButtons ToMouseButton(uint button) => button switch
    {
        1 => MouseButtons.Left,
        2 => MouseButtons.Middle,
        3 => MouseButtons.Right,
        _ => MouseButtons.None,
    };
}
