namespace Kolvir.Backend.Win32;

/// <summary>
/// The hop from the frame thread to the UI thread: one frame in flight at a time, posted and let go
/// rather than waited for.
/// </summary>
/// <remarks>
/// <para>
/// A frame is queued and the loop moves on. The flag is what bounds the hop - the next arriver finds
/// it set and is dropped, which is what a busy UI thread gets - so at most one frame is ever waiting
/// on the UI thread and none is accumulated. A frame that arrives while one is still queued is not a
/// frame: the UI thread has not drawn the one it holds yet, and queueing a second would only ask it
/// to draw the same picture twice.
/// </para>
/// <para>
/// <b>Why the loop does not wait for the delivery.</b> It used to: the frame thread queued a frame and
/// then blocked on a monitor until the handlers returned, so the next <c>DwmFlush</c> started on work
/// the UI thread had finished. That pacing is right at a rate where a paint fits inside one
/// composition pass, and it is quantised in the wrong direction at a rate where it does not: a
/// delivery that overruns the pass boundary pushes the next flush to the following pass, so the
/// delivered period can only be a whole multiple of the pass. At 240 Hz (a 4.17 ms pass) a paint that
/// takes a little over 4.17 ms lands alternately on one pass and two - 4.17, 8.34, 4.17 ms - which is a
/// stutter at half the panel's rate rather than a smooth lower rate. Posting and letting go removes the
/// quantisation: the frame thread keeps asking the compositor for a frame, a busy UI thread drops the
/// ones it cannot take, and the handlers - which advance by measured elapsed time, not by count - run
/// at whatever rate the UI thread actually sustains.
/// </para>
/// <para>
/// The promise the wait was there to keep is still kept. A slow handler still lowers the rate, because
/// the flag is only cleared when the UI thread takes the frame; what changes is that the rate is the UI
/// thread's own, not the UI thread's rounded up to the next composition pass. Nothing can pile up: the
/// flag is the bound, and it is one.
/// </para>
/// <para>
/// The gate is answered twice on purpose. Asking before the frame is posted keeps a minimised or
/// cloaked window off the UI thread entirely; asking again before the handlers run is what makes "a
/// frame that will not be shown is not delivered" true for a window that was hidden while its frame
/// was queued. One frame can still be in hand when a window is hidden - the question is answered at an
/// instant, and the window can change just after it - which is the same one-frame window AppKit's
/// occlusion hint has.
/// </para>
/// <para>
/// The bound is a flag and an exchange, with no wait: teardown cannot be left waiting on a frame its
/// window will never show, and nothing here allocates, owns a handle, or needs a lifetime.
/// </para>
/// </remarks>
internal sealed class Win32FrameDelivery
{
    private readonly Func<bool> _canDeliver;
    private readonly Func<Action, bool> _post;
    private readonly Action _dispatch;

    /// <summary>The queued callback, cached so queueing a frame allocates nothing of its own.</summary>
    private readonly Action _deliver;

    /// <summary>Set while a frame is waiting on the UI thread, which is what bounds the hop at one.</summary>
    private int _pending;

    /// <summary>
    /// Creates the hop.
    /// </summary>
    /// <param name="canDeliver">The gate: true when this window can show a frame right now.</param>
    /// <param name="post">
    /// Queues a callback on the UI thread and says whether it was queued. Called from the frame
    /// thread; false means there is no UI thread to run it on.
    /// </param>
    /// <param name="dispatch">Runs the frame's handlers; it is called on the UI thread.</param>
    internal Win32FrameDelivery(Func<bool> canDeliver, Func<Action, bool> post, Action dispatch)
    {
        ArgumentNullException.ThrowIfNull(canDeliver);
        ArgumentNullException.ThrowIfNull(post);
        ArgumentNullException.ThrowIfNull(dispatch);

        _canDeliver = canDeliver;
        _post = post;
        _dispatch = dispatch;
        _deliver = OnDelivered;
    }

    /// <summary>
    /// One compositor frame, on the frame thread: queues it if nothing is already queued, and returns
    /// without waiting for it to be delivered.
    /// </summary>
    internal void FrameArrived()
    {
        // The flag before the gate: a frame already in flight makes this one a coalesced frame, and
        // asking a window for an answer that is about to be discarded costs two native queries per
        // composition pass for nothing.
        if (Interlocked.Exchange(ref _pending, 1) != 0)
        {
            return;
        }

        if (!_canDeliver())
        {
            Interlocked.Exchange(ref _pending, 0);
            return;
        }

        try
        {
            if (!_post(_deliver))
            {
                Interlocked.Exchange(ref _pending, 0);
            }
        }
        catch
        {
            // A frame that was never queued has nothing to wait for, and leaving the flag set would
            // stop this window from ever queueing one again.
            Interlocked.Exchange(ref _pending, 0);
            throw;
        }
    }

    /// <summary>
    /// Forgets a queued frame, so a registration made after the last one was removed can queue a
    /// frame of its own and a teardown does not leave a flag set for the window's next life.
    /// </summary>
    internal void Reset() => Interlocked.Exchange(ref _pending, 0);

    private void OnDelivered()
    {
        // Cleared before the handlers run, so the frame thread may queue the next frame while this
        // one is drawn: it is a queued message on the same thread, so it cannot run re-entrantly.
        Interlocked.Exchange(ref _pending, 0);

        if (_canDeliver())
        {
            _dispatch();
        }
    }
}
