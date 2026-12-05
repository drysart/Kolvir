using SkiaSharp;

namespace Kolvir;

/// <summary>
/// A progress bar: a track with a fill that shows how far <see cref="Value"/> has come between
/// <see cref="Minimum"/> and <see cref="Maximum"/>, drawn continuously, in blocks, or as a marquee
/// for work of unknown length.
/// </summary>
/// <remarks>
/// <para>
/// The control takes no input and holds no focus - it is a readout, like the WinForms
/// <c>ProgressBar</c>. Only a marquee bar animates, and only while it is
/// <see cref="Control.IsDisplayed"/> and an <see cref="Application"/> is running the loop that
/// drives it: a bar that is hidden, inside a hidden container, or in a window that is not on screen
/// stops, and starts again when it is shown.
/// </para>
/// <para>
/// Its clock is the window's display when the backend offers a frame request service - the bar takes
/// a frame from <see cref="IFrameRequestManager"/> and advances on it - and its own timer when the
/// backend offers none. It is never both. The fallback timer is paced by the rate
/// <see cref="Screen.RefreshRate"/> <em>reports</em>, which can be wrong: it is a guess made when
/// there is no frame to be told about, while the frame path is what the host actually delivers.
/// </para>
/// </remarks>
public class ProgressBar : Control
{
    private const float BlockWidth = 10f;
    private const float BlockGap = 2f;
    private const float MarqueeSweepsPerSecond = 0.8f;

    /// <summary>What a marquee bar uses when no display rate is available: about 33 frames a second.</summary>
    private static readonly TimeSpan FallbackMarqueeAnimationSpeed = TimeSpan.FromMilliseconds(30);

    private float _minimum;
    private float _maximum = 100f;
    private float _value;
    private float _step = 10f;
    private float _marqueePhase;
    private ProgressBarStyle _style = ProgressBarStyle.Continuous;
    private TimeSpan? _marqueeAnimationSpeed;
    private TimeSpan _marqueeInterval = FallbackMarqueeAnimationSpeed;
    private TimeProvider _clock = TimeProvider.System;
    private long? _marqueeTimestamp;
    private Timer? _marquee;
    private FrameRequest _marqueeFrameRequest;
    private Window? _marqueeWindow;

    /// <summary>The bar's shape: rounded, with no frame and nothing taken for one.</summary>
    private static readonly SimpleBorder DefaultBorder = SimpleBorder.Thin.WithWidth(0f).WithCornerRadius(4f);

    /// <summary>
    /// Creates an empty progress bar: no tab stop and no focus, a 4-pixel corner radius and a minimum
    /// height of 8 logical pixels.
    /// </summary>
    public ProgressBar()
    {
        Border = DefaultBorder;
        Padding = new Thickness(0f);
        MinimumSize = new SKSize(0f, 8f);
        TabStop = false;
        Focusable = false;
    }

    /// <summary>The value that fills none of the bar. Defaults to 0.</summary>
    public float Minimum
    {
        get => _minimum;
        set
        {
            if (_minimum == value)
            {
                return;
            }

            _minimum = value;
            Invalidate();
        }
    }

    /// <summary>The value that fills all of the bar. Defaults to 100.</summary>
    public float Maximum
    {
        get => _maximum;
        set
        {
            if (_maximum == value)
            {
                return;
            }

            _maximum = value;
            Invalidate();
        }
    }

    /// <summary>The current value, clamped to <see cref="Minimum"/>..<see cref="Maximum"/>.</summary>
    public float Value
    {
        get => _value;
        set
        {
            float low = MathF.Min(_minimum, _maximum);
            float high = MathF.Max(_minimum, _maximum);
            float clamped = Math.Clamp(value, low, high);

            if (_value == clamped)
            {
                return;
            }

            _value = clamped;
            Invalidate();
        }
    }

    /// <summary>How much <see cref="PerformStep"/> adds. Defaults to 10.</summary>
    public float Step
    {
        get => _step;
        set => _step = value;
    }

    /// <summary>How far along the bar is, from 0 to 1. A zero-width range reads as 0.</summary>
    public float Percent
    {
        get
        {
            float range = _maximum - _minimum;
            return range <= 0f ? 0f : Math.Clamp((_value - _minimum) / range, 0f, 1f);
        }
    }

    /// <summary>How the fill is drawn. Defaults to <see cref="ProgressBarStyle.Continuous"/>.</summary>
    public ProgressBarStyle Style
    {
        get => _style;
        set
        {
            if (_style == value)
            {
                return;
            }

            _style = value;

            // A bar that is no longer a marquee stops sweeping now; one that has become a marquee
            // starts now too, provided there is something on screen to animate.
            UpdateMarquee();
            Invalidate();
        }
    }

    /// <summary>
    /// How often a marquee bar advances. Null, the default, advances once per frame the window's
    /// display shows, or at the fallback timer's interval when the backend offers no frames.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The sweep keeps its speed either way, because each advance uses the time that actually
    /// passed: this is a floor on how often the bar advances, not the rate at which it moves. With
    /// a frame clock, the time a skipped frame leaves unspent stays on the clock and is spent by the
    /// next advance, so setting a speed throttles the repaints without slowing the bar.
    /// </para>
    /// <para>
    /// Without a frame clock this is the timer's interval, and the sweep still advances by measured
    /// time - a platform timer cannot tick faster than the OS allows, so the wait belongs to the
    /// backend and the speed belongs to this property.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public TimeSpan? MarqueeAnimationSpeed
    {
        get => _marqueeAnimationSpeed;
        set
        {
            if (value is { } speed && speed <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The speed must be positive.");
            }

            if (_marqueeAnimationSpeed == value)
            {
                return;
            }

            _marqueeAnimationSpeed = value;

            // Setting the interval restarts a running timer, so only touch it when the resolved
            // interval really moved - a display-driven bar keeps the same one most of the time.
            if (_marquee is { Enabled: true } timer)
            {
                var interval = ResolveMarqueeInterval();
                if (interval != timer.Interval)
                {
                    _marqueeInterval = interval;
                    timer.Interval = interval;
                }
            }
        }
    }

    /// <summary>Moves <see cref="Value"/> on by <see cref="Step"/>.</summary>
    public void PerformStep() => Value += _step;

    /// <summary>Moves <see cref="Value"/> on by <paramref name="delta"/>.</summary>
    public void Increment(float delta) => Value += delta;

    /// <summary>
    /// Draws the track and then the fill for the current <see cref="Style"/>, and starts or stops the
    /// marquee clock on the way, so that a host which only ever paints still animates.
    /// </summary>
    protected override void OnPaint(SKCanvas canvas, SKRect rect)
    {
        UpdateMarquee();

        if (rect.Width <= 0f || rect.Height <= 0f)
        {
            return;
        }

        Painter.Fill(canvas, rect, EffectiveEnabled ? Theme.Secondary : Theme.DisabledBackground, Border.CornerRadius);

        var fill = EffectiveEnabled ? Theme.Accent : Theme.DisabledForeground;

        switch (_style)
        {
            case ProgressBarStyle.Marquee:
                PaintMarquee(canvas, rect, fill);
                break;

            case ProgressBarStyle.Blocks:
                PaintBlocks(canvas, rect, fill);
                break;

            default:
                PaintContinuous(canvas, rect, fill);
                break;
        }
    }

    /// <summary>Starts or stops the marquee clock as the bar comes on or goes off the screen.</summary>
    protected override void OnDisplayedChanged()
    {
        base.OnDisplayedChanged();
        UpdateMarquee();
    }

    /// <summary>Starts or stops the marquee clock as the bar is enabled or disabled.</summary>
    protected override void OnEnabledChanged()
    {
        base.OnEnabledChanged();
        UpdateMarquee();
    }

    private void PaintContinuous(SKCanvas canvas, SKRect track, SKColor color)
    {
        float width = track.Width * Percent;
        if (width < 1f)
        {
            return;
        }

        Painter.Fill(canvas, new SKRect(track.Left, track.Top, track.Left + width, track.Bottom), color, Border.CornerRadius);
    }

    private void PaintBlocks(SKCanvas canvas, SKRect track, SKColor color)
    {
        float limit = track.Left + (track.Width * Percent);
        float radius = MathF.Min(Border.CornerRadius, (track.Height / 2f));

        for (float left = track.Left; left < limit; left += BlockWidth + BlockGap)
        {
            float right = MathF.Min(left + BlockWidth, limit);
            if (right - left < 1f)
            {
                break;
            }

            Painter.Fill(canvas, new SKRect(left, track.Top, right, track.Bottom), color, radius);
        }
    }

    private void PaintMarquee(SKCanvas canvas, SKRect track, SKColor color)
    {
        float band = MathF.Max(24f, track.Width * 0.3f);
        float left = track.Left - band + ((track.Width + band) * _marqueePhase);

        float clippedLeft = MathF.Max(track.Left, left);
        float clippedRight = MathF.Min(track.Right, left + band);
        if (clippedRight - clippedLeft < 1f)
        {
            return;
        }

        Painter.Fill(
            canvas,
            new SKRect(clippedLeft, track.Top, clippedRight, track.Bottom),
            color,
            Border.CornerRadius);
    }

    /// <summary>
    /// Runs the marquee clock only while the bar is on screen and there is something to drive it: the
    /// window's frame request service when the backend offers one, and the fallback timer otherwise.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Control.IsDisplayed"/> is what makes the decision: a bar that is hidden, sits
    /// under a hidden container, has been taken off its host, or lives in a window that was never
    /// shown or has closed has nothing to animate and stops. This is called on every paint (for a
    /// host that paints a tree it never showed) and from <see cref="OnDisplayedChanged"/> and
    /// <see cref="OnEnabledChanged"/>, which is how a bar that is not being painted - because it is
    /// not visible - still finds out that it should stop.
    /// </para>
    /// <para>
    /// A bar that is already animating in the window it is in returns immediately, which is what
    /// makes the paint-time call a no-op rather than a re-registration per frame. The window is
    /// compared rather than the manager kept: a bar removed from one window and added to another
    /// releases the old window's frame request and takes the new window's clock on its next start.
    /// Which clock that is - frames or the timer - is asked here and not per frame, so nothing is
    /// cached across starts.
    /// </para>
    /// </remarks>
    private void UpdateMarquee()
    {
        bool run = _style == ProgressBarStyle.Marquee
            && IsDisplayed
            && EffectiveEnabled
            && Application.Current is not null;

        if (!run)
        {
            StopMarquee();
            return;
        }

        Window? window = Window;

        if ((_marqueeFrameRequest.IsPending || _marquee is { Enabled: true })
            && ReferenceEquals(_marqueeWindow, window))
        {
            return;
        }

        // A start, or a start in a different window. Whatever the old window gave us goes first,
        // so the bar never holds a frame request and a running timer at the same time.
        StopMarquee();
        _marqueeWindow = window;

        var manager = window?.Services.GetService(typeof(IFrameRequestManager)) as IFrameRequestManager;
        if (manager is not null)
        {
            // Stamped here rather than on the first frame, so the time between the start and the
            // frame that follows it is part of the sweep. The handler runs on the UI thread, and
            // the manager defers a registration made during a paint to the next frame.
            _marqueeTimestamp = _clock.GetTimestamp();
            _marqueeFrameRequest = manager.AddFrameRequestedHandler(OnMarqueeFrame);
            return;
        }

        // No frame clock: today's timer, which is the supported path and not the exception one. It
        // is the only clock available to a backend without a frame facility.
        if (_marquee is null)
        {
            _marqueeInterval = ResolveMarqueeInterval();
            _marquee = CreateTimer(_marqueeInterval, OnMarqueeTick);
        }
        else
        {
            _marqueeInterval = ResolveMarqueeInterval();
            _marquee.Interval = _marqueeInterval;
        }

        _marqueeTimestamp = null;
        _marquee.Start();
    }

    /// <summary>Stops whichever clock the bar holds and forgets the window it was animating in.</summary>
    /// <remarks>
    /// Every member here is idempotent: a token that is already gone disposes to nothing, and a
    /// stopped timer stops nothing. That is what lets the stop edge be an unconditional call from a
    /// paint, a frame, or disposal.
    /// </remarks>
    private void StopMarquee()
    {
        _marqueeFrameRequest.Dispose();
        _marqueeFrameRequest = default;
        _marqueeWindow = null;

        if (_marquee is { Enabled: true } timer)
        {
            timer.Stop();
        }
    }

    /// <summary>
    /// The interval the fallback timer runs at: the speed the application asked for, or the frame
    /// time of the rate the platform <em>reports</em> for the window's display.
    /// </summary>
    /// <remarks>
    /// The report can be wrong - a compositor can deliver frames at a rate the mode does not
    /// describe - which is why this is only the guess made when the bar cannot be told about a
    /// frame. That is the fallback's whole ambition; it is not asked to match the display.
    /// </remarks>
    private TimeSpan ResolveMarqueeInterval()
    {
        if (_marqueeAnimationSpeed is { } speed)
        {
            return speed;
        }

        float rate = Host?.Window?.Screen?.RefreshRate ?? 0f;
        if (rate <= 0f)
        {
            return FallbackMarqueeAnimationSpeed;
        }

        // Floored at a millisecond so an implausible rate cannot turn the sweep into a busy loop.
        return TimeSpan.FromMilliseconds(Math.Max(1000.0 / rate, 1.0));
    }

    private void OnMarqueeTick(object sender)
    {
        // The control tree belongs to the caller, so this timer can outlive the application. Once
        // that happens Timer ticks inline on a pool thread, which must not touch the UI.
        if (Application.Current is null || !IsDisplayed)
        {
            StopMarquee();
            return;
        }

        // Measured, not assumed: the platform's timer granularity rarely matches the interval it
        // was asked for, and a display-driven interval is not exact either. Advancing by the time
        // that actually passed is what keeps MarqueeSweepsPerSecond a real unit.
        long now = _clock.GetTimestamp();
        TimeSpan elapsed = _marqueeTimestamp is { } stamp
            ? _clock.GetElapsedTime(stamp, now)
            : _marqueeInterval;

        _marqueeTimestamp = now;
        AdvanceMarquee(elapsed);
    }

    /// <summary>Advances the sweep by <paramref name="elapsed"/> and asks for the repaint.</summary>
    private void AdvanceMarquee(TimeSpan elapsed)
    {
        _marqueePhase += (float)(elapsed.TotalSeconds * MarqueeSweepsPerSecond);
        if (_marqueePhase >= 1f)
        {
            _marqueePhase -= MathF.Floor(_marqueePhase);
        }

        Invalidate();
    }

    /// <summary>
    /// One frame from the window's display, which is where the marquee is driven when the backend
    /// offers a frame request service.
    /// </summary>
    /// <remarks>
    /// It runs on the UI thread before the frame's paint, so unlike the timer's tick it needs no
    /// marshalling and must not be treated as a foreign thread. A speed the application asked for
    /// is a floor on how often the bar advances: a frame that arrives early leaves its time on the
    /// clock and the increase is spent by a later frame, so the sweep keeps its real speed.
    /// </remarks>
    private void OnMarqueeFrame()
    {
        if (Application.Current is null || !IsDisplayed || _style != ProgressBarStyle.Marquee)
        {
            StopMarquee();
            return;
        }

        long now = _clock.GetTimestamp();

        // Unstamped only if a frame arrived before the start's own stamp landed; measuring from
        // the epoch instead would jump the sweep by however long the process has been running.
        if (_marqueeTimestamp is not { } stamp)
        {
            _marqueeTimestamp = now;
            return;
        }

        TimeSpan elapsed = _clock.GetElapsedTime(stamp, now);

        if (_marqueeAnimationSpeed is { } speed && elapsed < speed)
        {
            return;
        }

        _marqueeTimestamp = now;
        AdvanceMarquee(elapsed);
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

    /// <summary>Whether the bar holds a frame request. A test seam for the one-clock invariant.</summary>
    internal bool HasFrameRequest => _marqueeFrameRequest.IsPending;

    /// <summary>
    /// How far through a sweep the marquee is, as a fraction. A test seam, so a test can assert what
    /// a frame advanced by rather than only that something asked for a repaint.
    /// </summary>
    internal float MarqueePhase => _marqueePhase;

    /// <summary>Whether the fallback timer is running. A test seam for the one-clock invariant.</summary>
    internal bool HasRunningTimer => _marquee is { Enabled: true };

    /// <summary>Releases the clock, so a token held past the tree's teardown cannot keep a window alive.</summary>
    /// <param name="disposing">True for an ordinary dispose rather than a finalizer.</param>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            StopMarquee();
        }

        base.Dispose(disposing);
    }
}
