namespace Kolvir;

/// <summary>
/// Asks the window's display for a callback before each frame it is going to show.
/// </summary>
/// <remarks>
/// <para>
/// A backend registers one of these in the window's service scope when it has a real frame facility
/// to offer, and the window's display decides the rate. It is deliberately optional: core registers
/// no implementation, and the headless backend registers none either, because a headless
/// application has no frames and a no-op implementation would be a facility that never fires.
/// A consumer asks the window's scope for one and keeps its timer when the answer is null, which
/// is what makes absence the signal rather than a failure.
/// </para>
/// <para>
/// A handler is called once per frame the window is going to show; a frame the platform will not
/// paint is not delivered, so a minimised or occluded window calls nothing. Handlers run on the UI
/// thread, in registration order, and one that throws is reported through
/// <see cref="Application.HandleNativeBoundary"/> without stopping the others and without being
/// unregistered. A handler receives nothing: measure time with a <see cref="TimeProvider"/>, not
/// with frames. A registration is continuous until its token is disposed; there is no one-shot
/// form.
/// </para>
/// <para>
/// The callback runs on the main loop before the frame's paint begins, never inside the paint -
/// a handler that invalidates is therefore asking for the frame that is about to be drawn. Every
/// member is UI-thread only.
/// </para>
/// <para>
/// <see cref="ForceTick"/> is the one way to dispatch the handlers when the display is not: it runs
/// them once, on the calling thread, without asking the platform for a frame. It is what lets an
/// application whose window is minimised or occluded - and an automated test with no display at all -
/// advance an animation, and it is deliberately not a way to un-gate the clock. An application that
/// never calls it behaves exactly as it did before it existed.
/// </para>
/// </remarks>
public interface IFrameRequestManager
{
    /// <summary>
    /// True while at least one handler is registered, meaning some consumer is still asking for
    /// frames on this window.
    /// </summary>
    /// <remarks>
    /// <see cref="Application.IsWorkPending"/> reads this so an active animation or another
    /// frame-driven consumer keeps the UI thread from being treated as idle. A manager with no
    /// registrations to report can leave the default, which reports false.
    /// </remarks>
    bool HasRegisteredHandlers => false;

    /// <summary>Registers a handler that runs before each frame the window shows.</summary>
    /// <param name="handler">The handler. It receives nothing and must not block.</param>
    /// <returns>
    /// The token that removes it. The registration is continuous until the token is disposed, so a
    /// handler that wants one frame disposes the token from inside the handler.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> is null.</exception>
    FrameRequest AddFrameRequestedHandler(Action handler);

    /// <summary>Removes the registration <paramref name="request"/> names.</summary>
    /// <param name="request">The token <see cref="AddFrameRequestedHandler"/> returned.</param>
    /// <remarks>
    /// Removing a token that is already gone - because it was removed, because its window's manager
    /// was disposed with the window, or because it is <c>default</c> - does nothing and does not
    /// throw. Removal is idempotent.
    /// </remarks>
    void RemoveFrameRequestedHandler(FrameRequest request);

    /// <summary>
    /// Runs every registered handler once, now, on the calling thread, without asking the platform
    /// for a frame.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For the application whose frame facility has paused: a minimised or occluded window is
    /// delivered no frames, so anything driven by frames stops advancing even though the clock keeps
    /// running. A caller that renders the current state, forces a tick and renders again - an
    /// automated test, or an automation layer with no visible window - gets the animation's next
    /// state from one call. A manager with nothing registered does nothing rather than failing.
    /// </para>
    /// <para>
    /// This is not an un-gating and not a second clock. The backend's facility keeps its gating
    /// policy, its pending state and its one-frame-in-flight bookkeeping: a forced tick asks the
    /// platform for nothing, does not disturb a frame already queued, and cannot make the next real
    /// frame deliver twice. A forced tick and a real tick each deliver exactly once.
    /// </para>
    /// <para>
    /// <b>The advancement is real time, and a jump is the correct answer.</b> A handler measures the
    /// gap itself with a <see cref="TimeProvider"/> - that is why it is given nothing to count -
    /// so a forced tick five minutes after the last one advances the animation by five minutes and
    /// the state becomes consistent with the clock. That reads as a jump, and it is intended: one
    /// forced tick is not one frame interval, and treating the jump as a defect would put the
    /// animation back out of step with the time that actually passed. This does <em>not</em> advance
    /// a virtual clock. Deterministic frame intervals with no real elapsed time need a settable time
    /// source plumbed through the animation path, which is a separate feature and not a half-built
    /// part of this one.
    /// </para>
    /// <para>
    /// The handlers run on the calling thread, so the caller must own the UI thread, where they are
    /// documented to run and where a handler may touch controls. A call from any other thread throws
    /// instead of dispatching handlers on a thread that cannot paint: marshal first with
    /// <see cref="Application.Invoke"/> or <see cref="Application.BeginInvoke"/> and call this from
    /// the work that runs there. A call from inside a handler throws too, because the dispatch that
    /// is already in progress is the tick this one would repeat.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The calling thread is not the application's UI thread, or a dispatch is already in progress.
    /// </exception>
    void ForceTick();
}

/// <summary>One registration with an <see cref="IFrameRequestManager"/>.</summary>
/// <remarks>
/// <para>
/// The token names the registration rather than the delegate, so two registrations of the same
/// method - a shared lambda, a static method - are two registrations a token can tell apart.
/// Copies of the struct name the same registration, so whichever copy removes first removes it and
/// the other then does nothing. Disposing the token is the same as passing it to
/// <see cref="IFrameRequestManager.RemoveFrameRequestedHandler"/>.
/// </para>
/// <para>
/// The edges are defined rather than left to an implementation's first attempt: disposing twice,
/// disposing after a removal, or disposing a token whose manager has been disposed all do nothing.
/// <see cref="IsPending"/> reads false in every one of those cases, and on
/// <c>default(FrameRequest)</c> - which is a legal token to remove. A token whose manager is gone is
/// a no-op and never a throw, because a handler that disposes late is an ordinary race between a
/// frame and a window closing rather than a caller's mistake.
/// </para>
/// </remarks>
public readonly struct FrameRequest : IDisposable
{
    private readonly FrameRequestRegistration? _registration;

    internal FrameRequest(FrameRequestRegistration registration) => _registration = registration;

    /// <summary>The registration this token names, or null for <c>default</c>.</summary>
    internal FrameRequestRegistration? Registration => _registration;

    /// <summary>
    /// True while the registration still exists and the manager that owns it still does. False
    /// afterwards, and on <c>default(FrameRequest)</c>.
    /// </summary>
    public bool IsPending => _registration is { IsPending: true };

    /// <summary>
    /// Removes the registration. Does nothing when it is already removed, when the manager has been
    /// disposed, or when this is <c>default(FrameRequest)</c>. Never throws.
    /// </summary>
    public void Dispose()
    {
        if (_registration is { Manager: { } manager })
        {
            manager.RemoveFrameRequestedHandler(this);
        }
    }
}

/// <summary>
/// The state one <see cref="FrameRequest"/> names: which manager and registration it belongs to.
/// It is released when the registration is removed or the manager is disposed, which is what makes
/// both a stale token and a copied token safe.
/// </summary>
internal sealed class FrameRequestRegistration
{
    internal FrameRequestRegistration(FrameRequestHandlers handlers, IFrameRequestManager manager, long id)
    {
        Handlers = handlers;
        Manager = manager;
        Id = id;
    }

    internal long Id { get; }

    /// <summary>The set this registration belongs to, for an ownership check on removal.</summary>
    internal FrameRequestHandlers? Handlers { get; private set; }

    internal IFrameRequestManager? Manager { get; private set; }

    internal bool IsPending => Manager is not null;

    /// <summary>Marks the registration gone. The token then reads false and disposes to nothing.</summary>
    internal void Release()
    {
        Manager = null;
        Handlers = null;
    }
}

/// <summary>
/// The part of an <see cref="IFrameRequestManager"/> that is the same on every platform: an
/// ordered set of handlers, one token per registration, and a dispatch that isolates each handler.
/// </summary>
/// <remarks>
/// <para>
/// A manager owns one of these and does the platform work around it: attaching the facility when
/// <see cref="Count"/> goes from zero to one and releasing it synchronously when the last removal
/// takes it back to zero. The count is the contract a test can assert without a display.
/// </para>
/// <para>
/// Dispatch walks the registrations in order and guards each one, so a handler that throws is
/// reported through <see cref="Application.HandleNativeBoundary"/> and the rest of the frame still
/// runs - the failure stays local to the handler that caused it, and that handler stays registered.
/// A handler removed during a frame is skipped and compacted afterwards, so the dispatch itself
/// allocates nothing. A handler added during a frame starts on the next one. A dispatch that
/// arrives while one is already running is ignored: a handler that opens a modal dialog runs a
/// nested loop, and both GTK and AppKit deliver frames from inside it - the handlers are already
/// running for that frame, and running them again inside it would advance every registration
/// twice for one thing the display showed once.
/// </para>
/// <para>
/// <see cref="ForceDispatch"/> is the same walk for a tick the caller asked for rather than one the
/// display announced, and it refuses the two cases a real frame coalesces instead: a call from
/// another thread, and a call from inside a dispatch. A coalesced real frame is right - two
/// announcements of one displayed frame are one frame - while a caller who asks twice, or from the
/// wrong thread, has made a mistake that silently doing nothing would hide.
/// </para>
/// </remarks>
internal sealed class FrameRequestHandlers
{
    private sealed class Entry(FrameRequestRegistration registration, Action handler)
    {
        internal FrameRequestRegistration Registration { get; } = registration;
        internal Action Handler { get; } = handler;
        internal bool Removed { get; set; }
    }

    private readonly IFrameRequestManager _owner;
    private readonly List<Entry> _entries = [];
    private long _nextId;
    private bool _dispatching;

    internal FrameRequestHandlers(IFrameRequestManager owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        _owner = owner;
    }

    /// <summary>How many live registrations the manager holds.</summary>
    internal int Count { get; private set; }

    /// <summary>Adds <paramref name="handler"/> and returns the token that removes it.</summary>
    internal FrameRequest Add(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        long id = ++_nextId;
        var registration = new FrameRequestRegistration(this, _owner, id);
        _entries.Add(new Entry(registration, handler));
        Count++;
        return new FrameRequest(registration);
    }

    /// <summary>
    /// Removes the registration <paramref name="request"/> names. Returns true when this call was
    /// the one that removed it; false for a stale, foreign or <c>default</c> token.
    /// </summary>
    internal bool Remove(FrameRequest request)
    {
        if (request.Registration is not { IsPending: true } registration ||
            !ReferenceEquals(registration.Handlers, this))
        {
            return false;
        }

        registration.Release();

        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];

            if (!ReferenceEquals(entry.Registration, registration))
            {
                continue;
            }

            if (_dispatching)
            {
                // The frame's walk is using the list; the entry is skipped from now on and
                // compacted when the walk is over.
                entry.Removed = true;
            }
            else
            {
                _entries.RemoveAt(i);
            }

            Count--;
            return true;
        }

        // The token belonged to this set but its entry is already gone. Cannot happen through the
        // public surface; reporting no removal keeps the counter honest if it ever does.
        return false;
    }

    /// <summary>Runs every live handler once, in registration order, one guard each.</summary>
    internal void Dispatch()
    {
        // A frame that arrives from a nested loop while the handlers are running is the same frame:
        // it is dropped rather than delivered twice.
        if (Count == 0 || _dispatching)
        {
            return;
        }

        DispatchGuarded();
    }

    /// <summary>
    /// Runs every live handler once, now, on the calling thread - a tick the caller asked for rather
    /// than one the display announced.
    /// </summary>
    /// <remarks>
    /// Nothing about the platform is touched: no frame is queued, no pending flag is set, no
    /// callback is asked for, so a real frame already in flight is still delivered and the next
    /// composition pass still happens. Both refusals are caller mistakes with no safe default - a
    /// thread that cannot run the handlers, and a dispatch that would run them twice - and each
    /// names the rule rather than doing something plausible.
    /// </remarks>
    internal void ForceDispatch()
    {
        VerifyUiThread();

        if (_dispatching)
        {
            throw new InvalidOperationException(
                "IFrameRequestManager.ForceTick was called from inside a frame dispatch. The handlers for "
                + "that dispatch are already running, so a forced tick does not nest: the next tick is the "
                + "one the display delivers, or another call made once this one returns.");
        }

        if (Count == 0)
        {
            return;
        }

        DispatchGuarded();
    }

    /// <summary>
    /// Refuses a forced tick from a thread that could not run the handlers. The UI thread is the one
    /// <see cref="Application.CheckAccess"/> names, which is the definition every other thread check
    /// in the library uses; with no application in the process there is no UI thread to own - a
    /// window scope built by hand has no loop - and saying so is clearer than trusting the caller.
    /// </summary>
    private static void VerifyUiThread()
    {
        const string rule =
            "IFrameRequestManager.ForceTick runs the window's frame handlers on the calling thread, and they "
            + "are documented to run on the UI thread, where a handler may touch controls. ";

        if (Application.Current is not { } application)
        {
            throw new InvalidOperationException(
                rule + "This process has no application, so no thread is its UI thread. A forced tick needs the "
                + "application that owns the window's scope.");
        }

        if (application.CheckAccess())
        {
            return;
        }

        throw new InvalidOperationException(
            rule + "The calling thread is not the UI thread. Marshal to it first - Application.Invoke, or "
            + "Application.BeginInvoke and then the work that runs there - and force the tick from the UI "
            + "thread itself.");
    }

    /// <summary>The walk both entry points share, with the dispatch guard set for its duration.</summary>
    private void DispatchGuarded()
    {
        _dispatching = true;

        try
        {
            // The count is read once: a handler that registers another one starts it on the next
            // frame, which is the same rule a frame's own additions follow.
            int count = _entries.Count;

            for (var i = 0; i < count; i++)
            {
                var entry = _entries[i];

                if (entry.Removed)
                {
                    continue;
                }

                try
                {
                    entry.Handler();
                }
                catch (Exception ex)
                {
                    Application.HandleNativeBoundary(ex);
                }
            }
        }
        finally
        {
            _dispatching = false;

            if (_entries.Exists(static entry => entry.Removed))
            {
                _entries.RemoveAll(static entry => entry.Removed);
            }
        }
    }

    /// <summary>
    /// Releases every token and forgets every handler. A manager calls this from its own
    /// <c>Dispose</c>, which is what makes a token held past its window's close read false and
    /// dispose to nothing.
    /// </summary>
    internal void Clear()
    {
        foreach (var entry in _entries)
        {
            entry.Registration.Release();
        }

        _entries.Clear();
        Count = 0;
    }
}
