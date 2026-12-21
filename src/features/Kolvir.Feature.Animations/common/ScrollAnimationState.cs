using System.Runtime.CompilerServices;
using SkiaSharp;

namespace Kolvir.Feature.Animations;

/// <summary>
/// The scroll animation of one control: the values it was given, and the timeline currently moving its
/// painted position, if any.
/// </summary>
/// <remarks>
/// <para>
/// The state sits beside the control in a weak table, so a control that never opted in has no entry and
/// carries no fields for one. It adds nothing to the control: the per-control values live here and the
/// handler a container raises every scroll to is installed through <see cref="IScrollHost"/>.
/// </para>
/// <para>
/// <b>How it takes a scroll over.</b> The container raises the request after it has clamped and assigned
/// the target and before it moves the paint, and a handler that returns true has taken the displayed
/// pair. So this state reads the displayed pair - which is where the last glide got to, not where the
/// target is - and eases it to the target a frame at a time through
/// <see cref="IScrollHost.SetDisplayOffset"/>. Returning false leaves the container behaving exactly as
/// it did before the seam existed: the paint snaps to the target.
/// </para>
/// <para>
/// <b>Every way out reconciles.</b> The last frame lands exactly on the assigned pair, because the
/// settle reads it from the container rather than remembering it: the finished handler calls
/// <see cref="IScrollHost.ReleaseDisplay"/>, whose snap writes the assigned pair exactly - the
/// container's frame dedup is for a motion's frames, not for the settle - and announces it. So even a
/// last frame the dedup dropped as unchanged is recovered by the release. A request the state
/// declines while a glide is running is the cancel the design asks for: the glide stops, the container
/// snaps in the same call, and nothing is left owned. A container disposed mid-flight stops and
/// releases. With no
/// duration, or no scheduler, or a cause that is not this container's user scrolling, the state declines
/// and the container snaps - never a control left frozen between two positions waiting for a clock that
/// will not arrive.
/// </para>
/// <para>
/// <b>The values are read once.</b> The duration and the easing are resolved when a glide starts, from
/// the per-control value if it has one and the application's defaults otherwise, and are never read
/// again for that glide. Replacing the defaults mid-flight therefore changes nothing about the motion in
/// flight; a retarget is a new request and reads what is in force then. A per-control assignment behaves
/// the same way for the same reason.
/// </para>
/// </remarks>
internal sealed class ScrollAnimationState
{
    /// <summary>The assignments the state compares the assigned pair with to decide it has nothing to go.</summary>
    private const float Epsilon = 0.01f;

    private static readonly ConditionalWeakTable<Control, ScrollAnimationState> States = new();

    private readonly IScrollHost? _host;
    private readonly Func<ScrollRequest, bool> _onRequest;
    private readonly Action<object> _onGeometryChanged;

    private TimeSpan? _duration;
    private Func<double, double>? _easing;
    private AnimationSet? _set;
    private SKPoint _target;
    private IDisposable? _geometrySubscription;
    private bool _attached;
    private ScrollCause _attachedCauses;

    private ScrollAnimationState(Control control)
    {
        // A control that cannot scroll still stores the per-control values: assigning a duration to a
        // label is a no-op on a no-op, not a failure.
        _host = control as IScrollHost;
        _onRequest = OnScrollRequested;
        _onGeometryChanged = OnGeometryChanged;

        control.AddDisposingHandler(OnDisposing);
    }

    /// <summary>
    /// Returns the state for <paramref name="control"/>, creating and wiring it on first use, whether or
    /// not the control can scroll.
    /// </summary>
    public static ScrollAnimationState Get(Control control) =>
        States.GetValue(control, static owner => new ScrollAnimationState(owner));

    /// <summary>Returns the state for <paramref name="control"/>, or null when it never opted in.</summary>
    public static ScrollAnimationState? Find(Control control) =>
        States.TryGetValue(control, out var state) ? state : null;

    /// <summary>
    /// Makes sure a control whose scrolling could animate has its state and its handler, and does
    /// nothing at all - no object, no handler - when it could not animate yet.
    /// </summary>
    /// <param name="control">The control a user scroll is about to reach.</param>
    /// <param name="defaults">
    /// The defaults in force, or null when the application registered none. The bootstrap passes its
    /// own application's, which is what keeps a state from reading a dead application's values; the
    /// animated methods resolve the current application's.
    /// </param>
    /// <remarks>
    /// This is the one gate the bootstrap and the two animated methods share. A state that exists
    /// already is kept up to date whether or not a duration is in force, because a per-control duration
    /// or easing is exactly the case where the application's zero does not decide anything. A state that
    /// does not exist is created only when something could actually glide: a duration that is not zero
    /// and a registered clock.
    /// </remarks>
    public static void TryAttach(Control control, ScrollAnimationDefaults? defaults)
    {
        if (Find(control) is { } existing)
        {
            existing.EnsureAttached();
            return;
        }

        if (defaults is not { } service || service.Options.Duration <= TimeSpan.Zero)
        {
            return;
        }

        if (AnimationScheduler.FindRegistered() is null)
        {
            return;
        }

        Get(control).EnsureAttached();
    }

    /// <summary>How long this control's glides take, or null to inherit the application's.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public TimeSpan? Duration
    {
        get => _duration;
        set
        {
            if (value is { } duration && duration < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The duration cannot be negative.");
            }

            _duration = value;
        }
    }

    /// <summary>This control's easing curve, or null to inherit the application's.</summary>
    public Func<double, double>? Easing
    {
        get => _easing;
        set => _easing = value;
    }

    /// <summary>True while this control is moving its painted position toward its assigned one.</summary>
    public bool IsAnimating => _set is not null;

    /// <summary>
    /// Installs the request handler on the container, if it has one and this control can scroll.
    /// </summary>
    /// <remarks>
    /// A container that reports no causes has nothing this state may animate - a single-line text box -
    /// so nothing is installed, and the first time it reports one it is. The causes are remembered
    /// rather than the subscription token, because a text box that turns multi-line off and on again
    /// replaces the scroll helper behind the same control: a change of what the container claims is the
    /// one observable sign of that, and it re-subscribes.
    /// </remarks>
    public void EnsureAttached()
    {
        if (_host is not { } host)
        {
            return;
        }

        var causes = host.UserScrollCauses;

        if (causes == ScrollCause.None)
        {
            return;
        }

        if (_attached && causes == _attachedCauses)
        {
            return;
        }

        host.AddScrollRequestedHandler(_onRequest);
        _attached = true;
        _attachedCauses = causes;

        if (_geometrySubscription is null && _host is Panel panel)
        {
            _geometrySubscription = panel.AddScrollGeometryChangedHandler(_onGeometryChanged);
        }
    }

    /// <summary>Stops whatever is moving and puts the paint exactly on the assigned pair.</summary>
    private void Settle()
    {
        Stop();
        _host?.ReleaseDisplay();
    }

    /// <summary>
    /// The container's single request handler: takes the scroll over when it is this container's user
    /// scrolling, or when a caller asked for the movement itself, and declines everything else.
    /// </summary>
    private bool OnScrollRequested(ScrollRequest request)
    {
        if (_host is not { } host)
        {
            return false;
        }

        // Explicit is taken whatever the container says its own scrolling is, because the caller asked
        // for the movement rather than for an input path. Anything else has to be one of the causes this
        // container declared.
        bool explicitRequest = (request.Cause & ScrollCause.Explicit) != 0;

        if (!explicitRequest && (request.Cause & host.UserScrollCauses) == 0)
        {
            // A scroll of an input path this container does not animate - a caret follow, a thumb drag,
            // a programmatic ScrollTo - is exact and wins over a glide in flight: the container snaps as
            // soon as this returns false, so the motion must stop here or its next frame would drag the
            // paint back off the target.
            Stop();
            return false;
        }

        var (duration, easing) = Resolve();

        if (duration <= TimeSpan.Zero)
        {
            // Zero is a value, not an absence: it means "instant", which is the container's own snap.
            Stop();
            return false;
        }

        if (AnimationScheduler.FindRegistered() is not { } scheduler)
        {
            // The application has no clock. Starting a glide here would leave the control between two
            // positions until a frame that is never coming; the container's snap is the behaviour.
            Stop();
            return false;
        }

        var from = new SKPoint(host.DisplayHorizontalOffset, host.DisplayVerticalOffset);
        var to = new SKPoint(request.HorizontalOffset, request.VerticalOffset);

        if (MathF.Abs(from.X - to.X) < Epsilon && MathF.Abs(from.Y - to.Y) < Epsilon)
        {
            Stop();
            return false;
        }

        Begin(scheduler, from, to, duration, easing);
        return true;
    }

    /// <summary>
    /// The two values one glide runs on: the per-control value when it has one and the application's
    /// default otherwise, resolved together and once.
    /// </summary>
    private (TimeSpan Duration, Func<double, double> Easing) Resolve()
    {
        ScrollAnimationOptions? options = ScrollAnimationDefaults.Find()?.Options;

        return (
            _duration ?? options?.Duration ?? TimeSpan.Zero,
            _easing ?? options?.Easing ?? Kolvir.Feature.Animations.Easing.Linear);
    }

    private void Begin(
        AnimationScheduler scheduler,
        SKPoint from,
        SKPoint to,
        TimeSpan duration,
        Func<double, double> easing)
    {
        // A retarget is a new glide from where the paint actually is, not a restart from the target the
        // last one never reached. Every IScrollHost is a control, and a control names the window.
        Stop();

        var set = new AnimationSet(scheduler, (_host as Control)?.Window);
        set.Add(ValueAnimation.Create(from, to, duration, Apply, easing: easing));
        set.AddFinishedHandler(_ => Settle());

        _set = set;
        _target = to;

        // Zero duration finishes inside Start, which the guard above excludes; every other duration
        // waits for the clock.
        set.Start();
    }

    /// <summary>
    /// A layout or anchor correction moved the assigned target while a glide was in flight. Retarget
    /// from the position actually on screen so subsequent frames cannot drag the paint back off the
    /// corrected anchor.
    /// </summary>
    private void OnGeometryChanged(object sender)
    {
        if (_set is null || _host is not Panel panel)
        {
            return;
        }

        var target = new SKPoint(panel.HorizontalOffset, panel.VerticalOffset);

        if (MathF.Abs(target.X - _target.X) < Epsilon && MathF.Abs(target.Y - _target.Y) < Epsilon)
        {
            return;
        }

        var from = new SKPoint(panel.DisplayHorizontalOffset, panel.DisplayVerticalOffset);

        if (MathF.Abs(from.X - target.X) < Epsilon && MathF.Abs(from.Y - target.Y) < Epsilon)
        {
            Settle();
            return;
        }

        var (duration, easing) = Resolve();

        if (duration <= TimeSpan.Zero || AnimationScheduler.FindRegistered() is not { } scheduler)
        {
            Settle();
            return;
        }

        Begin(scheduler, from, target, duration, easing);
    }

    private void Apply(SKPoint offset) => _host?.SetDisplayOffset(offset.X, offset.Y);

    private void Stop()
    {
        var set = _set;
        _set = null;
        set?.Dispose();
    }

    /// <summary>
    /// Runs once when the control is disposed: the frame clock must not keep a disposed control alive,
    /// and the container must not be left holding a position it will never finish moving.
    /// </summary>
    private void OnDisposing(object sender)
    {
        Stop();

        _geometrySubscription?.Dispose();
        _geometrySubscription = null;

        if (_attached && _host is { } host)
        {
            _attached = false;
            host.RemoveScrollRequestedHandler(_onRequest);
            host.ReleaseDisplay();
        }
    }
}
