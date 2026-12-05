namespace Kolvir.Feature.Automation;

/// <summary>
/// The process-wide count of painted frames that <c>sync</c> waits on.
/// </summary>
/// <remarks>
/// <para>
/// The count is fed by <see cref="UiHost.AddFramePaintedHandler"/> on every window the application
/// opens, so it describes frames the application actually painted rather than time that passed.
/// That is the whole difference between a script that says "do this, then look" and one that
/// sleeps: a sleep guesses how long a layout and a paint take, and this does not.
/// </para>
/// <para>
/// Frames are recorded on the UI thread and waited on by a socket thread, so the count is guarded
/// and the waiters are woken with an event rather than polled. The UI thread only ever takes the
/// lock for the increment and the set, which is why a `sync` client cannot slow a frame down.
/// </para>
/// </remarks>
internal sealed class FrameClock
{
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _painted = new(initialState: false);
    private long _count;

    /// <summary>How many frames have been painted since the server attached.</summary>
    public long Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    /// <summary>Records one painted frame and wakes every waiter.</summary>
    public void RecordFrame()
    {
        lock (_gate)
        {
            _count++;
            _painted.Set();
        }
    }

    /// <summary>
    /// Waits until a frame is painted after the call, and reports the count it settled at.
    /// </summary>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="stopping">Cancelled when the server stops; a wait that is cancelled returns false.</param>
    /// <param name="frame">The frame count observed, whether or not the wait succeeded.</param>
    /// <returns>True when a frame was painted in time.</returns>
    /// <remarks>
    /// The baseline is taken inside the wait rather than by the caller, so a frame painted between
    /// the request arriving and this call still counts as the frame that was waited for. Several
    /// clients may wait at once; each one is woken by the same frame, and each reports the same
    /// count.
    /// </remarks>
    public bool TryWaitForNextFrame(TimeSpan timeout, CancellationToken stopping, out long frame)
    {
        long baseline;

        lock (_gate)
        {
            baseline = _count;
            _painted.Reset();
        }

        long deadline = Environment.TickCount64 + (long)Math.Max(0, timeout.TotalMilliseconds);

        while (true)
        {
            lock (_gate)
            {
                if (_count > baseline)
                {
                    frame = _count;
                    return true;
                }
            }

            if (stopping.IsCancellationRequested)
            {
                frame = Count;
                return false;
            }

            long remaining = deadline - Environment.TickCount64;

            if (remaining <= 0)
            {
                frame = Count;
                return false;
            }

            int signalled = WaitHandle.WaitAny(
                [_painted.WaitHandle, stopping.WaitHandle],
                (int)Math.Min(remaining, int.MaxValue));

            if (signalled == 0)
            {
                _painted.Reset();
            }
        }
    }
}
