namespace Kolvir.Feature.Animations;

/// <summary>
/// What a <see cref="Gauge"/> gains by opting into the feature: a duration for its fill and the
/// curve it travels on.
/// </summary>
/// <remarks>
/// <para>
/// An extension member rather than a property on the control, the way FEATURE-COST-POLICY.md §5
/// asks: the state lives in a table keyed by the gauge, so an application that never asks for the
/// animation carries none of it, and a gauge that never animates is the same control it was.
/// </para>
/// <para>
/// The duration animates the one number the control draws itself from - <see cref="Gauge.Percent"/>,
/// which moves the fill, its colour and the readout together - so there is no second timeline that
/// could disagree with the first, and the number counting up mid-flight is exactly what
/// <see cref="Gauge.Value"/> says the gauge is heading for.
/// </para>
/// <code>
/// pressure.ValueDuration = TimeSpan.FromMilliseconds(220);
/// pressure.Value = 64;   // fills over 220 ms, the readout counting up with it
/// </code>
/// <para>
/// Paying for it is voluntary twice over: the assembly is a package the application references, and
/// the clock it runs on only exists once the application calls <c>AddAnimations()</c>. With the
/// duration set and no scheduler registered the gauge snaps, which is what it does with no duration
/// at all - it is never left frozen half filled waiting for a clock that will not arrive.
/// </para>
/// </remarks>
public static class GaugeAnimationExtensions
{
    extension(Gauge gauge)
    {
        /// <summary>
        /// How long the fill takes to reach a new value, or null - the default - to jump as the
        /// control does on its own.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A change of the value while the fill is still moving starts the new transition from
        /// wherever the gauge has got to, so turning a value back mid-flight turns round rather than
        /// jumping to the old target first. Setting it to null while a transition is in flight stops
        /// the animation and puts the fill exactly where <see cref="Gauge.Value"/> says it belongs.
        /// </para>
        /// <para>
        /// Zero is allowed and means "go straight there", which reads as a jump but still reconciles
        /// through the same path as any other duration.
        /// </para>
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
        public TimeSpan? ValueDuration
        {
            get => GaugeAnimationState.Find(gauge)?.Duration;
            set => GaugeAnimationState.Get(gauge).Duration = value;
        }

        /// <summary>
        /// The curve the fill travels on, or null - the default - for
        /// <see cref="Easing.EaseOutQuad"/>.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A gauge usually moves because the thing it measures moved, so the eye wants the new number
        /// rather than a performance of arriving at it: the default arrives quickly and settles. That
        /// is the one decision here about feel rather than mechanism, and it is one word to change.
        /// </para>
        /// <para>
        /// Changing it while a transition is in flight affects the next one rather than restarting
        /// the current one from an eased position with a different curve - the same rule a duration
        /// change follows.
        /// </para>
        /// </remarks>
        public Func<double, double>? ValueEasing
        {
            get => GaugeAnimationState.Find(gauge)?.Easing;
            set => GaugeAnimationState.Get(gauge).Easing = value;
        }
    }
}
