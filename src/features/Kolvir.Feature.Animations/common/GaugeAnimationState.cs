using System.Runtime.CompilerServices;

namespace Kolvir.Feature.Animations;

/// <summary>
/// The animation state of one gauge: the duration and curve it was given and the timeline currently
/// moving it, if any.
/// </summary>
/// <remarks>
/// <para>
/// The state sits beside the control in a weak table, so a gauge that was never given a duration has
/// no entry and carries no fields for one. It wires itself to the control's own handler pair when it
/// is created; it adds nothing to the control.
/// </para>
/// <para>
/// <b>How it takes the transition over.</b> The control raises
/// <see cref="Gauge.AddValueChangedHandler"/> before it moves <see cref="Gauge.Percent"/>, and leaves
/// the fraction alone if a handler assigns it while the change is being raised. So the state assigns
/// the value the gauge already has - which holds the fill exactly where it is, halfway through a
/// previous transition included - and then drives it to the new target a frame at a time. With no
/// duration, or no clock, the state does not assign anything at all and the control's own snap is the
/// behaviour.
/// </para>
/// <para>
/// Every way out of an animation reconciles: the last frame lands on the target, a duration removed
/// mid-flight settles the gauge on its target, and a scheduler that was never registered settles it
/// immediately. Nothing can leave a gauge frozen at 0.4.
/// </para>
/// <para>
/// The target is computed here rather than read from the control, because the fraction a value
/// corresponds to is not part of the control's public surface: it is the same ordered-range rule
/// <see cref="Gauge.Percent"/> follows, and the animation's own tests pin that a transition ends on
/// the fraction the control's own follow would have produced. The readout is not animated: it keeps
/// showing <see cref="Gauge.Value"/> on every frame, so the arc is the only thing in flight.
/// </para>
/// </remarks>
internal sealed class GaugeAnimationState
{
    private static readonly ConditionalWeakTable<Gauge, GaugeAnimationState> States = new();

    private readonly Gauge _gauge;
    private TimeSpan? _duration;
    private Func<double, double>? _easing;
    private AnimationSet? _set;

    private GaugeAnimationState(Gauge gauge)
    {
        _gauge = gauge;
        gauge.AddValueChangedHandler(OnValueChanged);
    }

    /// <summary>Returns the state for <paramref name="gauge"/>, creating and wiring it on first use.</summary>
    public static GaugeAnimationState Get(Gauge gauge) =>
        States.GetValue(gauge, static control => new GaugeAnimationState(control));

    /// <summary>Returns the state for <paramref name="gauge"/>, or null when it never opted in.</summary>
    public static GaugeAnimationState? Find(Gauge gauge) =>
        States.TryGetValue(gauge, out var state) ? state : null;

    /// <summary>How long the fill takes to reach a new value, or null to jump.</summary>
    public TimeSpan? Duration
    {
        get => _duration;
        set
        {
            if (value is { } duration && duration < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "The duration cannot be negative.");
            }

            if (_duration == value)
            {
                return;
            }

            _duration = value;

            // Removing the duration cannot leave the transition it started in the air: whatever the
            // value is now, that is where the fill belongs.
            if (value is null)
            {
                Settle();
            }
        }
    }

    /// <summary>The curve a transition travels on, or null for the package default.</summary>
    public Func<double, double>? Easing
    {
        get => _easing;
        set => _easing = value;
    }

    /// <summary>
    /// Runs on every change of <see cref="Gauge.Value"/>: holds the fraction where it is so the
    /// control does not snap it, then animates it to the new target.
    /// </summary>
    private void OnValueChanged(object sender)
    {
        if (_duration is not { } duration)
        {
            return;
        }

        double from = _gauge.Percent;
        double to = TargetPercent();

        // Assigning the value it already has is what counts as taking the transition over - the
        // control checks whether anything wrote the fraction, not whether it moved.
        _gauge.Percent = (float)from;

        Animate(from, to, duration);
    }

    private void Animate(double from, double to, TimeSpan duration)
    {
        Stop();

        if (AnimationScheduler.FindRegistered() is not { } scheduler)
        {
            // The application never called AddAnimations(), so there is no clock and no point in
            // pretending: the fill goes where it was asked to go, at once.
            _gauge.Percent = (float)to;
            return;
        }

        var set = new AnimationSet(scheduler, _gauge.Window);
        set.Add(ValueAnimation.Create(
            from,
            to,
            duration,
            value => _gauge.Percent = (float)value,
            easing: _easing ?? Kolvir.Feature.Animations.Easing.EaseOutQuad));

        set.AddFinishedHandler(_ => Settle());

        _set = set;

        // A zero duration finishes inside Start, so by the time this returns the set has already
        // settled the gauge and released itself.
        set.Start();
    }

    /// <summary>Stops whatever is moving and puts the fill exactly on its target.</summary>
    private void Settle()
    {
        Stop();
        _gauge.Percent = (float)TargetPercent();
    }

    /// <summary>The fraction <see cref="Gauge.Value"/> corresponds to, by the control's own rule.</summary>
    private double TargetPercent()
    {
        float range = _gauge.Maximum - _gauge.Minimum;
        return range <= 0f
            ? 0d
            : Math.Clamp((_gauge.Value - _gauge.Minimum) / range, 0f, 1f);
    }

    private void Stop()
    {
        var set = _set;
        _set = null;
        set?.Dispose();
    }
}
