using SkiaSharp;

namespace Kolvir;

/// <summary>
/// An indeterminate progress spinner: a ring with a rotating arc, for work whose length is not
/// known and which a determinate <see cref="ProgressBar"/> cannot describe.
/// </summary>
/// <remarks>
/// <para>
/// It takes no input and holds no focus - it is a readout, like the progress bar - so it is neither
/// a tab stop nor focusable, and it is the application that decides whether the pointer reaches what
/// is underneath it. Pair it with <see cref="Overlay"/> when the work also has to stop the user
/// from typing into the window.
/// </para>
/// <para>
/// The sweep obeys the same rule a marquee progress bar does: it runs only while the spinner is
/// <see cref="Control.IsDisplayed"/> and <see cref="IsBusy"/>, and there is an application to drive
/// it. Hiding it, hiding a container around it, closing the window or clearing <see cref="IsBusy"/>
/// stops it, and an application with nothing busy runs nothing.
/// </para>
/// <para>
/// Its clock is the window's display when the backend offers a frame request service - the spinner
/// takes a frame from <see cref="IFrameRequestManager"/> and advances on it - and its own timer when
/// the backend offers none. It is never both. The fallback timer is paced by the rate
/// <see cref="Screen.RefreshRate"/> <em>reports</em>, which can be wrong: it is a guess made when
/// there is no frame to be told about, while the frame path is what the host actually delivers.
/// </para>
/// <para>
/// It is always a circle, whatever shape the control is: the shorter of its two sides is the
/// diameter and the ring is centred in the room that leaves, so a spinner in a wide row or a tall
/// column is round and in the middle rather than an oval stretched to the control's edges. The same
/// side sets the stroke, so a wide control does not get a heavier ring.
/// </para>
/// </remarks>
public class BusyIndicator : Control
{
    /// <summary>What the spinner uses when the platform cannot report a display rate: about 30 frames a second.</summary>
    private static readonly TimeSpan FallbackFrameInterval = TimeSpan.FromMilliseconds(30);

    private const float TurnsPerSecond = 0.9f;

    private bool _busy = true;
    private float _thickness = 3f;
    private float _phase;
    private TimeSpan? _frameInterval;
    private TimeSpan _interval = FallbackFrameInterval;
    private TimeProvider _clock = TimeProvider.System;
    private long? _timestamp;
    private Timer? _timer;
    private FrameRequest _sweepRequest;
    private Window? _sweepWindow;

    /// <summary>
    /// Creates a spinner that is busy already, with no tab stop and no focus, a 32 by 32 size and a
    /// minimum of 16 by 16.
    /// </summary>
    public BusyIndicator()
    {
        TabStop = false;
        Focusable = false;
        Padding = Kolvir.Thickness.Empty;
        MinimumSize = new SKSize(16f, 16f);
        Size = new SKSize(32f, 32f);
    }

    /// <summary>Whether the spinner is going round. Defaults to true, which is the state it is for.</summary>
    public bool IsBusy
    {
        get => _busy;
        set
        {
            if (_busy == value)
            {
                return;
            }

            _busy = value;
            UpdateSweep();
            Invalidate();
        }
    }

    /// <summary>The width of the ring, in logical pixels. Defaults to 3.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public float Thickness
    {
        get => _thickness;
        set
        {
            if (value <= 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The ring thickness must be positive.");
            }

            if (MathF.Abs(_thickness - value) < 0.01f)
            {
                return;
            }

            _thickness = value;
            Invalidate();
        }
    }

    /// <summary>
    /// How often the sweep advances. Null, the default, advances once per frame the window's display
    /// shows, or at the fallback timer's interval when the backend offers no frames.
    /// </summary>
    /// <remarks>
    /// The turn keeps its speed either way, because each advance uses the time that actually passed:
    /// this is a floor on how often the sweep advances, not the rate at which it turns. With a frame
    /// clock, the time a skipped frame leaves unspent stays on the clock and is spent by the next
    /// advance, so setting a speed throttles the repaints without slowing the spinner.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public TimeSpan? AnimationSpeed
    {
        get => _frameInterval;
        set
        {
            if (value is { } speed && speed <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The speed must be positive.");
            }

            if (_frameInterval == value)
            {
                return;
            }

            _frameInterval = value;

            if (_timer is { Enabled: true } timer)
            {
                var interval = ResolveInterval();
                if (interval != timer.Interval)
                {
                    _interval = interval;
                    timer.Interval = interval;
                }
            }
        }
    }

    /// <summary>An auto-sized spinner is its minimum size, which is what an overlay centres.</summary>
    protected override SKSize MeasureContent(SKSize availableSize) => MinimumSize;

    /// <summary>
    /// The circle the ring is drawn on, for a client area of <paramref name="bounds"/>: the shorter
    /// side of it, centred in whichever room is left, with the stroke kept inside that circle.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both axes come from the one side because a spinner is a circle. Reading the width for one and
    /// the height for the other - which is what insetting a rectangle by the stroke does - draws an
    /// oval in any control that is not square, and a spinner in a wide row or a column is not square
    /// as often as it is. The spare room is split evenly, so a circle in a rectangle sits in the
    /// middle of it rather than being stretched across it.
    /// </para>
    /// <para>
    /// The stroke is measured against that same side rather than against either edge, so a wide
    /// control does not get a heavier ring, and it is capped at half the side so the hole in the
    /// middle never closes up.
    /// </para>
    /// </remarks>
    internal static SKRect RingBounds(SKRect bounds, float thickness)
    {
        float side = MathF.Min(bounds.Width, bounds.Height);
        float stroke = MathF.Min(thickness, side / 2f);
        float radius = MathF.Max(0f, (side - stroke) / 2f);

        return new SKRect(
            bounds.MidX - radius,
            bounds.MidY - radius,
            bounds.MidX + radius,
            bounds.MidY + radius);
    }

    /// <summary>
    /// Draws the track ring and the rotating arc, and starts or stops the sweep's clock on the way,
    /// so that a host which only ever paints still animates.
    /// </summary>
    protected override void OnPaint(SKCanvas canvas, SKRect rect)
    {
        UpdateSweep();

        float thickness = MathF.Min(_thickness, MathF.Min(rect.Width, rect.Height) / 2f);
        if (thickness <= 0f)
        {
            return;
        }

        var ring = RingBounds(rect, thickness);

        if (ring.Width <= 0f || ring.Height <= 0f)
        {
            return;
        }

        var track = EffectiveEnabled ? Theme.Border : Theme.DisabledBackground;
        var arc = EffectiveEnabled ? Theme.Accent : Theme.DisabledForeground;

        using (var paint = new SKPaint
        {
            Color = track,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = thickness,
        })
        {
            // A circle rather than an oval: the ring is the whole shape, and a control that is not
            // square still shows a round spinner in the middle of it.
            canvas.DrawCircle(ring.MidX, ring.MidY, ring.Width / 2f, paint);
        }

        using (var paint = new SKPaint
        {
            Color = arc,
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = thickness,
            StrokeCap = SKStrokeCap.Round,
        })
        {
            // Three quarters of a turn of arc, rotated by the phase, which is what reads as motion
            // rather than as a ring that is merely incomplete.
            canvas.DrawArc(ring, _phase * 360f, 270f, false, paint);
        }
    }

    /// <summary>Starts or stops the sweep as the spinner comes on or goes off the screen.</summary>
    protected override void OnDisplayedChanged()
    {
        base.OnDisplayedChanged();
        UpdateSweep();
    }

    /// <summary>Starts or stops the sweep as the spinner is enabled or disabled.</summary>
    protected override void OnEnabledChanged()
    {
        base.OnEnabledChanged();
        UpdateSweep();
    }

    /// <summary>
    /// Runs the sweep only while there is something on screen to sweep and something to drive it: the
    /// window's frame request service when the backend offers one, and the fallback timer otherwise.
    /// </summary>
    /// <remarks>
    /// A spinner that is already animating in the window it is in returns immediately, which is what
    /// makes the paint-time call a no-op rather than a re-registration per frame. The window is
    /// compared rather than the manager kept: a spinner removed from one window and added to another
    /// releases the old window's frame request and takes the new window's clock on its next start.
    /// Which clock that is - frames or the timer - is asked here and not per frame.
    /// </remarks>
    private void UpdateSweep()
    {
        bool run = _busy && IsDisplayed && EffectiveEnabled && Application.Current is not null;

        if (!run)
        {
            StopSweep();
            return;
        }

        Window? window = Window;

        if ((_sweepRequest.IsPending || _timer is { Enabled: true })
            && ReferenceEquals(_sweepWindow, window))
        {
            return;
        }

        // A start, or a start in a different window. Whatever the old window gave us goes first, so
        // the spinner never holds a frame request and a running timer at the same time.
        StopSweep();
        _sweepWindow = window;

        var manager = window?.Services.GetService(typeof(IFrameRequestManager)) as IFrameRequestManager;
        if (manager is not null)
        {
            // Stamped here rather than on the first frame, so the time between the start and the
            // frame that follows it is part of the turn. The handler runs on the UI thread, and the
            // manager defers a registration made during a paint to the next frame.
            _timestamp = _clock.GetTimestamp();
            _sweepRequest = manager.AddFrameRequestedHandler(OnSweepFrame);
            return;
        }

        // No frame clock: today's timer, which is the supported path and not the exception one.
        if (_timer is null)
        {
            _interval = ResolveInterval();
            _timer = CreateTimer(_interval, OnTick);
        }
        else
        {
            _interval = ResolveInterval();
            _timer.Interval = _interval;
        }

        _timestamp = null;
        _timer.Start();
    }

    /// <summary>Stops whichever clock the spinner holds and forgets the window it was animating in.</summary>
    /// <remarks>
    /// Every member here is idempotent: a token that is already gone disposes to nothing, and a
    /// stopped timer stops nothing. That is what lets the stop edge be an unconditional call from a
    /// paint, a frame, or disposal.
    /// </remarks>
    private void StopSweep()
    {
        _sweepRequest.Dispose();
        _sweepRequest = default;
        _sweepWindow = null;

        if (_timer is { Enabled: true } timer)
        {
            timer.Stop();
        }
    }

    /// <summary>
    /// The interval the fallback timer runs at: the speed the application asked for, or the frame time
    /// of the rate the platform <em>reports</em> for the window's display.
    /// </summary>
    /// <remarks>
    /// The report can be wrong - a compositor can deliver frames at a rate the mode does not
    /// describe - which is why this is only the guess made when the spinner cannot be told about a
    /// frame. That is the fallback's whole ambition; it is not asked to match the display.
    /// </remarks>
    private TimeSpan ResolveInterval()
    {
        if (_frameInterval is { } speed)
        {
            return speed;
        }

        float rate = Host?.Window?.Screen?.RefreshRate ?? 0f;
        return rate <= 0f ? FallbackFrameInterval : TimeSpan.FromMilliseconds(Math.Max(1000.0 / rate, 1.0));
    }

    private void OnTick(object sender)
    {
        // The tree belongs to the caller, so the timer can outlive the application; once that has
        // happened it ticks inline on a pool thread, which must not touch the UI.
        if (Application.Current is null || !IsDisplayed || !_busy)
        {
            StopSweep();
            return;
        }

        // Advanced by the time that actually passed rather than by the interval that was asked for,
        // so the turn takes the same time however the platform's timer behaves.
        long now = _clock.GetTimestamp();
        TimeSpan elapsed = _timestamp is { } stamp ? _clock.GetElapsedTime(stamp, now) : _interval;
        _timestamp = now;

        AdvanceSweep(elapsed);
    }

    /// <summary>Advances the turn by <paramref name="elapsed"/> and asks for the repaint.</summary>
    private void AdvanceSweep(TimeSpan elapsed)
    {
        _phase += (float)(elapsed.TotalSeconds * TurnsPerSecond);
        if (_phase >= 1f)
        {
            _phase -= MathF.Floor(_phase);
        }

        Invalidate();
    }

    /// <summary>
    /// One frame from the window's display, which is where the sweep is driven when the backend
    /// offers a frame request service.
    /// </summary>
    /// <remarks>
    /// It runs on the UI thread before the frame's paint, so unlike the timer's tick it needs no
    /// marshalling and must not be treated as a foreign thread. A speed the application asked for is
    /// a floor on how often the sweep advances: a frame that arrives early leaves its time on the
    /// clock and the increase is spent by a later frame, so the turn keeps its real speed.
    /// </remarks>
    private void OnSweepFrame()
    {
        if (Application.Current is null || !IsDisplayed || !_busy)
        {
            StopSweep();
            return;
        }

        long now = _clock.GetTimestamp();

        // Unstamped only if a frame arrived before the start's own stamp landed; measuring from the
        // epoch instead would jump the turn by however long the process has been running.
        if (_timestamp is not { } stamp)
        {
            _timestamp = now;
            return;
        }

        TimeSpan elapsed = _clock.GetElapsedTime(stamp, now);

        if (_frameInterval is { } speed && elapsed < speed)
        {
            return;
        }

        _timestamp = now;
        AdvanceSweep(elapsed);
    }

    /// <summary>
    /// The clock the sweep measures its gaps with. Defaults to <see cref="TimeProvider.System"/>.
    /// </summary>
    /// <remarks>
    /// A seam rather than API. The floor is a question about a gap, and a test that sleeps for the
    /// short side of one can only promise the gap is at least what it asked for - never that it is
    /// under the floor - so it would assert a premise the primitive cannot provide. Replacing the
    /// clock makes the gap the test chose. Assigning null restores the system clock.
    /// </remarks>
    internal TimeProvider Clock
    {
        get => _clock;
        set => _clock = value ?? TimeProvider.System;
    }

    /// <summary>Whether the spinner holds a frame request. A test seam for the one-clock invariant.</summary>
    internal bool HasFrameRequest => _sweepRequest.IsPending;

    /// <summary>
    /// How far through a turn the sweep is, as a fraction. A test seam, so a test can assert what a
    /// frame advanced by rather than only that something asked for a repaint.
    /// </summary>
    internal float SweepPhase => _phase;

    /// <summary>Whether the fallback timer is running. A test seam for the one-clock invariant.</summary>
    internal bool HasRunningTimer => _timer is { Enabled: true };

    /// <summary>Releases the clock, so a token held past the tree's teardown cannot keep a window alive.</summary>
    /// <param name="disposing">True for an ordinary dispose rather than a finalizer.</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopSweep();
        }

        base.Dispose(disposing);
    }
}
