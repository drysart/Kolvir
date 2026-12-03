namespace Kolvir.Feature.Animations;

/// <summary>
/// How a scroll is animated: one complete set of values, replaced rather than edited.
/// </summary>
/// <remarks>
/// <para>
/// It is a record because <c>with</c> is the point. Changing one value is
/// <c>defaults.Options = defaults.Options with { Duration = … }</c> - one expression, one whole object,
/// and every other value carried over from the set that was in force rather than repeated from a
/// default that may have moved since. A class with <c>init</c> properties has no <c>with</c> at all, so
/// the same edit becomes an object initializer that restates every other value.
/// </para>
/// <para>
/// Immutability is what makes a glide consistent: a glide reads the set once, when it starts, and
/// applies it for its whole duration, so a settings page saved halfway through cannot change the
/// speed of the motion the user is watching. <see cref="ScrollAnimationDefaults"/> is the service that
/// makes replacement possible and is the thing an application types to read what is in force.
/// </para>
/// <code>
/// services.AddAnimations(new ScrollAnimationOptions { Duration = TimeSpan.FromMilliseconds(200) });
/// </code>
/// </remarks>
public sealed record ScrollAnimationOptions
{
    /// <summary>
    /// How long a glide takes. Zero, the default, means every scroll is instant, and the type ships no
    /// opinion about 200 ms: an application that did not ask for animated scrolling gets today's
    /// behaviour.
    /// </summary>
    public TimeSpan Duration { get; init; }

    /// <summary>
    /// The curve a glide follows. Never null: a linear glide is written as
    /// <see cref="Kolvir.Feature.Animations.Easing.Linear"/>.
    /// </summary>
    /// <remarks>
    /// Ease-out by default, deliberately asymmetrically with <see cref="Duration"/>: a scroll is always
    /// an arrival and overshoot is not wanted, and a zero duration makes the curve irrelevant, so the
    /// only application that reads this is one that has chosen a duration - and it deserves the curve
    /// the package recommends.
    /// </remarks>
    public Func<double, double> Easing { get; init; } =
        Kolvir.Feature.Animations.Easing.EaseOutCubic;   // qualified: the property shadows the type
}
