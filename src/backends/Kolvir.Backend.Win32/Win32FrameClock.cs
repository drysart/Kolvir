namespace Kolvir.Backend.Win32;

/// <summary>
/// The application's one frame thread: a loop on <c>DwmFlush</c> that starts with the first
/// subscription anywhere in the application and is joined with the last.
/// </summary>
/// <remarks>
/// <para>
/// D10 chooses <c>DwmFlush</c> because it waits on the desktop's composition pass rather than on one
/// window's display, so one wait serves every window and therefore one thread serves the
/// application. That thread is the largest thing this feature owns, which is why its lifetime is the
/// resource claim D11 makes: created by the first subscription and joined - not idled, not pooled -
/// when the last one is released, so a process that animates nothing has no thread of ours at all,
/// and a cycle of add, remove, add leaves one thread rather than two.
/// </para>
/// <para>
/// A subscription's callback runs on this thread. It must not touch a control: a window's manager
/// uses it to answer its visibility gate and queue at most one frame on the UI thread - it does not
/// wait for that frame, because waiting would quantise the delivered rate to whole composition
/// passes (D10's correction) - and nothing else. Because this thread never blocks on the UI thread,
/// the rate a window's handlers run at is the UI thread's own rate rather than that rate rounded up
/// to the next pass, and the loop cannot be wedged by a thread that has stopped pumping.
/// </para>
/// <para>
/// The thread is a background thread as a safety net rather than as the lifetime rule: the join on
/// the last release is what ends it, and the flag only means that a process which exits without
/// disposing its container is not held open by a wait with nowhere left to deliver.
/// </para>
/// </remarks>
internal sealed class Win32FrameClock : IDisposable
{
    /// <summary>How long the loop pauses after a failed wait before trying again.</summary>
    /// <remarks>
    /// A failed wait produced no frame, so nothing is dispatched; the pause is what keeps the loop
    /// from spinning on a call that has stopped waiting.
    /// </remarks>
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMilliseconds(16);

    private readonly IWin32FrameInterop _interop;
    private readonly object _gate = new();
    private readonly List<Subscription> _subscriptions = [];

    /// <summary>
    /// The callbacks as a snapshot the worker walks without taking the lock and without allocating.
    /// Replaced when a subscription is added or removed - on the UI thread, never during a walk -
    /// which is what keeps a frame free of allocations and of lock contention.
    /// </summary>
    private Action[] _frames = [];

    private Thread? _thread;
    private bool _disposed;
    private volatile bool _stopping;

    internal Win32FrameClock(IWin32FrameInterop interop)
    {
        ArgumentNullException.ThrowIfNull(interop);
        _interop = interop;
    }

    /// <summary>
    /// The loop's thread while one is running, and null once the loop has been stopped. A test seam
    /// for the join on the last release.
    /// </summary>
    /// <remarks>
    /// It is assigned before the thread is started, so a caller that reads it after a subscription
    /// has the thread that subscription created - and one that reads it after the release finds the
    /// thread stopped. A joined thread is not alive, which is a fact a test can assert rather than a
    /// wait count sampled over a window.
    /// </remarks>
    internal Thread? FrameThread => Volatile.Read(ref _thread);

    /// <summary>
    /// Adds <paramref name="frame"/> and starts the application's frame thread if this is the first
    /// subscription.
    /// </summary>
    /// <param name="frame">The callback, run once per frame on the frame thread.</param>
    /// <returns>The token that removes the callback and, when it was the last, ends the thread.</returns>
    /// <remarks>UI-thread only, like every member of <see cref="IFrameRequestManager"/>.</remarks>
    internal IDisposable Subscribe(Action frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        Subscription subscription;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            subscription = new Subscription(this, frame);
            _subscriptions.Add(subscription);
            Volatile.Write(ref _frames, Snapshot());

            if (_subscriptions.Count == 1)
            {
                Start();
            }
        }

        return subscription;
    }

    /// <summary>
    /// Ends the loop and joins the thread when it has one. Idempotent, and it keeps working after
    /// the container has torn down - a window's scope can be disposed after the clock's, in which
    /// case there is no thread left to join.
    /// </summary>
    public void Dispose()
    {
        Thread? thread;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            foreach (var subscription in _subscriptions)
            {
                subscription.Release();
            }

            _subscriptions.Clear();
            Volatile.Write(ref _frames, []);

            thread = Stop();
        }

        Join(thread);
    }

    private void Start()
    {
        _stopping = false;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "Kolvir frame clock",
        };

        _thread.Start();
    }

    private void Run()
    {
        while (!_stopping)
        {
            if (!_interop.WaitForFrame())
            {
                // The compositor went away after the clock was chosen - composition turned off, or
                // DWM stopped answering. There is no frame to deliver, so none is delivered, and the
                // pause keeps the loop from spinning. Falling back to the timer here is not this
                // manager's decision: the scheduler picked this clock when the set started (D18).
                Thread.Sleep(FailureBackoff);
                continue;
            }

            var frames = Volatile.Read(ref _frames);

            foreach (var frame in frames)
            {
                try
                {
                    frame();
                }
                catch (Exception ex)
                {
                    // One window's callback cannot be allowed to take down the thread every other
                    // window in the application is on.
                    Application.HandleNativeBoundary(ex);
                }
            }
        }
    }

    private bool Remove(Subscription subscription)
    {
        Thread? thread;

        lock (_gate)
        {
            if (!_subscriptions.Remove(subscription))
            {
                return false;
            }

            Volatile.Write(ref _frames, Snapshot());

            if (_subscriptions.Count != 0)
            {
                return true;
            }

            thread = Stop();
        }

        // Joined outside the lock, and before this returns: the last release releases the thread
        // synchronously rather than leaving a stop flag for a thread that may never look at it.
        Join(thread);
        return true;
    }

    /// <summary>Marks the loop stopping and hands back the thread to join. Called under the lock.</summary>
    private Thread? Stop()
    {
        _stopping = true;

        var thread = _thread;
        _thread = null;
        return thread;
    }

    private void Join(Thread? thread)
    {
        // The wait is bounded by one composition pass, so this returns in a frame's time. A thread
        // cannot join itself, which is the one case a callback could reach this from: it stops the
        // loop and the loop exits on its own next check instead of deadlocking here.
        if (thread is not null && thread != Thread.CurrentThread)
        {
            thread.Join();
        }
    }

    private Action[] Snapshot()
    {
        var frames = new Action[_subscriptions.Count];

        for (var i = 0; i < frames.Length; i++)
        {
            frames[i] = _subscriptions[i].Frame;
        }

        return frames;
    }

    /// <summary>One window's place on the clock. Disposing it is the same as releasing it.</summary>
    private sealed class Subscription(Win32FrameClock clock, Action frame) : IDisposable
    {
        private Win32FrameClock? _clock = clock;

        internal Action Frame { get; } = frame;

        /// <summary>Drops the subscription without removing it, for the clock's own disposal.</summary>
        internal void Release() => _clock = null;

        /// <remarks>
        /// A subscription whose clock is gone - because the container was disposed first - is a
        /// no-op, the same rule <see cref="FrameRequest"/> follows for the same reason: this is a
        /// race between two teardowns rather than a caller's mistake.
        /// </remarks>
        public void Dispose()
        {
            var owner = _clock;
            _clock = null;
            owner?.Remove(this);
        }
    }
}
