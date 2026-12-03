using SkiaSharp;

namespace Kolvir.Feature.Animations;

/// <summary>
/// The members a control gains by opting into animated scrolling: the values that decide how it glides,
/// the position it is painted at, and the two calls that ask for a movement rather than for a scroll
/// that happened.
/// </summary>
/// <remarks>
/// <para>
/// Extension members rather than properties on <see cref="Control"/>, the way FEATURE-COST-POLICY.md
/// section 5 asks: the state lives in a table keyed by the control, so an application that never asks
/// for the animation carries none of it, and a control that never glides is the control it was.
/// </para>
/// <para>
/// <b>Null means inherit and zero means instant.</b> A per-control value wins over the application's, and
/// a per-control null is the only way to say "whatever the application says". <see cref="TimeSpan.Zero"/>
/// is a value rather than an absence, so setting it on one panel makes that panel instant in an
/// application whose default is 200 ms - and setting a duration on a control whose application default
/// is zero is what makes that one control animate. That distinction is the whole reason the duration is
/// nullable; a non-nullable one would have needed a separate "inheriting" flag.
/// </para>
/// <code>
/// container.ScrollDuration = TimeSpan.FromMilliseconds(120);   // this one only
/// container.ScrollToAnimated(0f, 400f);                        // glide there
/// </code>
/// <para>
/// <b>The inherited half is resolved when a glide starts</b>, from the <see cref="ScrollAnimationDefaults"/>
/// the application registered, not when the property is assigned. A control that has overridden nothing
/// therefore follows the application's defaults from one glide to the next, and one that has overridden
/// either value never reads them again.
/// </para>
/// <para>
/// <b>Nothing here throws on a control that cannot scroll.</b> Assigning a duration stores it,
/// <c>IsScrollAnimating</c> is false, the two methods return without doing anything, and setting
/// <c>AnimatedScrollOffset</c> does nothing. The package's own precedent is
/// <c>ControlEffectiveInViewExtensions</c>, whose whole surface answers false for a control with no host
/// rather than failing.
/// </para>
/// </remarks>
public static class ScrollAnimationExtensions
{
    extension(Control control)
    {
        /// <summary>
        /// How long this control's glides take: null - the default - to use the application's, zero to
        /// make this control instant.
        /// </summary>
        /// <remarks>
        /// It applies from the next movement. A change while a glide is running does not alter the glide
        /// in flight, which runs on the values it started with, and neither does replacing the
        /// application's defaults; the next request - a retarget included - reads what is in force then.
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
        public TimeSpan? ScrollDuration
        {
            get => ScrollAnimationState.Find(control)?.Duration;
            set => ScrollAnimationState.Get(control).Duration = value;
        }

        /// <summary>
        /// The curve this control's glides follow, or null - the default - to use the application's.
        /// Linear is written as <see cref="Easing.Linear"/> rather than null, which means "inherit".
        /// </summary>
        public Func<double, double>? ScrollEasing
        {
            get => ScrollAnimationState.Find(control)?.Easing;
            set => ScrollAnimationState.Get(control).Easing = value;
        }

        /// <summary>
        /// True while this control is moving the position it paints at toward the one it was asked for.
        /// </summary>
        /// <remarks>
        /// It is false on a control that cannot scroll, and false for the instant between a scroll and
        /// its being applied, because a scroll that is not animating is not in flight.
        /// </remarks>
        public bool IsScrollAnimating => ScrollAnimationState.Find(control)?.IsAnimating ?? false;

        /// <summary>
        /// The position the control was asked for, as a point: x is horizontal and y vertical, in the
        /// same content space <see cref="IScrollHost.HorizontalOffset"/> and its siblings use.
        /// </summary>
        /// <remarks>
        /// The getter reports the assigned pair - the same numbers a panel's <c>VerticalOffset</c> and a
        /// list's report - not the lagging one a glide is painting at; that is what makes
        /// <c>IsScrollAnimating</c> the question to ask about where the content is on screen. The
        /// setter is <see cref="ScrollToAnimated"/>.
        /// </remarks>
        public SKPoint AnimatedScrollOffset
        {
            get => control is IScrollHost host
                ? new SKPoint(host.HorizontalOffset, host.VerticalOffset)
                : SKPoint.Empty;
            set => ScrollToAnimated(control, value.X, value.Y);
        }
    }

    /// <summary>
    /// Scrolls to the given offsets as a movement, animating them when a duration is in force.
    /// </summary>
    /// <param name="control">The container to move. A control that cannot scroll does nothing.</param>
    /// <param name="horizontal">The horizontal offset to glide to, in content space.</param>
    /// <param name="vertical">The vertical offset to glide to, in content space.</param>
    /// <remarks>
    /// It is <c>ScrollTo</c> with <see cref="ScrollCause.Explicit"/>, which the feature takes whatever
    /// the container says its own user scrolling is: the caller asked for the movement rather than for an
    /// input path. With no duration, or no clock, the container snaps exactly as <c>ScrollTo</c> does.
    /// </remarks>
    public static void ScrollToAnimated(this Control control, float horizontal, float vertical)
    {
        ArgumentNullException.ThrowIfNull(control);

        if (control is not IScrollHost host)
        {
            return;
        }

        ScrollAnimationState.TryAttach(control, ScrollAnimationDefaults.Find());
        host.ScrollTo(horizontal, vertical, ScrollCause.Explicit);
    }

    /// <summary>
    /// Scrolls by a relative amount as a movement, animating it when a duration is in force.
    /// </summary>
    /// <param name="control">The container to move. A control that cannot scroll does nothing.</param>
    /// <param name="horizontalDelta">The horizontal distance to glide by, in content space.</param>
    /// <param name="verticalDelta">The vertical distance to glide by, in content space.</param>
    /// <remarks>
    /// The deltas are added to the assigned pair first, exactly as <c>ScrollBy</c> does, so two of these
    /// in a row travel twice as far rather than each starting from where the paint had got to.
    /// </remarks>
    public static void ScrollByAnimated(this Control control, float horizontalDelta, float verticalDelta)
    {
        ArgumentNullException.ThrowIfNull(control);

        if (control is not IScrollHost host)
        {
            return;
        }

        ScrollToAnimated(control, host.HorizontalOffset + horizontalDelta, host.VerticalOffset + verticalDelta);
    }
}
