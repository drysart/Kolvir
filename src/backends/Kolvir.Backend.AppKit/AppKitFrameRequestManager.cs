using AppKit;
using CoreAnimation;
using Foundation;
using ObjCRuntime;

namespace Kolvir.Backend.AppKit;

/// <summary>
/// AppKit's frame request manager: one display link on the window's content view, attached by the
/// first registration and invalidated by the last.
/// </summary>
/// <remarks>
/// <para>
/// The facility is <c>[NSView displayLinkWithTarget:selector:]</c>, through
/// <see cref="NSView.GetDisplayLink(NSObject, Selector)"/> - D9's choice. The link belongs to the
/// view, so the display the view is on drives it: a window dragged to a monitor at another rate
/// follows that monitor with no code here, and the display's rate is never read. The link is added
/// to the main run loop in the common modes, which is the run loop the window paints on, so its
/// callback arrives before the frame is committed. A handler that invalidates is therefore asking
/// for the frame that is about to be drawn, never for one after it, and never from inside a paint.
/// </para>
/// <para>
/// The callback is expected on the main thread, which is what adding the link to the main run loop
/// buys and what D9 claims. It is nevertheless routed through <see cref="OnFrame"/> with a check:
/// if it ever arrives anywhere else it is marshalled to the main thread instead of running there,
/// because "handlers run on the UI thread" is part of the contract rather than a property of a
/// platform call this host cannot exercise. Off the main thread a busy main loop coalesces to one
/// pending frame, so frames are missed rather than accumulated; on the main thread the dispatch is
/// direct, before the paint.
/// </para>
/// <para>
/// Visibility is a gate, not a re-hook. <c>NSWindow.OcclusionState</c>, <c>NSWindow.IsVisible</c>
/// and <c>NSWindow.IsMiniaturized</c> decide whether the link is
/// <see cref="CADisplayLink.Paused"/>; notifications for occlusion and miniaturisation recompute
/// it. The link itself stays attached for the whole registration and is never rebuilt when the
/// window is covered, restored or moved. D13: moving between monitors changes nothing the manager
/// does.
/// </para>
/// <para>
/// AppKit builds the native window - and with it the content view - lazily, in
/// <c>EnsureCreated</c>, which runs on the first <c>Show</c>. That is later than the model's
/// <see cref="WindowPhase.Created"/>, so D12's "AppKit has its view by Created" is not true in this
/// tree. As on GTK4, the first registration attaches as soon as the view exists; a window that is
/// never shown never builds a view and never attaches anything.
/// </para>
/// </remarks>
internal sealed class AppKitFrameRequestManager : IFrameRequestManager, IDisposable
{
    private readonly FrameRequestHandlers _handlers;
    private readonly AppKitWindowBackend _windowBackend;

    /// <summary>
    /// The Objective-C target the display link calls. AppKit retains it for as long as the link is
    /// attached, which is why it is a field rather than a local.
    /// </summary>
    private readonly DisplayLinkTarget _target;

    private IDisposable? _viewCreated;
    private IDisposable? _shown;
    private AppKitSkiaView? _view;
    private CADisplayLink? _link;
    private NSObject[] _observers = [];
    private int _dispatchQueued;
    private bool _disposed;

    /// <summary>Creates the manager for <paramref name="windowBackend"/>.</summary>
    /// <param name="windowBackend">The window whose view supplies the display link.</param>
    internal AppKitFrameRequestManager(AppKitWindowBackend windowBackend)
    {
        ArgumentNullException.ThrowIfNull(windowBackend);

        _windowBackend = windowBackend;
        _handlers = new FrameRequestHandlers(this);
        _target = new DisplayLinkTarget(this);

        // Answering now when the view already exists is the same call: AppKit creates the native
        // window lazily, so this may be the first thing that hears about it either way.
        _viewCreated = windowBackend.AddViewCreatedHandler(OnViewCreated);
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
    /// The display link, its <see cref="CADisplayLink.Paused"/> state and its observers are all left
    /// alone: a paused link stays paused, and a running one still calls <see cref="OnFrame"/> on its
    /// own schedule. This is one dispatch on the main thread, which the caller has to be on.
    /// </remarks>
    public void ForceTick() => _handlers.ForceDispatch();

    /// <summary>
    /// Creates the display link and adds it to the main run loop, if there is a view to attach it
    /// to. A registration that arrives before the native window exists leaves this to
    /// <see cref="OnViewCreated"/>.
    /// </summary>
    private void Attach()
    {
        if (_disposed || _link is not null || _view is not { } view || _windowBackend.Window is not { } window)
        {
            return;
        }

        var link = view.GetDisplayLink(_target, DisplayLinkTarget.FrameSelector);
        _link = link;

        // The link is attached for the whole registration: these only recompute the gate. The
        // occlusion notification is declared here as a string because this binding does not expose
        // NSWindowDidChangeOcclusionStateNotification as a constant; the name is AppKit's own.
        _observers =
        [
            Observe(new NSString("NSWindowDidChangeOcclusionStateNotification"), window),
            Observe(NSWindow.DidMiniaturizeNotification, window),
            Observe(NSWindow.DidDeminiaturizeNotification, window),
        ];

        // Common modes so the clock keeps running through a live resize or a modal session, which
        // are exactly the times a nested loop owns the main run loop.
        link.AddToRunLoop(NSRunLoop.Main, NSRunLoopMode.Common);

        // A registration made before Show attaches while the window is still ordered out, so the
        // gate starts paused. Pausing on the first show is what resumes it; the occlusion
        // notification covers every cover and uncover after that.
        _shown = _windowBackend.AddShownHandler(_ => UpdateGate());

        UpdateGate();
    }

    private NSObject Observe(NSString name, NSWindow window) =>
        NSNotificationCenter.DefaultCenter.AddObserver(name, notification =>
        {
            // The native handle, not the wrapper's identity: AppKit may hand back a different
            // managed wrapper for the same window.
            if (notification.Object is { } posted && posted.Handle == window.Handle)
            {
                // The observer callback runs on the thread that posts the notification, which is
                // the main thread for a window's own state. It only flips Paused.
                UpdateGate();
            }
        });

    /// <summary>
    /// Invalidates the display link and drops its observers synchronously, so the last registration
    /// releases the facility before the removal returns.
    /// </summary>
    private void Detach()
    {
        var link = _link;
        var observers = _observers;
        var shown = _shown;

        _link = null;
        _observers = [];
        _shown = null;

        shown?.Dispose();

        foreach (var observer in observers)
        {
            NSNotificationCenter.DefaultCenter.RemoveObserver(observer);
            observer.Dispose();
        }

        link?.Invalidate();
    }

    private void OnViewCreated(AppKitSkiaView view)
    {
        _view = view;

        if (_handlers.Count > 0)
        {
            Attach();
        }
    }

    /// <summary>
    /// Pauses the link while the window cannot show a frame. A fully covered or minimised window
    /// produces none and needs none, and pausing is what stops delivery promptly (D13).
    /// </summary>
    private void UpdateGate()
    {
        if (_link is not { } link)
        {
            return;
        }

        link.Paused = !IsShowing;
    }

    private bool IsShowing
    {
        get
        {
            if (_windowBackend.Window is not { } window)
            {
                return false;
            }

            return window.IsVisible
                && window.OcclusionState.HasFlag(NSWindowOcclusionState.Visible)
                && !window.IsMiniaturized;
        }
    }

    /// <summary>
    /// One frame, from the display link's selector. The main thread runs the handlers directly, in
    /// the frame callback, before the paint; any other thread marshals the frame to the main thread
    /// so the interface's thread guarantee does not depend on the display link's delivery thread.
    /// </summary>
    private void OnFrame()
    {
        if (_disposed || _handlers.Count == 0)
        {
            return;
        }

        if (NSThread.IsMain)
        {
            DispatchNow();
            return;
        }

        // One queued frame at a time: a busy main thread misses frames rather than accumulating
        // them, which is the same coalescing rule the Win32 manager needs for its worker thread.
        if (Interlocked.Exchange(ref _dispatchQueued, 1) == 0)
        {
            NSApplication.SharedApplication.BeginInvokeOnMainThread(OnQueuedFrame);
        }
    }

    private void OnQueuedFrame()
    {
        Interlocked.Exchange(ref _dispatchQueued, 0);

        if (_disposed || _handlers.Count == 0)
        {
            return;
        }

        DispatchNow();
    }

    private void DispatchNow()
    {
        if (_disposed || _handlers.Count == 0)
        {
            return;
        }

        _handlers.Dispatch();
    }

    /// <summary>
    /// Ends every registration. A token held past this reads false and disposes to nothing.
    /// </summary>
    /// <remarks>
    /// The display link is invalidated here even though a window's scope outlives its backend: the
    /// link and the notification observers are objects of their own, not calls into the view, so
    /// releasing them after the native window has gone is safe and is what guarantees nothing
    /// outlives the window.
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

        Detach();

        _handlers.Clear();
    }

    /// <summary>
    /// The Objective-C target for the display link's selector. AppKit sends the selector to this
    /// object, so it has to be an <see cref="NSObject"/> rather than the manager itself.
    /// </summary>
    [Register("KolvirFrameRequestTarget")]
    private sealed class DisplayLinkTarget(AppKitFrameRequestManager manager) : NSObject
    {
        /// <summary>The selector <see cref="FrameFired"/> is exported under.</summary>
        internal static readonly Selector FrameSelector = new("kolvirFrameFired:");

        [Export("kolvirFrameFired:")]
        public void FrameFired(CADisplayLink link) => manager.OnFrame();
    }
}
