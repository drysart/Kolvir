namespace Kolvir.Backend.Gtk4;

/// <summary>
/// GTK4's frame request manager: one tick callback on the window's drawing area, attached by the
/// first registration and removed by the last.
/// </summary>
/// <remarks>
/// <para>
/// The facility is <c>Gtk.Widget.AddTickCallback</c>. GTK runs a tick callback in the frame clock's
/// update phase, before the frame is laid out and painted, on the main loop - so a handler runs
/// before the paint the frame belongs to and never inside it. A handler that invalidates therefore
/// asks for the frame that is about to be drawn, which is the ordering the contract states, and not
/// a second frame after the one already in flight. The view's own deferred repaint is untouched:
/// an invalidation that arrives from inside a paint still goes through the idle, because the tick
/// itself cannot arrive there.
/// </para>
/// <para>
/// The clock is the platform's, so the platform answers the rate and the manager does not: on Wayland
/// the tick is the compositor's presentation clock, and it follows the panel. What suspends it is the
/// compositor holding back a buffer this window asked for, so a minimised window that is painting
/// stops ticking and resumes at the restore. It is not the clock knowing that a window is hidden: a
/// handler that paints nothing asks for no buffer, nothing suspends it, and the tick keeps arriving
/// while the window is minimised. Neither is gated here, because a handler that paints nothing is not
/// waiting for a frame. On X11 with no compositor there is no presentation feedback to pace from and
/// GDK runs its own fallback timer instead, at about 5 ms on a 50 Hz display - so the rate there is
/// GDK's rather than the panel's, and nothing in this class can change that. Nothing here checks
/// visibility and nothing re-hooks when the window comes back. A window moved to a monitor at another
/// rate is expected to follow that monitor for the same reason, though nothing in this tree has two
/// displays at different rates to show it; and whatever the platform does, there is no interval
/// anywhere in this class - the display's rate is never read, and a tick is never turned into one.
/// </para>
/// <para>
/// The widget is the transparent drawing area the view keeps on top of whichever surface is
/// presenting, and it is the drawing area in both tiers on purpose: the picture and the GL area
/// trade visibility with the seam, while the drawing area is always present and visible, so it is
/// rooted - and therefore on the toplevel's frame clock - whatever the seam is doing. That clock is
/// the one the window paints under, because all three widgets are children of the same window.
/// </para>
/// <para>
/// GTK4 builds the native window - and with it the drawing area - on the main loop, later than the
/// model's <see cref="WindowPhase.Created"/>. So the first registration attaches when the view
/// appears rather than on <see cref="WindowPhase.Shown"/>: an animation started from a Created
/// handler is attached as soon as there is a widget to attach it to, and a window that is never
/// shown never builds one and never attaches anything.
/// </para>
/// </remarks>
internal sealed class Gtk4FrameRequestManager : IFrameRequestManager, IDisposable
{
    private readonly FrameRequestHandlers _handlers;

    /// <summary>
    /// The tick delegate, kept rooted: GLib holds the native handler and calls back through it for
    /// as long as the callback is registered.
    /// </summary>
    private readonly Gtk.TickCallback _tick;

    private IDisposable? _viewCreated;
    private Gtk4SkiaView? _view;
    private Gtk.Widget? _widget;
    private uint _tickId;
    private bool _disposed;

    /// <summary>Creates the manager for <paramref name="window"/>.</summary>
    /// <param name="window">The window whose drawing area supplies the frame clock.</param>
    internal Gtk4FrameRequestManager(Gtk4WindowBackend window)
    {
        ArgumentNullException.ThrowIfNull(window);

        _handlers = new FrameRequestHandlers(this);
        _tick = OnTick;

        // Answering now when the view already exists is the same call: GTK4 creates the native
        // window lazily, so this may be the first thing that hears about it either way.
        _viewCreated = window.AddViewCreatedHandler(OnViewCreated);
    }

    /// <inheritdoc />
    public bool HasRegisteredHandlers => _handlers.Count > 0;

    /// <inheritdoc />
    public FrameRequest AddFrameRequestedHandler(Action handler)
    {
        bool first = _handlers.Count == 0;
        var request = _handlers.Add(handler);

        if (first)
        {
            Attach();
        }

        return request;
    }

    /// <inheritdoc />
    public void RemoveFrameRequestedHandler(FrameRequest request)
    {
        if (!_handlers.Remove(request))
        {
            return;
        }

        if (_handlers.Count == 0)
        {
            Detach();
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The tick callback and the window's visibility are untouched - this is one dispatch on the
    /// thread that owns the widget, not a way to ask GTK for the frame the clock is withholding.
    /// </remarks>
    public void ForceTick() => _handlers.ForceDispatch();

    /// <summary>
    /// Attaches the tick callback, if there is a drawing area to attach it to. A registration that
    /// arrives before the native window exists leaves this to <see cref="OnViewCreated"/>.
    /// </summary>
    private void Attach()
    {
        if (_disposed || _tickId != 0 || _view is not { } view)
        {
            return;
        }

        _widget = view.InputArea;
        _tickId = _widget.AddTickCallback(_tick);
    }

    /// <summary>
    /// Removes the tick callback synchronously, so the last registration releases the facility
    /// before the removal returns.
    /// </summary>
    private void Detach()
    {
        var widget = _widget;
        var id = _tickId;

        _widget = null;
        _tickId = 0;

        if (id != 0 && widget is not null)
        {
            widget.RemoveTickCallback(id);
        }
    }

    private void OnViewCreated(Gtk4SkiaView view)
    {
        _view = view;

        if (_handlers.Count > 0)
        {
            Attach();
        }
    }

    /// <summary>
    /// One frame. Returns true to stay registered and false to remove the callback, which is the
    /// second half of the detach: a removal that lands between this tick being scheduled and the
    /// tick arriving takes the callback out itself, and a tick that finds nothing left takes it out
    /// from this side.
    /// </summary>
    private bool OnTick(Gtk.Widget widget, Gdk.FrameClock frameClock)
    {
        if (_handlers.Count == 0)
        {
            _widget = null;
            _tickId = 0;
            return false;
        }

        _handlers.Dispatch();

        if (_handlers.Count != 0)
        {
            return true;
        }

        // The frame removed its own last registration, so the removal has already taken the
        // callback out; dropping the id here keeps that from being handed back a second time.
        _widget = null;
        _tickId = 0;
        return false;
    }

    /// <summary>
    /// Ends every registration. A token held past this reads false and disposes to nothing.
    /// </summary>
    /// <remarks>
    /// The tick callback is not handed back here. GTK removes it when the widget it is on is
    /// destroyed, and a window's scope is disposed after its backend has destroyed the native
    /// window, so calling into the drawing area at this point would be a call into a widget that has
    /// already gone. Nothing outlives the window either way, which is the claim that matters.
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _viewCreated?.Dispose();
        _viewCreated = null;
        _view = null;
        _widget = null;
        _tickId = 0;

        _handlers.Clear();
    }
}
