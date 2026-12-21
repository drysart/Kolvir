namespace Kolvir.Backend.Win32;

/// <summary>
/// Win32's frame request manager: the application's one <c>DwmFlush</c> thread, marshalled to the UI
/// thread for this window, and gated on this window being one the compositor is showing.
/// </summary>
/// <remarks>
/// <para>
/// The facility is application-wide and the gate is per window, which is D10 the other way round
/// from the other two backends: <c>DwmFlush</c> waits on the desktop's composition pass, so every
/// window's frames come from one wait, while whether a particular window can show a frame is a
/// question only that window can answer. The manager therefore owns a <see cref="Win32FrameGate"/>
/// and joins the shared <see cref="Win32FrameClock"/> on its first registration: the thread starts
/// with the first handler anywhere in the application and is joined when the last one anywhere is
/// released.
/// </para>
/// <para>
/// The frame is checked and then queued from the clock's thread, and the handlers run on the UI
/// thread, before any paint - <see cref="Application.BeginInvoke"/> drains on the loop, and Win32's
/// paint is a message that follows it. So a handler that invalidates is asking for the frame about to
/// be drawn, which is the contract's ordering, and one frame is in flight at a time.
/// </para>
/// <para>
/// Nothing is attached to a window handle. The gate holds the handle the platform reports so it can
/// be asked a question, but the facility itself - a thread and a wait - needs no window at all. That
/// is why a registration made before the window exists is attached immediately rather than on
/// <see cref="WindowPhase.Shown"/>: the frame arrives, the gate refuses it, and the first frame after
/// the window is shown is delivered. D12's claim that Win32 has its <c>HWND</c> by
/// <see cref="WindowPhase.Created"/> is not true in this tree - the backend creates it lazily on the
/// first <c>Show</c> - and the gate is what makes that difference not matter.
/// </para>
/// </remarks>
internal sealed class Win32FrameRequestManager : IFrameRequestManager, IDisposable
{
    private readonly FrameRequestHandlers _handlers;
    private readonly Win32FrameClock _clock;
    private readonly Win32FrameGate _gate;
    private readonly Win32FrameDelivery _delivery;
    private readonly Application? _application;

    private IDisposable? _shown;
    private IDisposable? _recreated;
    private IDisposable? _closed;
    private IDisposable? _clockSubscription;
    private bool _disposed;

    /// <summary>Creates the manager for <paramref name="window"/>.</summary>
    /// <param name="window">The window whose handle the gate reads.</param>
    /// <param name="clock">The application's frame thread, shared by every window.</param>
    /// <param name="interop">The platform calls the gate is made of.</param>
    internal Win32FrameRequestManager(
        Win32WindowBackend window,
        Win32FrameClock clock,
        IWin32FrameInterop interop)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(interop);

        _clock = clock;
        _application = Application.Current;
        _handlers = new FrameRequestHandlers(this);
        _gate = new Win32FrameGate(interop);
        _delivery = new Win32FrameDelivery(() => CanDeliver, Post, _handlers.Dispatch);

        // The handle is whatever the backend has now, and it changes twice: the window is created
        // on the first Show, and a switch of present tier replaces the native window outright. Both
        // events republish it, and a close forgets it so a frame in flight cannot be delivered to a
        // handle that has gone.
        _gate.Rebind(window.Handle);
        _shown = window.AddShownHandler(_ => _gate.Rebind(window.Handle));
        _recreated = window.AddNativeWindowRecreatedHandler(() => _gate.Rebind(window.Handle));
        _closed = window.AddClosedHandler(_ => _gate.Forget());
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

    /// <summary>
    /// The gate: this window can show a frame and something is waiting for one. The registration
    /// count is part of it so a frame that was queued before the last removal is dropped rather than
    /// dispatched to a handler list that is now empty.
    /// </summary>
    private bool CanDeliver => _handlers.Count > 0 && _gate.IsOpen;

    /// <inheritdoc />
    /// <remarks>
    /// The frame thread, its subscription and <see cref="Win32FrameDelivery"/>'s pending flag are all
    /// left exactly as they were: a forced tick runs the handlers on this thread and the next
    /// <c>DwmFlush</c> still queues its frame, still finds the flag down, and still delivers once. A
    /// frame that was already queued when this was called is delivered when the UI thread reaches
    /// it, so the pair is two ticks rather than one repeated - and a handler that measures elapsed
    /// time advances by the gap between them.
    /// </remarks>
    public void ForceTick() => _handlers.ForceDispatch();

    /// <summary>
    /// Joins the application's frame thread, if this is the first handler. A registration made
    /// before the window exists still attaches here: the thread needs no handle, and the gate refuses
    /// what the window cannot show.
    /// </summary>
    private void Attach()
    {
        if (_disposed || _clockSubscription is not null)
        {
            return;
        }

        _clockSubscription = _clock.Subscribe(_delivery.FrameArrived);
    }

    /// <summary>
    /// Leaves the frame thread, which joins it when this was the last handler anywhere in the
    /// application, so the last removal releases the thread before it returns.
    /// </summary>
    private void Detach()
    {
        var subscription = _clockSubscription;
        _clockSubscription = null;

        // Released before the subscription goes, because the frame thread may be waiting for this
        // window's delivery: the reset is what lets it return so the subscription's own dispose can
        // join it. Clearing the pending flag is also what a registration made after this one needs
        // in order to queue a frame of its own.
        _delivery.Reset();

        subscription?.Dispose();
    }

    /// <summary>
    /// Queues <paramref name="frame"/> on the UI thread. False when there is no application to queue
    /// it on: a window scope built by hand has no UI thread, and running the frame here would break
    /// the interface's thread rule.
    /// </summary>
    private bool Post(Action frame)
    {
        if (_application is not { } application)
        {
            return false;
        }

        application.BeginInvoke(frame);
        return true;
    }

    /// <summary>
    /// Ends every registration. A token held past this reads false and disposes to nothing.
    /// </summary>
    /// <remarks>
    /// The clock subscription is released here even though a window's scope is disposed after its
    /// backend has destroyed the native window: the subscription is the frame thread's count, not a
    /// call into the window, so releasing it after the handle has gone is safe and is what
    /// guarantees no thread outlives the last window that used it.
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _shown?.Dispose();
        _shown = null;

        _recreated?.Dispose();
        _recreated = null;

        _closed?.Dispose();
        _closed = null;

        Detach();
        _handlers.Clear();
    }
}
