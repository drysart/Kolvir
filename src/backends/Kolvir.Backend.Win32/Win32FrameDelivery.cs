namespace Kolvir.Backend.Win32;

/// <summary>
/// The hop from the frame thread to the UI thread: one frame in flight at a time, and the gate
/// answered both when a frame is queued and when it is delivered.
/// </summary>
/// <remarks>
/// <para>
/// A frame is queued, then waited for, so the loop's next <c>DwmFlush</c> starts only after the
/// handlers returned. That is the pacing D10's table asks for: a slow handler lowers the rate to what
/// the machine sustains, rather than letting the wait run on frames the application cannot draw. One
/// frame is in flight and none is accumulated - the second arriver finds the flag set and is dropped,
/// which is what a busy UI thread gets - so a frame the machine cannot draw is not a frame.
/// </para>
/// <para>
/// The gate is answered in both places on purpose. Asking before the frame is queued keeps a
/// minimised or cloaked window off the UI thread entirely; asking again before the handlers run is
/// what makes "a frame that will not be shown is not delivered" true for a window that was hidden
/// while its frame was waiting. One frame can still be in hand when a window is hidden - the
/// question is answered at an instant, and the window can change just after it - which is the same
/// one-frame window AppKit's occlusion hint has.
/// </para>
/// <para>
/// The wait is a monitor rather than an event on purpose. A <see cref="ManualResetEventSlim"/> that
/// actually blocked would create a kernel event for every window that ever animated, and nothing
/// here has a moment at which it can safely be disposed - a frame can still be delivered after its
/// window's manager has gone. A lock and a generation count allocate nothing, own no handle, and need
/// no lifetime. <see cref="Reset"/> advances the generation too, which is what stops a teardown
/// waiting on a frame its window will never show: without it the frame thread would be waiting on a
/// UI thread that is waiting for it to stop.
/// </para>
/// </remarks>
internal sealed class Win32FrameDelivery
{
    /// <summary>How long a frame is waited for before the loop gives up and coalesces instead.</summary>
    /// <remarks>
    /// A safety valve rather than part of the pacing: a UI thread that has stopped pumping must not
    /// wedge the frame thread for the life of the process. A handler slower than this is one the loop
    /// stops waiting for, so the delivered rate falls back to one frame per compositor pass until the
    /// UI thread catches up. Ordinary handlers are milliseconds, and delivery is what ends the wait
    /// in every normal frame.
    /// </remarks>
    private static readonly TimeSpan DeliveryTimeout = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly Func<bool> _canDeliver;
    private readonly Func<Action, bool> _post;
    private readonly Action _dispatch;

    /// <summary>The queued callback, cached so queueing a frame allocates nothing of its own.</summary>
    private readonly Action _deliver;

    /// <summary>Advanced by every delivery and every reset, which is what releases the wait.</summary>
    private long _generation;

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
    /// One compositor frame, on the frame thread. Queues it and returns when it has been delivered,
    /// so the caller's next wait starts after the handlers returned.
    /// </summary>
    internal void FrameArrived()
    {
        if (!_canDeliver() || Interlocked.Exchange(ref _pending, 1) != 0)
        {
            return;
        }

        // Read before the post, so a release that lands between queueing and waiting is still seen:
        // the generation has moved on and there is nothing left to wait for.
        long generation;

        lock (_gate)
        {
            generation = _generation;
        }

        try
        {
            if (!_post(_deliver))
            {
                Interlocked.Exchange(ref _pending, 0);
                return;
            }
        }
        catch
        {
            // A frame that was never queued has nothing to wait for, and leaving the flag set would
            // stop this window from ever queueing one again.
            Interlocked.Exchange(ref _pending, 0);
            throw;
        }

        Wait(generation);
    }

    /// <summary>
    /// Forgets a queued frame and releases the wait, so a registration made after the last one was
    /// removed can queue a frame of its own and a teardown cannot wait on a frame that will never
    /// run. Called when the last handler goes.
    /// </summary>
    internal void Reset()
    {
        Interlocked.Exchange(ref _pending, 0);
        Release();
    }

    private void OnDelivered()
    {
        Interlocked.Exchange(ref _pending, 0);

        try
        {
            if (_canDeliver())
            {
                _dispatch();
            }
        }
        finally
        {
            // Released even when a handler's failure escaped, because the frame thread must not be
            // left waiting on a frame that is over whatever the handlers did.
            Release();
        }
    }

    private void Wait(long generation)
    {
        var deadline = Environment.TickCount64 + (long)DeliveryTimeout.TotalMilliseconds;

        lock (_gate)
        {
            while (_generation == generation)
            {
                var left = deadline - Environment.TickCount64;

                if (left <= 0 || !Monitor.Wait(_gate, (int)left))
                {
                    return;
                }
            }
        }
    }

    private void Release()
    {
        lock (_gate)
        {
            _generation++;
            Monitor.PulseAll(_gate);
        }
    }
}
