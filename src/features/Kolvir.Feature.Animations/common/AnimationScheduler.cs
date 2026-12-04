namespace Kolvir.Feature.Animations;

/// <summary>
/// The one frame clock an application's animations share: every <see cref="AnimationSet"/>
/// attaches to it, it advances all of them from the frames their window provides, and it runs no
/// timer at all while nothing is animating.
/// </summary>
/// <remarks>
/// <para>
/// <c>AddAnimations()</c> registers one of these as a singleton, which is the whole opt-in: an
/// application that does not call it has no scheduler, no clock and no animation code in its
/// executable. One clock for the application rather than one per control is what makes a scene of
/// several animations move together instead of each drifting on its own timer, and it is the reason
/// the request asked for an application-level scheduler rather than a per-set one.
/// </para>
/// <para>
/// <b>The frames are per window.</b> A set that knows its window - built with
/// <see cref="AnimationSet(AnimationScheduler, Window?)"/> or <see cref="AnimationSet(Window)"/> -
/// asks that window's scope for an <see cref="IFrameRequestManager"/> and, when there is one, is
/// driven by an <see cref="IAnimationFrameSource"/> over it. The scheduler keeps one source per
/// window and a source's tick advances the sets attached to its own window and nothing else, so two
/// windows at different rates each animate at what their display can show. A set with no window, a
/// window whose scope has no manager (the headless backend registers none), and a backend that
/// declines all keep the timer, which is the clock that always works. The binding is made when a
/// set attaches and a set never changes clock: a set started with no window stays on the fallback
/// for its whole life, including after a pause and a restart.
/// </para>
/// <para>
/// <b>Idle means no timer.</b> A source starts when the first set for it starts and stops when the
/// last one finishes, pauses or is disposed, so an application sitting still runs nothing - the rule
/// <c>CONTROLS-TODO.md</c> section 2 applies to everything time-based in the library. The two edges
/// that are easy to get wrong are handled here rather than in the set:
/// </para>
/// <list type="bullet">
/// <item>A set that finishes inside a frame detaches itself while the frame is still running, so the
/// decision to stop is taken once, at the end of the frame, against the sets that are still running.
/// A set that started from another animation's callback during that same frame therefore keeps the
/// clock alive instead of losing a race with the stop.</item>
/// <item>A set that starts while its clock is already running attaches without asking for another
/// <see cref="IAnimationFrameSource.Start"/>, so a callback that starts an animation cannot
/// restart the wait underneath the frame it is running in.</item>
/// </list>
/// <para>
/// A window that closes takes its sets with it: the scheduler calls <see cref="AnimationSet.End"/>
/// on every set attached to that window, so the finished handler runs and a disposed control is not
/// left mid-glide.
/// </para>
/// <para>
/// One consequence is worth stating because it is observable: a set that finishes inside a frame
/// runs its finished handler before the frame is over, so <see cref="IsRunning"/> still reports true
/// from inside that handler and the clock stops when the frame returns. A set that finishes outside
/// a frame - from <see cref="AnimationSet.End"/> called by application code, say - stops the
/// clock before the call returns. The visible difference is only in that instant; what matters is
/// that no frame is ever cut short and that the clock is never stopped and started again for one
/// frame's worth of work.
/// </para>
/// <para>
/// Time comes from a <see cref="System.TimeProvider"/> rather than from a frame counter, so a frame
/// the platform is late for makes the animation skip ahead instead of slowing down, and so a test
/// can move time by hand and drive a whole animation without sleeping. The wait itself comes from an
/// <see cref="IAnimationFrameSource"/>, which is the second seam and the one a test owns when it
/// wants to decide exactly when a frame happens. A window's source is an
/// <see cref="IFrameRequestManager"/> when the window has one, and the timer otherwise.
/// </para>
/// <para>
/// Every member is UI-thread only, apart from <see cref="Dispose"/>, which is safe from any thread.
/// </para>
/// </remarks>
public sealed class AnimationScheduler : IDisposable
{
    private readonly List<AnimationSet> _sets = [];
    private readonly Dictionary<AnimationSet, FrameSourceSlot> _slots = [];
    private readonly Dictionary<Window, FrameSourceSlot> _windows = [];
    private readonly Dictionary<Window, IDisposable> _windowClosings = [];
    private readonly FrameSourceSlot _fallback;
    private TimeSpan _frameInterval = DefaultFrameInterval;
    private bool _clockRunning;
    private bool _ticking;
    private bool _disposed;

    /// <summary>Creates a scheduler that reads the system clock and waits with an <see cref="Timer"/>.</summary>
    public AnimationScheduler()
        : this(TimeProvider.System, new AnimationTimerFrameSource())
    {
    }

    /// <summary>Creates a scheduler over a clock and a frame source, for an application or a test that owns them.</summary>
    /// <param name="time">The clock the timeline is measured against.</param>
    /// <param name="frames">
    /// The fallback wait: what a set with no window, and a window with no frame request manager,
    /// is driven by. The scheduler owns it and disposes it.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="time"/> or <paramref name="frames"/> is null.</exception>
    public AnimationScheduler(TimeProvider time, IAnimationFrameSource frames)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(frames);

        Time = time;
        _fallback = new FrameSourceSlot(this, frames);
    }

    /// <summary>
    /// How often the fallback clock ticks: sixty a second, which is a frame per screen refresh on
    /// the displays most applications run on and is smooth enough that a short animation does not
    /// visibly step.
    /// </summary>
    /// <remarks>
    /// This is the timer's default and nothing else. A window whose scope provides an
    /// <see cref="IFrameRequestManager"/> ticks at the display's rate, so this interval neither
    /// describes nor affects it; it is what a test sets to make the timer path deterministic and
    /// what an application changes when the fallback is the clock it has.
    /// </remarks>
    public static TimeSpan DefaultFrameInterval { get; } = TimeSpan.FromSeconds(1d / 60d);

    /// <summary>The clock the timeline is measured against.</summary>
    public TimeProvider Time { get; }

    /// <summary>
    /// The time between frames of the fallback clock. Changing it while that clock is running
    /// restarts its wait at the new interval, so its next frame arrives a whole new interval later.
    /// </summary>
    /// <remarks>
    /// It has no effect on a set whose window provides an <see cref="IFrameRequestManager"/>: the
    /// display's rate is the platform's to choose, and the interval the adapter is given is ignored.
    /// The property is the fallback's only, which is why it keeps its name - a replacement that
    /// affects one clock is a smaller change than a second name for the same thing.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public TimeSpan FrameInterval
    {
        get => _frameInterval;
        set
        {
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The frame interval must be positive.");
            }

            _frameInterval = value;

            // Only the fallback is a timer. A window's clock is the display's and is not restarted
            // by an interval it does not read.
            if (_fallback.Running)
            {
                _fallback.Source.Start(_frameInterval, _fallback.Tick);
            }
        }
    }

    /// <summary>
    /// True while the application is running a frame clock, i.e. while at least one animation set is
    /// running. False on an idle application, which is the whole point of the scheduler.
    /// </summary>
    public bool IsRunning => _clockRunning;

    /// <summary>How many animation sets the clocks are currently advancing.</summary>
    internal int RunningSetCount => _sets.Count;

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _sets.Clear();
        _slots.Clear();

        foreach (var closing in _windowClosings.Values)
        {
            closing.Dispose();
        }

        _windowClosings.Clear();

        foreach (var slot in _windows.Values)
        {
            if (!ReferenceEquals(slot, _fallback))
            {
                slot.Running = false;
                slot.Source.Dispose();
            }
        }

        _windows.Clear();

        _clockRunning = false;
        _fallback.Running = false;
        _fallback.Source.Dispose();
    }

    /// <summary>
    /// The scheduler the running application registered with <c>AddAnimations()</c>, or null when it
    /// registered none - which is what a feature asks before it starts an animation, because a
    /// feature that animates has to snap when the application never opted in.
    /// </summary>
    internal static AnimationScheduler? FindRegistered() =>
        Application.Current?.Services.GetService(typeof(AnimationScheduler)) as AnimationScheduler;

    /// <summary>Adds <paramref name="set"/> to its frame source and starts that clock if it is not running.</summary>
    /// <param name="set">The set that has just started or resumed.</param>
    internal void Attach(AnimationSet set)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_sets.Contains(set))
        {
            return;
        }

        _sets.Add(set);

        var slot = SlotFor(set);
        _slots[set] = slot;
        slot.Sets.Add(set);

        EnsureRunning(slot);
    }

    /// <summary>Removes <paramref name="set"/> from its frame source, stopping it when it was the last one.</summary>
    /// <param name="set">The set that finished, paused or was disposed.</param>
    internal void Detach(AnimationSet set)
    {
        if (_disposed || !_sets.Remove(set))
        {
            return;
        }

        if (!_slots.Remove(set, out var slot))
        {
            return;
        }

        slot.Sets.Remove(set);
        StopIfIdle(slot);
    }

    /// <summary>
    /// The clock <paramref name="set"/> is bound to: its window's manager when the window has one,
    /// and the fallback otherwise. The answer is stable for the set's life because the window does
    /// not change and a window's manager does not either.
    /// </summary>
    private FrameSourceSlot SlotFor(AnimationSet set)
    {
        if (set.Window is not { } window || window.IsClosed)
        {
            return _fallback;
        }

        if (_windows.TryGetValue(window, out var existing))
        {
            return existing;
        }

        var manager = window.Services.GetService(typeof(IFrameRequestManager)) as IFrameRequestManager;
        var slot = manager is null
            ? _fallback
            : new FrameSourceSlot(this, new FrameRequestFrameSource(manager));

        // The subscription exists whether the window uses the manager or the fallback: a closing
        // window ends its sets either way, and a set left on a shared timer after its control was
        // disposed would advance a tree that no longer exists.
        _windows.Add(window, slot);
        _windowClosings.Add(window, window.AddClosedHandler(_ => OnWindowClosed(window)));
        return slot;
    }

    private void OnWindowClosed(Window window)
    {
        if (!_windows.Remove(window, out var slot))
        {
            return;
        }

        if (_windowClosings.Remove(window, out var closing))
        {
            closing.Dispose();
        }

        // A snapshot: End detaches the set, which changes the list being walked.
        if (_sets.Count > 0)
        {
            foreach (var set in _sets.ToArray())
            {
                if (ReferenceEquals(set.Window, window))
                {
                    set.End();
                }
            }
        }

        if (!ReferenceEquals(slot, _fallback))
        {
            slot.Running = false;
            slot.Source.Stop();
            slot.Source.Dispose();
        }

        _clockRunning = AnyRunning();
    }

    private void EnsureRunning(FrameSourceSlot slot)
    {
        if (slot.Running || slot.Sets.Count == 0)
        {
            return;
        }

        // Set before asking for the wait: a frame source that ticks from Start would otherwise see
        // a clock that does not believe it is running.
        slot.Running = true;
        _clockRunning = true;
        slot.Source.Start(_frameInterval, slot.Tick);
    }

    private void StopIfIdle(FrameSourceSlot slot)
    {
        // A set finishing inside a frame takes the last entry out of the list while the frame is
        // still walking it. Stopping there would cut the frame short and, worse, would stop the
        // clock just before a callback that is about to start another set. The decision is taken
        // once, by the tick, after every set has had its frame.
        if (!slot.Running || _ticking || slot.Sets.Count != 0)
        {
            return;
        }

        slot.Running = false;
        slot.Source.Stop();
        _clockRunning = AnyRunning();
    }

    private bool AnyRunning()
    {
        if (_fallback.Running)
        {
            return true;
        }

        foreach (var slot in _windows.Values)
        {
            if (!ReferenceEquals(slot, _fallback) && slot.Running)
            {
                return true;
            }
        }

        return false;
    }

    private void Tick(FrameSourceSlot slot)
    {
        if (_disposed || _ticking)
        {
            return;
        }

        _ticking = true;

        try
        {
            if (slot.Sets.Count > 0)
            {
                // A snapshot, because a callback may finish its own set or start another one, and
                // neither should change who gets this frame.
                foreach (var set in slot.Sets.ToArray())
                {
                    set.Advance();
                }
            }
        }
        finally
        {
            _ticking = false;
        }

        StopIfIdle(slot);
    }

    /// <summary>
    /// One frame source and the sets it drives. The fallback is one slot shared by every set that
    /// has no window clock; a window with a manager gets a slot of its own.
    /// </summary>
    private sealed class FrameSourceSlot
    {
        internal FrameSourceSlot(AnimationScheduler scheduler, IAnimationFrameSource source)
        {
            Source = source;
            Tick = () => scheduler.Tick(this);
        }

        internal IAnimationFrameSource Source { get; }

        internal List<AnimationSet> Sets { get; } = [];

        internal bool Running { get; set; }

        /// <summary>A per-slot callback, made once rather than per start.</summary>
        internal Action Tick { get; }
    }
}
